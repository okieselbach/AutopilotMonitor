#nullable enable
using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using AutopilotMonitor.Agent.V2.Core.Configuration;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Transport;
using AutopilotMonitor.Agent.V2.Core.Security;
using AutopilotMonitor.Agent.V2.Core.Tests.Harness;
using AutopilotMonitor.Agent.V2.Core.Transport;
using AutopilotMonitor.DecisionCore.Engine;
using Xunit;
using static AutopilotMonitor.Agent.V2.Core.Tests.Harness.HostAnswers;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Transport
{
    /// <summary>
    /// An address the config named (<c>MigrateToApiBaseUrl</c>): <see cref="BackendApiClient"/>
    /// fetches the config there once, and only a config of the backend moves the run. Every other
    /// outcome leaves the run on the address that works, counted and reported nowhere.
    /// </summary>
    public sealed class BackendApiClientMigrationTargetTests : IDisposable
    {
        private const string Device = "https://device.example";
        private const string Legacy = "https://legacy.example";
        private const string Third = "https://third.example";
        private const string TenantId = "11111111-1111-1111-1111-111111111111";
        private const string ConfigPath = "/api/agent/config";
        private const string ErrorPath = "/api/agent/error";
        private const string ConfigInUse = "{\"ConfigVersion\":7}";
        private const string ConfigAtTarget = "{\"ConfigVersion\":9}";
        private const string Rejected = "{\"success\":false,\"message\":\"Device validation failed\"}";

        private readonly TempDirectory _tmp = new TempDirectory();
        private readonly AgentLogger _logger;
        private readonly HostRoutingHandler _handler = new HostRoutingHandler();
        private readonly BackendEndpointSelector _endpoints = new BackendEndpointSelector(Device, Legacy);
        private readonly BackendApiClient _client;

        public BackendApiClientMigrationTargetTests()
        {
            _logger = new AgentLogger(_tmp.Path, AgentLogLevel.Debug);
            _endpoints.SettleOnPreferred();   // the fetch that delivered the target chose the preferred address
            _client = NewClient(_handler, _endpoints);
        }

        public void Dispose()
        {
            _client.Dispose();
            _tmp.Dispose();
        }

        private BackendApiClient NewClient(
            HostRoutingHandler handler, BackendEndpointSelector endpoints, string? bootstrapToken = null) =>
            new BackendApiClient(
                new HttpClient(handler),
                endpoints,
                manufacturer: "Contoso",
                model: "TestBox",
                serialNumber: "SN123",
                useBootstrapTokenAuth: bootstrapToken != null,
                bootstrapToken: bootstrapToken,
                agentVersion: "2.0.0",
                logger: _logger);

        /// <summary>What a named address can give instead of a config of the backend.</summary>
        private static HostAnswer NoConfig(string kind)
        {
            switch (kind)
            {
                case "connection_refused": return Fails(InterceptionFixtures.ConnectionRefused());
                case "name_not_resolved": return Fails(InterceptionFixtures.NameResolutionFailure());
                case "certificate_required": return NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage);
                case "stopped_app": return NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.StoppedAppPage);
                case "page_with_200": return NotFromBackend(HttpStatusCode.OK, InterceptionFixtures.ProxyPage);
                case "json_without_echo": return NotFromBackend(HttpStatusCode.OK, ConfigAtTarget, "application/json");
                case "unauthorized": return FromBackend(HttpStatusCode.Unauthorized, Rejected);
                case "rejected": return FromBackend(HttpStatusCode.Forbidden, Rejected);
                case "throttled": return FromBackend((HttpStatusCode)429, "{\"success\":false}");
                case "busy": return FromBackend(HttpStatusCode.ServiceUnavailable, "{\"success\":false}");
                case "server_error": return FromBackend(HttpStatusCode.InternalServerError, "{\"success\":false}");
                case "route_not_served": return FromBackend((HttpStatusCode)421, "{\"success\":false}");
                case "empty_body": return FromBackend(HttpStatusCode.OK, string.Empty);
                case "json_null": return FromBackend(HttpStatusCode.OK, "null");
                case "broken_json": return FromBackend(HttpStatusCode.OK, "{\"ConfigVersion\":");
                default: throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
            }
        }

        // ------------------------------------------------------------ the named address answers

        [Fact]
        public async Task A_config_of_the_backend_at_the_named_address_moves_the_run_there()
        {
            _handler.At(Legacy, FromBackend(HttpStatusCode.OK, ConfigAtTarget));

            var config = await _client.TryMoveToAsync(TenantId, Legacy);

            Assert.Equal(9, config.ConfigVersion);
            Assert.Equal(Legacy, _endpoints.Current);
            Assert.Null(_endpoints.Fallback);   // the config sent the run there: no fallback
            var call = Assert.Single(_handler.Calls);
            Assert.Equal("legacy.example", call.Host);
            Assert.Equal(ConfigPath, call.AbsolutePath);
            Assert.Equal("?tenantId=" + TenantId, call.Query);
            Assert.Contains(
                "[WARN] Endpoint migration: https://legacy.example, the address the backend named for this device, answered. " +
                "Using it for this run instead of https://device.example.",
                _tmp.ReadLogs());
        }

        [Fact]
        public async Task After_the_move_a_call_goes_to_the_named_address_and_is_repeated_nowhere()
        {
            _handler.At(Third, FromBackend(HttpStatusCode.OK, ConfigAtTarget), Fails(InterceptionFixtures.ConnectionRefused()));
            await _client.TryMoveToAsync(TenantId, Third);

            await Assert.ThrowsAsync<HttpRequestException>(() => _client.GetAgentConfigAsync(TenantId));

            Assert.Equal(2, _handler.CallsTo(Third).Count);
            Assert.Empty(_handler.CallsTo(Device));
            Assert.Empty(_handler.CallsTo(Legacy));
            Assert.Equal(Third, _endpoints.Current);
        }

        [Fact]
        public async Task A_run_on_the_fallback_address_that_moves_is_no_longer_a_fallback()
        {
            using var handler = new HostRoutingHandler();
            var endpoints = new BackendEndpointSelector(Device, Legacy);
            endpoints.SettleOnFallback("connect", "refused");
            using var client = NewClient(handler, endpoints);
            handler.At(Third, FromBackend(HttpStatusCode.OK, ConfigAtTarget));

            var config = await client.TryMoveToAsync(TenantId, Third);

            Assert.Equal(9, config.ConfigVersion);
            Assert.Equal(Third, endpoints.Current);
            Assert.Null(endpoints.Fallback);
            Assert.Contains("Using it for this run instead of https://legacy.example.", _tmp.ReadLogs());
        }

        // ------------------------------------------------------------ the named address gives no config

        [Theory]
        [InlineData("connection_refused", "connect: ")]
        [InlineData("name_not_resolved", "dns: ")]
        [InlineData("certificate_required", "client_certificate_not_received: http 403 without the backend's echo, page \"Web App - Unavailable\")")]
        [InlineData("stopped_app", "endpoint_stopped: http 403 without the backend's echo, page \"Web App - Unavailable\")")]
        [InlineData("page_with_200", "foreign_response: http 200 without the backend's echo, page \"Example Gateway - Notification\")")]
        [InlineData("json_without_echo", "http 200 without the backend's echo)")]
        [InlineData("unauthorized", "http 401 from the backend)")]
        [InlineData("rejected", "http 403 from the backend)")]
        [InlineData("throttled", "http 429 from the backend)")]
        [InlineData("busy", "http 503 from the backend)")]
        [InlineData("server_error", "server_error: http 500)")]
        [InlineData("route_not_served", "server_error: http 421)")]
        [InlineData("empty_body", "no configuration in the answer)")]
        [InlineData("json_null", "no configuration in the answer)")]
        [InlineData("broken_json", "Json")]
        public async Task An_address_that_gives_no_config_of_the_backend_leaves_the_run_where_it_is(string kind, string why)
        {
            _handler.At(Legacy, NoConfig(kind));

            var config = await _client.TryMoveToAsync(TenantId, Legacy);

            Assert.Null(config);
            Assert.Equal(Device, _endpoints.Current);
            Assert.Null(_endpoints.Fallback);
            Assert.Single(_handler.CallsTo(Legacy));   // asked once, no retry and no error report
            Assert.Empty(_handler.CallsTo(Device));
            var log = _tmp.ReadLogs();
            Assert.Contains(
                "[WARN] Endpoint migration: https://legacy.example, the address the backend named for this device, is not usable (" + why,
                log);
            Assert.Contains("Staying with https://device.example for this run.", log);
            Assert.DoesNotContain("[ERROR]", log);
        }

        [Fact]
        public async Task A_named_address_that_does_not_answer_is_given_up_at_the_time_limit()
        {
            _client.EndpointProbeTimeout = TimeSpan.FromMilliseconds(150);
            var aborted = false;
            _handler.At(Legacy, HangsUntilAborted(() => aborted = true));

            var config = await _client.TryMoveToAsync(TenantId, Legacy);

            Assert.Null(config);
            Assert.True(aborted);
            Assert.Equal(Device, _endpoints.Current);
            Assert.Contains("is not usable (timeout: ", _tmp.ReadLogs());
        }

        [Fact]
        public async Task A_run_on_the_fallback_address_that_stays_keeps_its_record()
        {
            using var handler = new HostRoutingHandler();
            var endpoints = new BackendEndpointSelector(Device, Legacy);
            endpoints.SettleOnFallback("connect", "refused");
            using var client = NewClient(handler, endpoints);
            handler.At(Third, Fails(InterceptionFixtures.ConnectionRefused()));

            var config = await client.TryMoveToAsync(TenantId, Third);

            Assert.Null(config);
            Assert.Equal(Legacy, endpoints.Current);
            Assert.Equal("connect", endpoints.Fallback!.Reason);
            Assert.Contains("Staying with https://legacy.example for this run.", _tmp.ReadLogs());
        }

        // ------------------------------------------------------------ the bootstrap token

        [Fact]
        public async Task A_client_with_the_bootstrap_token_never_asks_a_named_address()
        {
            using var handler = new HostRoutingHandler();
            var endpoints = new BackendEndpointSelector(Device);
            using var client = NewClient(handler, endpoints, bootstrapToken: "token-1");
            handler.At(Legacy, FromBackend(HttpStatusCode.OK, ConfigAtTarget));

            var config = await client.TryMoveToAsync(TenantId, Legacy);

            Assert.Null(config);
            Assert.Empty(handler.Calls);
            Assert.Equal(Device, endpoints.Current);
            var log = _tmp.ReadLogs();
            Assert.Contains(
                "this device authenticates with the bootstrap token, which is never sent to a named address (https://legacy.example). " +
                "Staying with https://device.example for this run.",
                log);
            Assert.DoesNotContain("is not usable", log);
        }

        // ------------------------------------------------------------ the config service around it

        [Fact]
        public async Task A_move_makes_the_config_of_the_named_address_the_current_and_the_cached_one()
        {
            _handler.At(Device, FromBackend(HttpStatusCode.OK, ConfigInUse));
            _handler.At(Legacy, FromBackend(HttpStatusCode.OK, ConfigAtTarget));
            var service = new InMemoryConfigService(_client, TenantId, _logger);
            await service.FetchConfigAsync();   // the fetch that delivered the target

            var moved = await service.TryMoveToAsync(Legacy);

            Assert.Equal(9, moved.ConfigVersion);
            Assert.Same(moved, service.CurrentConfig);
            Assert.Same(moved, service.Cached);
            Assert.Equal(RemoteConfigFetchOutcome.Succeeded, service.LastFetchOutcome);
            Assert.Equal(1, service.LastFetchAttempts);
            Assert.Contains(
                "[INFO] Remote config fetched from the named address: ConfigVersion=9, GatherRules=0",
                _tmp.ReadLogs());
        }

        [Theory]
        [InlineData("certificate_required")]
        [InlineData("rejected")]
        [InlineData("connection_refused")]
        public async Task A_move_that_fails_changes_nothing_counts_no_failure_and_reports_nothing(string kind)
        {
            _handler.At(Device, FromBackend(HttpStatusCode.OK, ConfigInUse));
            _handler.At(Legacy, NoConfig(kind));
            var distress = new FakeDistressReporter();
            var tracker = new AuthFailureTracker(maxFailures: 5, timeoutMinutes: 0, SystemClock.Instance, _logger, distress);
            var service = new InMemoryConfigService(
                _client, TenantId, _logger, new EmergencyReporter(_client, "session-1", TenantId, "2.0.0", _logger), tracker);
            var inUse = await service.FetchConfigAsync();

            var moved = await service.TryMoveToAsync(Legacy);

            Assert.Null(moved);
            Assert.Same(inUse, service.CurrentConfig);
            Assert.Same(inUse, service.Cached);
            Assert.Equal(RemoteConfigFetchOutcome.Succeeded, service.LastFetchOutcome);
            Assert.Null(service.LastFetchFailureType);
            Assert.Equal(0, tracker.ConsecutiveFailures);
            Assert.Empty(distress.Calls);
            Assert.DoesNotContain(_handler.Calls, call => call.AbsolutePath == ErrorPath);
            Assert.Equal(Device, _endpoints.Current);
        }
    }
}
