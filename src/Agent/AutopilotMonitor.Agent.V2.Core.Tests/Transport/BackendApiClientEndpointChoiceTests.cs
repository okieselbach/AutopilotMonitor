#nullable enable
using System;
using System.Linq;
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
using AutopilotMonitor.Shared.Models;
using Xunit;
using static AutopilotMonitor.Agent.V2.Core.Tests.Harness.HostAnswers;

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
        private async Task<EndpointFallback> FallBackFromAsync(HostAnswer atPreferred)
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

        // ------------------------------------------------------------ a page at the fallback address

        private HostAnswer PreferredAnswer(string kind)
        {
            switch (kind)
            {
                case "name_not_resolved": return Fails(InterceptionFixtures.NameResolutionFailure());
                case "connection_refused": return Fails(InterceptionFixtures.ConnectionRefused());
                case "handshake_failed": return Fails(InterceptionFixtures.HandshakeFailure());
                case "no_answer_in_time":
                    _client.EndpointProbeTimeout = TimeSpan.FromMilliseconds(50);
                    return HangsUntilAborted();
                case "platform_error": return NotFromBackend(HttpStatusCode.BadGateway, "Bad Gateway", "text/plain");
                case "backend_error": return FromBackend(HttpStatusCode.InternalServerError, "{}");
                case "stopped_app": return NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.StoppedAppPage);
                case "untrusted_certificate": return Fails(InterceptionFixtures.TrustFailure());
                case "certificate_required": return NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage);
                case "proxy_page": return NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.ProxyPage);
                case "block_page_with_200": return NotFromBackend(HttpStatusCode.OK, InterceptionFixtures.ProxyPage);
                default: throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
            }
        }

        [Theory]
        [InlineData("name_not_resolved", "dns")]
        [InlineData("connection_refused", "connect")]
        [InlineData("handshake_failed", "tls")]
        [InlineData("no_answer_in_time", "timeout")]
        [InlineData("platform_error", "server_error")]
        [InlineData("backend_error", "server_error")]
        [InlineData("stopped_app", "endpoint_stopped")]
        public async Task A_page_at_the_fallback_address_is_a_failed_send_while_the_preferred_address_may_answer_later(string preferred, string reason)
        {
            _handler.At(Device, PreferredAnswer(preferred));
            _handler.At(Legacy, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage));

            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _client.GetAgentConfigAsync(TenantId));

            Assert.Equal(
                "No answer of the backend at legacy.example: http 403 without the backend's echo, page \"Web App - Unavailable\" (client_certificate_not_received).",
                ex.Message);
            Assert.True(_endpoints.AwaitsStartDecision);
            Assert.True(_endpoints.SettleUnreachable());
            Assert.Equal($"preferred: {reason}; fallback: client_certificate_not_received", _endpoints.Fallback!.Detail);
        }

        [Theory]
        [InlineData(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage)]
        [InlineData(HttpStatusCode.Forbidden, InterceptionFixtures.StoppedAppPage)]
        [InlineData(HttpStatusCode.Forbidden, InterceptionFixtures.ProxyPage)]
        [InlineData(HttpStatusCode.Unauthorized, InterceptionFixtures.ProxyPage)]
        public async Task Every_401_or_403_the_backend_did_not_write_is_such_a_page(HttpStatusCode status, string page)
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, NotFromBackend(status, page));

            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _client.GetAgentConfigAsync(TenantId));

            Assert.StartsWith($"No answer of the backend at legacy.example: http {(int)status} without the backend's echo", ex.Message);
            Assert.True(_endpoints.AwaitsStartDecision);
            Assert.Equal(Device, _endpoints.Current);
        }

        [Theory]
        [InlineData("untrusted_certificate", "server_certificate")]
        [InlineData("certificate_required", "client_certificate_not_received")]
        [InlineData("proxy_page", "foreign_response")]
        [InlineData("block_page_with_200", "foreign_response")]
        public async Task A_page_at_the_fallback_address_stays_the_answer_when_the_network_path_answered_at_the_preferred_address_as_well(string preferred, string reason)
        {
            _handler.At(Device, PreferredAnswer(preferred));
            _handler.At(Legacy, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage));

            var ex = await Assert.ThrowsAsync<BackendAuthException>(() => _client.GetAgentConfigAsync(TenantId));

            Assert.True(ex.IsForeignResponse);
            Assert.Contains("legacy.example", ex.Message);
            Assert.True(_endpoints.AwaitsStartDecision);
            Assert.True(_endpoints.SettleUnreachable());
            Assert.Equal($"preferred: {reason}; fallback: client_certificate_not_received", _endpoints.Fallback!.Detail);
        }

        [Fact]
        public async Task A_busy_page_at_the_fallback_address_is_asked_again_as_before()
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, (_, __) =>
            {
                var busy = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                busy.Headers.TryAddWithoutValidation("Retry-After", "0");
                return Task.FromResult(busy);
            });

            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _client.GetAgentConfigAsync(TenantId));

            // The three tries of the one call, each at the preferred address first.
            Assert.DoesNotContain("No answer of the backend", ex.Message);
            Assert.Equal(3, _handler.CallsTo(Device).Count);
            Assert.Equal(3, _handler.CallsTo(Legacy).Count);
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

        [Theory]
        [InlineData(HttpStatusCode.ServiceUnavailable)]
        [InlineData(HttpStatusCode.BadGateway)]
        [InlineData((HttpStatusCode)407)]
        [InlineData(HttpStatusCode.NotFound)]
        [InlineData(HttpStatusCode.OK)]
        public async Task An_error_report_that_meets_a_page_at_the_preferred_address_goes_to_the_fallback_address(HttpStatusCode status)
        {
            _handler.At(Device, NotFromBackend(status, InterceptionFixtures.ProxyPage));
            _handler.At(Legacy, FromBackend(HttpStatusCode.OK));

            Assert.True(await _client.ReportAgentErrorAsync(ErrorReport()));

            Assert.Single(_handler.CallsTo(Device));
            Assert.Single(_handler.CallsTo(Legacy));
        }

        [Fact]
        public async Task An_error_report_that_meets_the_page_of_a_stopped_app_at_the_preferred_address_goes_to_the_fallback_address()
        {
            _handler.At(Device, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.StoppedAppPage));
            _handler.At(Legacy, FromBackend(HttpStatusCode.OK));

            Assert.True(await _client.ReportAgentErrorAsync(ErrorReport()));

            Assert.Single(_handler.CallsTo(Device));
            Assert.Single(_handler.CallsTo(Legacy));
        }

        [Fact]
        public async Task An_error_status_without_a_body_at_the_preferred_address_is_no_answer_of_the_backend()
        {
            _handler.At(Device, NotFromBackend(HttpStatusCode.BadGateway));
            _handler.At(Legacy, FromBackend(HttpStatusCode.OK));

            Assert.True(await _client.ReportAgentErrorAsync(ErrorReport()));

            Assert.Single(_handler.CallsTo(Device));
            Assert.Single(_handler.CallsTo(Legacy));
        }

        [Theory]
        [InlineData(HttpStatusCode.OK)]
        [InlineData(HttpStatusCode.BadRequest)]
        [InlineData(HttpStatusCode.Forbidden)]
        [InlineData((HttpStatusCode)429)]
        [InlineData(HttpStatusCode.InternalServerError)]
        public async Task An_error_report_the_backend_answered_at_the_preferred_address_is_sent_once_whatever_the_status(HttpStatusCode status)
        {
            _handler.At(Device, FromBackend(status, "{\"code\":\"Example\"}"));
            _handler.At(Legacy, FromBackend(HttpStatusCode.OK));

            Assert.True(await _client.ReportAgentErrorAsync(ErrorReport()));

            Assert.Single(_handler.CallsTo(Device));
            Assert.Empty(_handler.CallsTo(Legacy));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("\r\n")]
        public async Task An_empty_200_at_the_preferred_address_counts_without_the_echo(string? body)
        {
            _handler.At(Device, NotFromBackend(HttpStatusCode.OK, body));
            _handler.At(Legacy, FromBackend(HttpStatusCode.OK));

            Assert.True(await _client.ReportAgentErrorAsync(ErrorReport()));

            Assert.Single(_handler.CallsTo(Device));
            Assert.Empty(_handler.CallsTo(Legacy));
        }

        [Theory]
        [InlineData(HttpStatusCode.ServiceUnavailable)]
        [InlineData(HttpStatusCode.NotFound)]
        [InlineData(HttpStatusCode.OK)]
        public async Task The_last_address_of_an_error_report_takes_a_page_as_delivered_as_before(HttpStatusCode status)
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, NotFromBackend(status, InterceptionFixtures.ProxyPage));

            Assert.True(await _client.ReportAgentErrorAsync(ErrorReport()));

            Assert.Single(_handler.CallsTo(Device));
            Assert.Single(_handler.CallsTo(Legacy));
        }

        [Fact]
        public async Task A_client_with_a_single_address_takes_a_page_as_delivered_as_before()
        {
            using var handler = new HostRoutingHandler();
            using var client = NewClient(handler, new BackendEndpointSelector(Device));
            handler.At(Device, NotFromBackend(HttpStatusCode.ServiceUnavailable, InterceptionFixtures.ProxyPage));

            Assert.True(await client.ReportAgentErrorAsync(ErrorReport()));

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
                _client, TenantId, _logger, new EmergencyReporter(_client, "session-1", TenantId, "2.0.0", _logger), tracker);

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
            var service = new InMemoryConfigService(_client, TenantId, _logger);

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

        [Theory]
        [InlineData(InterceptionFixtures.CertificateRequiredPage)]
        [InlineData(InterceptionFixtures.StoppedAppPage)]
        public async Task A_page_at_the_fallback_address_does_not_end_the_rounds_of_the_start_fetch(string page)
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()), FromBackend(HttpStatusCode.OK, ConfigJson));
            _handler.At(Legacy, NotFromBackend(HttpStatusCode.Forbidden, page));
            var distress = new FakeDistressReporter();
            var tracker = new AuthFailureTracker(maxFailures: 5, timeoutMinutes: 0, SystemClock.Instance, _logger, distress);
            var service = new InMemoryConfigService(
                _client, TenantId, _logger, new EmergencyReporter(_client, "session-1", TenantId, "2.0.0", _logger), tracker);

            var config = await service.FetchConfigAsync(retryOnTransientErrors: true);

            Assert.Equal(7, config.ConfigVersion);
            Assert.Equal(RemoteConfigFetchOutcome.Succeeded, service.LastFetchOutcome);
            Assert.Equal(2, service.LastFetchAttempts);
            Assert.Equal(
                new[] { "device.example", "legacy.example", "device.example" },
                _handler.Calls.Select(call => call.Host).ToArray());
            Assert.Equal(Device, _endpoints.Current);
            Assert.Null(_endpoints.Fallback);
            Assert.Empty(distress.Calls);
        }

        [Fact]
        public async Task A_start_fetch_that_meets_the_page_in_every_round_ends_as_one_that_found_no_address()
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.StoppedAppPage));
            var distress = new FakeDistressReporter();
            var tracker = new AuthFailureTracker(maxFailures: 5, timeoutMinutes: 0, SystemClock.Instance, _logger, distress);
            var service = new InMemoryConfigService(_client, TenantId, _logger, emergencyReporter: null, tracker: tracker);

            await service.FetchConfigAsync(retryOnTransientErrors: true);

            var rounds = 1 + RemoteConfigService.InitialFetchRetryBackoff.Length;
            Assert.Equal(RemoteConfigFetchOutcome.UsedDefaults, service.LastFetchOutcome);
            Assert.Equal(rounds, service.LastFetchAttempts);
            Assert.Equal(2 * rounds, _handler.Calls.Count);
            Assert.Null(service.LastFetchAuthStatusCode);
            // As the answer of a run that stands there, the page of a stopped app counts toward the shutdown.
            Assert.Equal(0, tracker.ConsecutiveFailures);
            Assert.Empty(distress.Calls);
            Assert.True(_endpoints.AwaitsStartDecision);
        }

        [Fact]
        public async Task A_network_path_that_answers_at_both_addresses_ends_the_start_fetch_in_its_first_round()
        {
            _handler.At(Device, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.ProxyPage));
            _handler.At(Legacy, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage));
            var service = new InMemoryConfigService(_client, TenantId, _logger);

            await service.FetchConfigAsync(retryOnTransientErrors: true);

            Assert.Equal(1, service.LastFetchAttempts);
            Assert.Equal(403, service.LastFetchAuthStatusCode);
            Assert.Equal(2, _handler.Calls.Count);
        }
    }
}
