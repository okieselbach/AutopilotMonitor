#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Agent.V2.Core.Configuration;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Transport;
using AutopilotMonitor.Agent.V2.Core.Security;
using AutopilotMonitor.Agent.V2.Core.Tests.Harness;
using AutopilotMonitor.Agent.V2.Core.Transport;
using AutopilotMonitor.DecisionCore.Engine;
using AutopilotMonitor.Shared.Models;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Transport
{
    /// <summary>
    /// How <see cref="BackendApiClient"/> chooses between two addresses with the first config fetch
    /// of the process: the preferred address first, the fallback address only when the preferred
    /// one gives no answer of the backend or an error nothing explains. A verdict of the backend
    /// on the device holds at whichever address gave it.
    /// </summary>
    public sealed class BackendApiClientEndpointChoiceTests : IDisposable
    {
        private const string Device = "https://device.example";
        private const string Legacy = "https://legacy.example";
        private const string TenantId = "11111111-1111-1111-1111-111111111111";
        private const string ConfigJson = "{\"ConfigVersion\":7}";

        private const string ConfigPath = "/api/agent/config";
        private const string ErrorPath = "/api/agent/error";

        // Ends a call that nothing aborts or abandons, so a missing time limit fails its test
        // instead of hanging the run.
        private static readonly TimeSpan SafetyNet = TimeSpan.FromSeconds(15);

        private readonly TempDirectory _tmp = new TempDirectory();
        private readonly AgentLogger _logger;
        private readonly HostRoutingHandler _handler = new HostRoutingHandler();
        private readonly BackendEndpointSelector _endpoints = new BackendEndpointSelector(Device, Legacy);
        private readonly BackendApiClient _client;

        public BackendApiClientEndpointChoiceTests()
        {
            _logger = new AgentLogger(_tmp.Path, AgentLogLevel.Debug);
            _client = NewClient(_handler, _endpoints);
        }

        public void Dispose()
        {
            _client.Dispose();   // disposes the handler, which ends every call still hanging
            _tmp.Dispose();
        }

        private BackendApiClient NewClient(HostRoutingHandler handler, BackendEndpointSelector endpoints) =>
            new BackendApiClient(
                new HttpClient(handler),
                endpoints,
                manufacturer: "Contoso",
                model: "TestBox",
                serialNumber: "SN123",
                useBootstrapTokenAuth: false,
                bootstrapToken: null,
                agentVersion: "2.0.0",
                logger: _logger);

        // ------------------------------------------------------------ answers

        private delegate Task<HttpResponseMessage> Answer(HttpRequestMessage request, CancellationToken abort);

        /// <summary>An answer of the backend: it echoes the request's correlation id.</summary>
        private static Answer FromBackend(HttpStatusCode status, string? body = null, int? retryAfterSeconds = null) =>
            (request, _) =>
            {
                var response = new HttpResponseMessage(status);
                if (body != null) response.Content = new StringContent(body, Encoding.UTF8, "application/json");
                if (request.Headers.TryGetValues(ResponseOriginClassifier.CorrelationIdHeader, out var ids))
                    response.Headers.TryAddWithoutValidation(ResponseOriginClassifier.CorrelationIdHeader, ids);
                if (retryAfterSeconds.HasValue)
                    response.Headers.TryAddWithoutValidation("Retry-After", retryAfterSeconds.Value.ToString());
                return Task.FromResult(response);
            };

        /// <summary>An answer of something on the network path or of the platform: no echo.</summary>
        private static Answer NotFromBackend(HttpStatusCode status, string? body = null, string mediaType = "text/html") =>
            (_, __) =>
            {
                var response = new HttpResponseMessage(status);
                if (body != null) response.Content = new StringContent(body, Encoding.UTF8, mediaType);
                return Task.FromResult(response);
            };

        private static Answer Fails(Exception failure) => (_, __) => Task.FromException<HttpResponseMessage>(failure);

        /// <summary>A call that ends only when it is aborted; <paramref name="aborted"/> hears the abort.</summary>
        private static Answer HangsUntilAborted(Action? aborted = null) =>
            async (_, abort) =>
            {
                try
                {
                    await Task.Delay(SafetyNet, abort).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    aborted?.Invoke();
                    throw;
                }
                throw new InvalidOperationException("The call was never aborted.");
            };

        /// <summary>The answer arrives after <paramref name="delay"/>.</summary>
        private static Answer After(TimeSpan delay, Answer answer) =>
            async (request, abort) =>
            {
                await Task.Delay(delay, abort).ConfigureAwait(false);
                return await answer(request, abort).ConfigureAwait(false);
            };

        // ------------------------------------------------------------ the address that answers

        [Fact]
        public async Task The_config_from_the_preferred_address_settles_the_run_on_it()
        {
            _handler.At(Device, FromBackend(HttpStatusCode.OK, ConfigJson));

            var config = await _client.GetAgentConfigAsync(TenantId);

            Assert.Equal(7, config.ConfigVersion);
            var call = Assert.Single(_handler.CallsTo(Device));
            Assert.Equal(ConfigPath, call.AbsolutePath);
            Assert.Empty(_handler.CallsTo(Legacy));
            Assert.Equal(Device, _endpoints.Current);
            Assert.False(_endpoints.AwaitsStartDecision);
            Assert.Null(_endpoints.Fallback);
        }

        [Fact]
        public async Task A_kill_signal_from_the_preferred_address_is_the_answer()
        {
            _handler.At(Device, FromBackend(HttpStatusCode.OK, "{\"ConfigVersion\":7,\"DeviceKillSignal\":true}"));

            var config = await _client.GetAgentConfigAsync(TenantId);

            Assert.True(config.DeviceKillSignal);
            Assert.Empty(_handler.CallsTo(Legacy));
            Assert.Equal(Device, _endpoints.Current);
        }

        [Theory]
        [InlineData(HttpStatusCode.Unauthorized)]
        [InlineData(HttpStatusCode.Forbidden)]
        public async Task A_rejection_of_the_device_at_the_preferred_address_is_final(HttpStatusCode status)
        {
            _handler.At(Device, FromBackend(status, "{\"success\":false,\"message\":\"Device validation failed\"}"));

            var ex = await Assert.ThrowsAsync<BackendAuthException>(() => _client.GetAgentConfigAsync(TenantId));

            Assert.Equal(ResponseOrigin.Backend, ex.Origin);
            Assert.Equal((int)status, ex.StatusCode);
            Assert.Single(_handler.CallsTo(Device));
            Assert.Empty(_handler.CallsTo(Legacy));
            Assert.Equal(Device, _endpoints.Current);
            Assert.False(_endpoints.AwaitsStartDecision);
            Assert.Null(_endpoints.Fallback);
        }

        [Fact]
        public async Task A_backend_that_throttles_at_the_preferred_address_is_no_reason_to_leave_it()
        {
            _handler.At(Device, FromBackend((HttpStatusCode)429, "{\"success\":false}"));

            await Assert.ThrowsAsync<HttpRequestException>(() => _client.GetAgentConfigAsync(TenantId));

            Assert.Single(_handler.CallsTo(Device));
            Assert.Empty(_handler.CallsTo(Legacy));
            Assert.Equal(Device, _endpoints.Current);
            Assert.False(_endpoints.AwaitsStartDecision);
        }

        [Fact]
        public async Task A_backend_that_is_busy_at_the_preferred_address_is_asked_again_there()
        {
            _handler.At(Device,
                FromBackend(HttpStatusCode.ServiceUnavailable, retryAfterSeconds: 0),
                FromBackend(HttpStatusCode.OK, ConfigJson));

            var config = await _client.GetAgentConfigAsync(TenantId);

            Assert.Equal(7, config.ConfigVersion);
            Assert.Equal(2, _handler.CallsTo(Device).Count);
            Assert.Empty(_handler.CallsTo(Legacy));
            Assert.Equal(Device, _endpoints.Current);
            Assert.Null(_endpoints.Fallback);
        }

        // ------------------------------------------------------------ the fallback address

        /// <summary>
        /// The preferred address gives <paramref name="atPreferred"/>, the fallback address the
        /// config: the run stands on the fallback address afterwards.
        /// </summary>
        private async Task<EndpointFallback> FallBackFromAsync(Answer atPreferred)
        {
            _handler.At(Device, atPreferred);
            _handler.At(Legacy, FromBackend(HttpStatusCode.OK, ConfigJson));

            var config = await _client.GetAgentConfigAsync(TenantId);

            Assert.Equal(7, config.ConfigVersion);
            Assert.Single(_handler.CallsTo(Device));
            var call = Assert.Single(_handler.CallsTo(Legacy));
            Assert.Equal(ConfigPath, call.AbsolutePath);
            Assert.Equal(Legacy, _endpoints.Current);
            Assert.False(_endpoints.AwaitsStartDecision);

            var fallback = _endpoints.Fallback;
            Assert.NotNull(fallback);
            Assert.Equal("startup", fallback!.Phase);
            return fallback;
        }

        [Fact]
        public async Task A_name_that_does_not_resolve_sends_the_run_to_the_fallback_address()
        {
            var fallback = await FallBackFromAsync(Fails(InterceptionFixtures.NameResolutionFailure()));

            Assert.Equal("dns", fallback.Reason);
            Assert.Contains("NameResolutionFailure", fallback.Detail);
        }

        [Fact]
        public async Task A_refused_connection_sends_the_run_to_the_fallback_address()
        {
            var fallback = await FallBackFromAsync(Fails(InterceptionFixtures.ConnectionRefused()));

            Assert.Equal("connect", fallback.Reason);
        }

        [Fact]
        public async Task A_failed_handshake_sends_the_run_to_the_fallback_address()
        {
            var fallback = await FallBackFromAsync(Fails(InterceptionFixtures.HandshakeFailure()));

            Assert.Equal("tls", fallback.Reason);
        }

        [Fact]
        public async Task A_server_certificate_the_device_does_not_trust_sends_the_run_to_the_fallback_address()
        {
            var fallback = await FallBackFromAsync(Fails(InterceptionFixtures.TrustFailure()));

            Assert.Equal("server_certificate", fallback.Reason);
        }

        [Fact]
        public async Task A_call_that_is_still_open_at_the_time_limit_sends_the_run_to_the_fallback_address()
        {
            _client.EndpointProbeTimeout = TimeSpan.FromMilliseconds(150);
            var aborted = false;

            var fallback = await FallBackFromAsync(HangsUntilAborted(() => aborted = true));

            Assert.Equal("timeout", fallback.Reason);
            // The call is ended, not only left behind: an open connection attempt would outlive the choice.
            Assert.True(aborted);
        }

        [Fact]
        public async Task A_call_that_does_not_notice_its_abort_is_given_up_after_the_grace_time()
        {
            _client.EndpointProbeTimeout = TimeSpan.FromMilliseconds(100);
            _client.EndpointProbeAbortGrace = TimeSpan.FromMilliseconds(100);

            var fallback = await FallBackFromAsync(_handler.HangsWhateverHappens());

            Assert.Equal("timeout", fallback.Reason);
            Assert.Contains("No answer within", fallback.Detail);
        }

        [Fact]
        public async Task The_page_that_asks_for_a_client_certificate_sends_the_run_to_the_fallback_address()
        {
            var fallback = await FallBackFromAsync(
                NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage));

            Assert.Equal("client_certificate_not_received", fallback.Reason);
        }

        [Fact]
        public async Task The_page_of_a_proxy_sends_the_run_to_the_fallback_address()
        {
            var fallback = await FallBackFromAsync(
                NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.ProxyPage));

            Assert.Equal("foreign_response", fallback.Reason);
            Assert.Contains(InterceptionFixtures.ProxyPageTitle, fallback.Detail);
        }

        [Fact]
        public async Task A_block_page_served_with_200_sends_the_run_to_the_fallback_address()
        {
            var fallback = await FallBackFromAsync(
                NotFromBackend(HttpStatusCode.OK, InterceptionFixtures.ProxyPage));

            Assert.Equal("foreign_response", fallback.Reason);
        }

        [Fact]
        public async Task The_page_of_a_stopped_app_sends_the_run_to_the_fallback_address()
        {
            var fallback = await FallBackFromAsync(
                NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.StoppedAppPage));

            Assert.Equal("endpoint_stopped", fallback.Reason);
        }

        [Fact]
        public async Task An_error_of_the_backend_that_nothing_explains_sends_the_run_to_the_fallback_address()
        {
            var fallback = await FallBackFromAsync(
                FromBackend(HttpStatusCode.InternalServerError, "{\"success\":false}"));

            Assert.Equal("server_error", fallback.Reason);
            Assert.Equal("http 500", fallback.Detail);
        }

        [Theory]
        [InlineData(HttpStatusCode.BadGateway)]
        [InlineData(HttpStatusCode.ServiceUnavailable)]
        [InlineData(HttpStatusCode.GatewayTimeout)]
        public async Task A_server_error_of_the_platform_sends_the_run_to_the_fallback_address(HttpStatusCode status)
        {
            var fallback = await FallBackFromAsync(NotFromBackend(status, "The service is unavailable.", "text/plain"));

            Assert.Equal("server_error", fallback.Reason);
        }

        [Fact]
        public async Task A_rejection_of_the_device_at_the_fallback_address_settles_the_run_there()
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, FromBackend(HttpStatusCode.Forbidden, "{\"success\":false}"));

            var ex = await Assert.ThrowsAsync<BackendAuthException>(() => _client.GetAgentConfigAsync(TenantId));

            Assert.Equal(ResponseOrigin.Backend, ex.Origin);
            Assert.Equal(Legacy, _endpoints.Current);
            Assert.False(_endpoints.AwaitsStartDecision);
            Assert.Equal("connect", _endpoints.Fallback!.Reason);
        }

        [Fact]
        public async Task The_time_limit_holds_only_for_the_first_call_to_the_preferred_address()
        {
            // Shorter than both answers below: the fallback address and a later call to the
            // preferred address have the time of the client, as before.
            _client.EndpointProbeTimeout = TimeSpan.FromMilliseconds(50);
            var late = TimeSpan.FromMilliseconds(400);

            _handler.At(Device, HangsUntilAborted());
            _handler.At(Legacy, After(late, FromBackend(HttpStatusCode.OK, ConfigJson)));
            var config = await _client.GetAgentConfigAsync(TenantId);
            Assert.Equal(7, config.ConfigVersion);
            Assert.Equal(Legacy, _endpoints.Current);

            var settled = new BackendEndpointSelector(Device, Legacy);
            using var handler = new HostRoutingHandler();
            using var client = NewClient(handler, settled);
            client.EndpointProbeTimeout = TimeSpan.FromMilliseconds(50);
            handler.At(Device,
                FromBackend(HttpStatusCode.OK, ConfigJson),
                After(late, FromBackend(HttpStatusCode.OK, "{\"ConfigVersion\":8}")));
            await client.GetAgentConfigAsync(TenantId);

            var second = await client.GetAgentConfigAsync(TenantId);

            Assert.Equal(8, second.ConfigVersion);
            Assert.Empty(handler.CallsTo(Legacy));
        }

        // ------------------------------------------------------------ no address answers

        [Fact]
        public async Task When_neither_address_answers_the_call_fails_as_at_the_fallback_address_and_the_choice_stays_open()
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, Fails(new HttpRequestException("legacy did not answer", new WebException("no name", WebExceptionStatus.NameResolutionFailure))));

            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _client.GetAgentConfigAsync(TenantId));

            Assert.Equal("legacy did not answer", ex.Message);
            Assert.True(_endpoints.AwaitsStartDecision);
            Assert.Equal(Device, _endpoints.Current);
            Assert.Null(_endpoints.Fallback);
        }

        [Fact]
        public async Task The_next_round_tries_the_preferred_address_again()
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()), FromBackend(HttpStatusCode.OK, ConfigJson));
            _handler.At(Legacy, Fails(InterceptionFixtures.NameResolutionFailure()));
            await Assert.ThrowsAsync<HttpRequestException>(() => _client.GetAgentConfigAsync(TenantId));

            var config = await _client.GetAgentConfigAsync(TenantId);

            Assert.Equal(7, config.ConfigVersion);
            Assert.Equal(2, _handler.CallsTo(Device).Count);
            Assert.Single(_handler.CallsTo(Legacy));
            Assert.Equal(Device, _endpoints.Current);
            Assert.False(_endpoints.AwaitsStartDecision);
            Assert.Null(_endpoints.Fallback);
        }

        [Fact]
        public async Task A_run_that_found_no_address_stays_with_the_fallback_address_and_says_what_each_one_gave()
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, Fails(InterceptionFixtures.NameResolutionFailure()));
            await Assert.ThrowsAsync<HttpRequestException>(() => _client.GetAgentConfigAsync(TenantId));

            Assert.True(_endpoints.SettleUnreachable());

            Assert.Equal(Legacy, _endpoints.Current);
            Assert.Equal("unreachable", _endpoints.Fallback!.Reason);
            Assert.Equal("preferred: connect; fallback: dns", _endpoints.Fallback.Detail);
        }

        [Fact]
        public async Task An_answer_of_the_network_path_at_both_addresses_leaves_the_choice_open()
        {
            _handler.At(Device, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.ProxyPage));
            _handler.At(Legacy, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage));

            var ex = await Assert.ThrowsAsync<BackendAuthException>(() => _client.GetAgentConfigAsync(TenantId));

            // The failure the caller sees is the one of the fallback address, as before.
            Assert.True(ex.IsForeignResponse);
            Assert.Contains("legacy.example", ex.Message);
            Assert.True(_endpoints.AwaitsStartDecision);

            Assert.True(_endpoints.SettleUnreachable());
            Assert.Equal("preferred: foreign_response; fallback: client_certificate_not_received", _endpoints.Fallback!.Detail);
        }

        // ------------------------------------------------------------ after the choice

        [Fact]
        public async Task After_a_fallback_every_call_goes_to_the_fallback_address()
        {
            await FallBackFromAsync(Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy,
                FromBackend(HttpStatusCode.OK, ConfigJson),
                FromBackend(HttpStatusCode.OK, "{}"),
                FromBackend(HttpStatusCode.OK, "{}"));

            await _client.GetAgentConfigAsync(TenantId);
            await _client.RegisterSessionAsync(new SessionRegistration());
            await _client.GetDiagnosticsUploadUrlAsync(TenantId, "session-1", "diag.zip");

            Assert.Single(_handler.CallsTo(Device));
            Assert.Equal(
                new[] { ConfigPath, ConfigPath, "/api/agent/register-session", "/api/agent/upload-url" },
                _handler.CallsTo(Legacy).Select(call => call.AbsolutePath).ToArray());
        }

        [Fact]
        public async Task After_the_preferred_address_answered_a_single_failure_there_does_not_move_the_run()
        {
            _handler.At(Device, FromBackend(HttpStatusCode.OK, ConfigJson), Fails(InterceptionFixtures.ConnectionRefused()));
            await _client.GetAgentConfigAsync(TenantId);

            await Assert.ThrowsAsync<HttpRequestException>(() => _client.GetAgentConfigAsync(TenantId));

            Assert.Equal(2, _handler.CallsTo(Device).Count);
            Assert.Empty(_handler.CallsTo(Legacy));
            Assert.Equal(Device, _endpoints.Current);
        }

        [Fact]
        public async Task A_client_with_a_single_address_asks_only_that_address()
        {
            var single = new BackendEndpointSelector(Device);
            using var handler = new HostRoutingHandler();
            using var client = NewClient(handler, single);
            handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));

            await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAgentConfigAsync(TenantId));

            Assert.Single(handler.Calls);
            Assert.False(single.AwaitsStartDecision);
            Assert.Null(single.Fallback);
        }

        // ------------------------------------------------------------ what the log says

        [Fact]
        public async Task A_fallback_at_start_is_one_warning_and_no_error()
        {
            await FallBackFromAsync(Fails(InterceptionFixtures.ConnectionRefused()));

            var log = _tmp.ReadLogs();
            Assert.DoesNotContain("[ERROR]", log);
            Assert.Contains("[WARN] Backend address https://device.example is not usable (connect: ", log);
            Assert.Contains("Using https://legacy.example for this run.", log);
            // The chain of the failed call is kept for an investigation, at the level of mechanics.
            Assert.Contains("[DEBUG] GetAgentConfigAsync GET https://device.example/api/agent/config", log);
            Assert.Contains("transport failure exception chain", log);
        }

        [Fact]
        public async Task A_failure_at_the_fallback_address_is_logged_as_the_error_it_is()
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, Fails(InterceptionFixtures.NameResolutionFailure()));

            await Assert.ThrowsAsync<HttpRequestException>(() => _client.GetAgentConfigAsync(TenantId));

            var log = _tmp.ReadLogs();
            Assert.Contains("[ERROR] GetAgentConfigAsync GET https://legacy.example/api/agent/config", log);
            Assert.DoesNotContain("[ERROR] GetAgentConfigAsync GET https://device.example", log);
            Assert.DoesNotContain("[WARN] Backend address", log);
        }

        // ------------------------------------------------------------ the error report

        private static AgentErrorReport ErrorReport() =>
            new AgentErrorReport
            {
                SessionId = "22222222-2222-2222-2222-222222222222",
                TenantId = TenantId,
                ErrorType = AgentErrorType.ConfigFetchFailed,
                Message = "config fetch failed",
                AgentVersion = "2.0.0",
            };

        [Fact]
        public async Task An_error_report_the_preferred_address_takes_is_sent_once()
        {
            _handler.At(Device, FromBackend(HttpStatusCode.OK, "{}"));

            Assert.True(await _client.ReportAgentErrorAsync(ErrorReport()));

            var call = Assert.Single(_handler.CallsTo(Device));
            Assert.Equal(ErrorPath, call.AbsolutePath);
            Assert.Empty(_handler.CallsTo(Legacy));
        }

        [Fact]
        public async Task An_error_report_that_does_not_arrive_at_the_preferred_address_goes_to_the_fallback_address()
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, FromBackend(HttpStatusCode.OK, "{}"));

            Assert.True(await _client.ReportAgentErrorAsync(ErrorReport()));

            Assert.Single(_handler.CallsTo(Device));
            var call = Assert.Single(_handler.CallsTo(Legacy));
            Assert.Equal(ErrorPath, call.AbsolutePath);
            // A report decides nothing: the first config fetch still chooses.
            Assert.True(_endpoints.AwaitsStartDecision);
            Assert.Equal(Device, _endpoints.Current);
        }

        [Fact]
        public async Task An_error_report_the_network_path_answered_goes_to_the_fallback_address()
        {
            _handler.At(Device, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage));
            _handler.At(Legacy, FromBackend(HttpStatusCode.OK, "{}"));

            Assert.True(await _client.ReportAgentErrorAsync(ErrorReport()));

            Assert.Single(_handler.CallsTo(Device));
            Assert.Single(_handler.CallsTo(Legacy));
        }

        [Fact]
        public async Task An_error_report_that_arrives_nowhere_is_not_delivered_and_is_tried_once_per_address()
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, Fails(InterceptionFixtures.NameResolutionFailure()));

            Assert.False(await _client.ReportAgentErrorAsync(ErrorReport()));

            Assert.Single(_handler.CallsTo(Device));
            Assert.Single(_handler.CallsTo(Legacy));
        }

        [Fact]
        public async Task An_error_report_never_goes_back_to_the_preferred_address()
        {
            Assert.True(_endpoints.SettleOnFallback("connect", null));
            _handler.At(Legacy, Fails(InterceptionFixtures.NameResolutionFailure()));

            Assert.False(await _client.ReportAgentErrorAsync(ErrorReport()));

            Assert.Single(_handler.CallsTo(Legacy));
            Assert.Empty(_handler.CallsTo(Device));
        }

        [Fact]
        public async Task An_error_report_of_a_client_with_a_single_address_is_tried_once()
        {
            using var handler = new HostRoutingHandler();
            using var client = NewClient(handler, new BackendEndpointSelector(Device));
            handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));

            Assert.False(await client.ReportAgentErrorAsync(ErrorReport()));

            Assert.Single(handler.Calls);
        }

        // ------------------------------------------------------------ the config fetch around it

        [Fact]
        public async Task A_fallback_at_start_counts_no_auth_failure_and_reports_nothing()
        {
            // The answer that would be reported as ClientCertificateNotReceived if the run had
            // only this address.
            _handler.At(Device, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage));
            _handler.At(Legacy, FromBackend(HttpStatusCode.OK, ConfigJson));
            var distress = new FakeDistressReporter();
            var tracker = new AuthFailureTracker(maxFailures: 5, timeoutMinutes: 0, SystemClock.Instance, _logger, distress);
            var service = new InMemoryConfigService(
                _client, _logger, new EmergencyReporter(_client, "session-1", TenantId, "2.0.0", _logger), tracker);

            var config = await service.FetchConfigAsync(retryOnTransientErrors: true);

            Assert.Equal(7, config.ConfigVersion);
            Assert.Equal(RemoteConfigFetchOutcome.Succeeded, service.LastFetchOutcome);
            Assert.Equal(1, service.LastFetchAttempts);
            Assert.Null(service.LastFetchFailureType);
            Assert.Equal(0, tracker.ConsecutiveFailures);
            Assert.Empty(distress.Calls);
            Assert.DoesNotContain(_handler.Calls, call => call.AbsolutePath == ErrorPath);
            Assert.Equal("client_certificate_not_received", _endpoints.Fallback!.Reason);
        }

        [Fact]
        public async Task Every_round_of_the_start_fetch_asks_the_preferred_address_first_then_the_fallback_address()
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, Fails(InterceptionFixtures.NameResolutionFailure()));
            var service = new InMemoryConfigService(_client, _logger, emergencyReporter: null, tracker: null);

            await service.FetchConfigAsync(retryOnTransientErrors: true);

            var rounds = 1 + RemoteConfigService.InitialFetchRetryBackoff.Length;
            Assert.Equal(RemoteConfigFetchOutcome.UsedDefaults, service.LastFetchOutcome);
            Assert.Equal(rounds, service.LastFetchAttempts);
            var hosts = _handler.Calls.Select(call => call.Host).ToArray();
            Assert.Equal(
                Enumerable.Range(0, rounds).SelectMany(_ => new[] { "device.example", "legacy.example" }).ToArray(),
                hosts);
            Assert.True(_endpoints.AwaitsStartDecision);
        }

        /// <summary>The real fetch through the client, without the waits and the cache file of a device.</summary>
        private sealed class InMemoryConfigService : RemoteConfigService
        {
            private AgentConfigResponse? _cached;

            public InMemoryConfigService(
                BackendApiClient client, AgentLogger logger, EmergencyReporter? emergencyReporter, AuthFailureTracker? tracker)
                : base(client, TenantId, logger, emergencyReporter, tracker)
            {
            }

            protected override Task DelayBetweenAttemptsAsync(TimeSpan delay) => Task.CompletedTask;
            protected override Task WaitForNetworkLinkAsync() => Task.CompletedTask;
            protected override void CacheConfig(AgentConfigResponse config) { _cached = config; }
            protected override AgentConfigResponse LoadCachedConfig() => _cached!;
        }

        // ------------------------------------------------------------ harness

        /// <summary>
        /// Answers by host from a script per host. The last answer of a script repeats; a host
        /// without a script fails the call, and the call is recorded either way.
        /// </summary>
        private sealed class HostRoutingHandler : HttpMessageHandler
        {
            private readonly object _gate = new object();
            private readonly Dictionary<string, Queue<Answer>> _scripts =
                new Dictionary<string, Queue<Answer>>(StringComparer.OrdinalIgnoreCase);
            private readonly List<Uri> _calls = new List<Uri>();
            private readonly TaskCompletionSource<bool> _released = new TaskCompletionSource<bool>();

            /// <summary>Replaces the script of the host of <paramref name="baseUrl"/>.</summary>
            public void At(string baseUrl, params Answer[] answers)
            {
                lock (_gate) _scripts[new Uri(baseUrl).Host] = new Queue<Answer>(answers);
            }

            public IReadOnlyList<Uri> Calls
            {
                get { lock (_gate) return _calls.ToArray(); }
            }

            public IReadOnlyList<Uri> CallsTo(string baseUrl)
            {
                var host = new Uri(baseUrl).Host;
                lock (_gate) return _calls.Where(call => string.Equals(call.Host, host, StringComparison.OrdinalIgnoreCase)).ToArray();
            }

            /// <summary>A call that ignores its abort and ends only when the handler is disposed.</summary>
            public Answer HangsWhateverHappens() =>
                async (_, __) =>
                {
                    await Task.WhenAny(_released.Task, Task.Delay(SafetyNet)).ConfigureAwait(false);
                    throw new InvalidOperationException("The call was never given up.");
                };

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Answer? answer = null;
                lock (_gate)
                {
                    _calls.Add(request.RequestUri!);
                    if (_scripts.TryGetValue(request.RequestUri!.Host, out var script) && script.Count > 0)
                        answer = script.Count > 1 ? script.Dequeue() : script.Peek();
                }

                if (answer == null)
                    throw new InvalidOperationException($"No answer scripted for {request.RequestUri!.Host}.");

                var response = await answer(request, cancellationToken).ConfigureAwait(false);
                response.RequestMessage = request;   // as HttpClientHandler does
                return response;
            }

            protected override void Dispose(bool disposing)
            {
                _released.TrySetResult(true);
                base.Dispose(disposing);
            }
        }
    }
}
