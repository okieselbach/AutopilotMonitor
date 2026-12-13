#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Transport;
using AutopilotMonitor.Agent.V2.Core.Tests.Harness;
using AutopilotMonitor.Agent.V2.Core.Transport;
using AutopilotMonitor.Shared.Models;
using Newtonsoft.Json.Linq;
using Xunit;
using static AutopilotMonitor.Agent.V2.Core.Tests.Harness.HostAnswers;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Transport
{
    /// <summary>
    /// <see cref="BackendApiClient"/> in a running agent that stands on the preferred address: a
    /// call the backend did not answer there is a failed send and no verdict; once such calls
    /// span the outage time the pending call is repeated at the fallback address. What answers
    /// at the fallback address is handled as it was before there were two addresses.
    /// </summary>
    public sealed class BackendApiClientMidRunFallbackTests : IDisposable
    {
        private const string Device = "https://device.example";
        private const string Legacy = "https://legacy.example";
        private const string TenantId = "11111111-1111-1111-1111-111111111111";
        private const string RegisterPath = "/api/agent/register-session";
        private const string Registered = "{\"success\":true,\"sessionId\":\"session-1\",\"message\":\"ok\"}";
        private const string Rejected = "{\"success\":false,\"message\":\"Device validation failed\"}";

        private static readonly DateTime Start = new DateTime(2026, 12, 13, 8, 0, 0, DateTimeKind.Utc);
        private static readonly TimeSpan Outage = TimeSpan.FromSeconds(20);

        private readonly TempDirectory _tmp = new TempDirectory();
        private readonly AgentLogger _logger;
        private readonly VirtualClock _clock = new VirtualClock(Start);
        private readonly HostRoutingHandler _handler = new HostRoutingHandler();
        private readonly BackendEndpointSelector _endpoints;
        private readonly BackendApiClient _client;

        public BackendApiClientMidRunFallbackTests()
        {
            _logger = new AgentLogger(_tmp.Path, AgentLogLevel.Debug);
            _endpoints = new BackendEndpointSelector(Device, Legacy, _clock);
            _endpoints.SettleOnPreferred();   // the first config fetch chose the preferred address
            _client = NewClient(_handler, _endpoints);
        }

        public void Dispose()
        {
            _client.Dispose();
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

        private Task<RegisterSessionResponse> RegisterAsync() => RegisterAsync(_client);

        private static Task<RegisterSessionResponse> RegisterAsync(BackendApiClient client) =>
            client.RegisterSessionAsync(new SessionRegistration { SessionId = "session-1", TenantId = TenantId });

        /// <summary>What the preferred address can give instead of an answer of the backend.</summary>
        private static HostAnswer NoBackendAnswer(string kind)
        {
            switch (kind)
            {
                case "certificate_required": return NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage);
                case "stopped_app": return NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.StoppedAppPage);
                case "proxy_page": return NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.ProxyPage);
                case "bad_gateway": return NotFromBackend(HttpStatusCode.BadGateway, "<html><head><title>502 Bad Gateway</title></head></html>");
                case "name_not_resolved": return Fails(InterceptionFixtures.NameResolutionFailure());
                case "connection_refused": return Fails(InterceptionFixtures.ConnectionRefused());
                default: throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
            }
        }

        // ------------------------------------------------------------ no verdict at the preferred address

        [Theory]
        [InlineData("certificate_required", "client_certificate_not_received")]
        [InlineData("stopped_app", "endpoint_stopped")]
        [InlineData("proxy_page", "foreign_response")]
        [InlineData("bad_gateway", "server_error")]
        public async Task A_page_at_the_preferred_address_is_a_failed_send_and_no_verdict(string kind, string reason)
        {
            _handler.At(Device, NoBackendAnswer(kind));

            // The exact type: not the BackendAuthException a single address would get.
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => RegisterAsync());

            Assert.StartsWith("No answer of the backend at device.example: http ", ex.Message);
            Assert.EndsWith($"({reason}).", ex.Message);
            Assert.Single(_handler.CallsTo(Device));
            Assert.Empty(_handler.CallsTo(Legacy));
            Assert.Equal(Device, _endpoints.Current);
            Assert.Null(_endpoints.Fallback);
        }

        [Fact]
        public async Task A_page_behind_a_redirect_is_no_answer_of_the_address_the_call_was_made_for()
        {
            _handler.At(Device, RedirectedTo("https://elsewhere.example/blocked", NoBackendAnswer("proxy_page")));

            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => RegisterAsync());

            Assert.StartsWith("No answer of the backend at device.example: http ", ex.Message);
        }

        [Fact]
        public async Task A_failed_send_at_the_preferred_address_keeps_its_own_exception()
        {
            var failure = InterceptionFixtures.ConnectionRefused();
            _handler.At(Device, Fails(failure));

            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => RegisterAsync());

            Assert.Same(failure, ex);
            Assert.Empty(_handler.CallsTo(Legacy));
        }

        [Fact]
        public async Task While_the_outage_is_younger_than_twenty_seconds_nothing_goes_to_the_fallback_address()
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, FromBackend(HttpStatusCode.OK, Registered));

            for (var i = 0; i < 5; i++)   // t = 0, 4, 8, 12, 16 s
            {
                await Assert.ThrowsAsync<HttpRequestException>(() => RegisterAsync());
                _clock.Advance(TimeSpan.FromSeconds(4));
            }

            Assert.Equal(5, _handler.CallsTo(Device).Count);
            Assert.Empty(_handler.CallsTo(Legacy));
            Assert.Equal(Device, _endpoints.Current);
        }

        // ------------------------------------------------------------ the move

        [Theory]
        [InlineData("connection_refused", "connect")]
        [InlineData("name_not_resolved", "dns")]
        [InlineData("certificate_required", "client_certificate_not_received")]
        [InlineData("stopped_app", "endpoint_stopped")]
        [InlineData("proxy_page", "foreign_response")]
        [InlineData("bad_gateway", "server_error")]
        public async Task The_second_call_of_an_outage_is_repeated_at_the_fallback_address_and_moves_the_run(string kind, string reason)
        {
            _handler.At(Device, NoBackendAnswer(kind));
            _handler.At(Legacy, FromBackend(HttpStatusCode.OK, Registered));

            await Assert.ThrowsAsync<HttpRequestException>(() => RegisterAsync());
            _clock.Advance(Outage);
            var response = await RegisterAsync();

            Assert.True(response.Success);
            Assert.Equal("session-1", response.SessionId);
            Assert.Equal(2, _handler.CallsTo(Device).Count);
            var repeated = Assert.Single(_handler.CallsTo(Legacy));
            Assert.Equal(RegisterPath, repeated.AbsolutePath);

            Assert.Equal(Legacy, _endpoints.Current);
            var fallback = _endpoints.Fallback!;
            Assert.Equal(reason, fallback.Reason);
            Assert.Equal("mid_run", fallback.Phase);
            Assert.Equal(Start + Outage, fallback.AtUtc);
            Assert.False(string.IsNullOrEmpty(fallback.Detail));
        }

        [Fact]
        public async Task After_the_move_every_call_goes_to_the_fallback_address_and_is_handled_as_before()
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy,
                FromBackend(HttpStatusCode.OK, Registered),
                NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage));
            await Assert.ThrowsAsync<HttpRequestException>(() => RegisterAsync());
            _clock.Advance(Outage);
            await RegisterAsync();

            _clock.Advance(TimeSpan.FromMinutes(5));
            var ex = await Assert.ThrowsAsync<BackendAuthException>(() => RegisterAsync());

            Assert.True(ex.IsForeignResponse);
            Assert.Contains("legacy.example", ex.Message);
            Assert.Equal(2, _handler.CallsTo(Device).Count);
            Assert.Equal(2, _handler.CallsTo(Legacy).Count);
            Assert.Equal(Legacy, _endpoints.Current);
        }

        // ------------------------------------------------------------ the fallback address does not answer either

        [Fact]
        public async Task A_failed_send_at_the_fallback_address_too_is_the_callers_and_the_run_stays()
        {
            var atFallback = InterceptionFixtures.NameResolutionFailure();
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, Fails(atFallback));

            await Assert.ThrowsAsync<HttpRequestException>(() => RegisterAsync());
            _clock.Advance(Outage);
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => RegisterAsync());

            Assert.Same(atFallback, ex);
            Assert.Single(_handler.CallsTo(Legacy));
            Assert.Equal(Device, _endpoints.Current);
            Assert.Null(_endpoints.Fallback);
        }

        [Fact]
        public async Task A_certificate_page_at_the_fallback_address_is_the_interception_it_always_was()
        {
            _handler.At(Device, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage));
            _handler.At(Legacy, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage));

            await Assert.ThrowsAsync<HttpRequestException>(() => RegisterAsync());
            _clock.Advance(Outage);
            var ex = await Assert.ThrowsAsync<BackendAuthException>(() => RegisterAsync());

            Assert.True(ex.IsForeignResponse);
            Assert.Equal(403, ex.StatusCode);
            Assert.Contains("legacy.example", ex.Message);
            Assert.Equal(Device, _endpoints.Current);
            Assert.Null(_endpoints.Fallback);
        }

        [Fact]
        public async Task A_stopped_app_at_the_fallback_address_is_the_unavailable_endpoint_it_always_was()
        {
            _handler.At(Device, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.StoppedAppPage));
            _handler.At(Legacy, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.StoppedAppPage));

            await Assert.ThrowsAsync<HttpRequestException>(() => RegisterAsync());
            _clock.Advance(Outage);
            var ex = await Assert.ThrowsAsync<BackendAuthException>(() => RegisterAsync());

            Assert.True(ex.EndpointUnavailable);
            Assert.Equal(Device, _endpoints.Current);
        }

        [Fact]
        public async Task After_a_failed_try_the_fallback_address_is_asked_again_twenty_seconds_later()
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, Fails(InterceptionFixtures.NameResolutionFailure()));

            await Assert.ThrowsAsync<HttpRequestException>(() => RegisterAsync());   // t = 0
            _clock.Advance(Outage);
            await Assert.ThrowsAsync<HttpRequestException>(() => RegisterAsync());   // t = 20 s: both addresses
            _clock.Advance(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<HttpRequestException>(() => RegisterAsync());   // t = 25 s: the preferred one only
            _clock.Advance(TimeSpan.FromSeconds(15));
            await Assert.ThrowsAsync<HttpRequestException>(() => RegisterAsync());   // t = 40 s: both again

            Assert.Equal(4, _handler.CallsTo(Device).Count);
            Assert.Equal(2, _handler.CallsTo(Legacy).Count);
            Assert.Equal(Device, _endpoints.Current);
        }

        // ------------------------------------------------------------ the backend answered

        [Theory]
        [InlineData(HttpStatusCode.Unauthorized)]
        [InlineData(HttpStatusCode.Forbidden)]
        public async Task A_verdict_of_the_backend_at_the_preferred_address_is_never_repeated_elsewhere(HttpStatusCode status)
        {
            _handler.At(Device,
                Fails(InterceptionFixtures.ConnectionRefused()),
                FromBackend(status, Rejected),
                Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, FromBackend(HttpStatusCode.OK, Registered));

            await Assert.ThrowsAsync<HttpRequestException>(() => RegisterAsync());
            _clock.Advance(Outage);
            var ex = await Assert.ThrowsAsync<BackendAuthException>(() => RegisterAsync());

            Assert.Equal(ResponseOrigin.Backend, ex.Origin);
            Assert.Equal((int)status, ex.StatusCode);
            Assert.Empty(_handler.CallsTo(Legacy));

            // The answer ended the outage: the next failed send is the first of a new one.
            _clock.Advance(Outage);
            await Assert.ThrowsAsync<HttpRequestException>(() => RegisterAsync());
            Assert.Empty(_handler.CallsTo(Legacy));
            Assert.Equal(Device, _endpoints.Current);
        }

        [Fact]
        public async Task An_error_of_the_backend_itself_is_an_answer()
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()), FromBackend(HttpStatusCode.InternalServerError, "{\"error\":\"boom\"}"));
            _handler.At(Legacy, FromBackend(HttpStatusCode.OK, Registered));

            await Assert.ThrowsAsync<HttpRequestException>(() => RegisterAsync());
            _clock.Advance(Outage);
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => RegisterAsync());

            Assert.Contains("500", ex.Message);
            Assert.Empty(_handler.CallsTo(Legacy));
            Assert.Equal(Device, _endpoints.Current);
        }

        [Fact]
        public async Task A_config_fetch_of_a_running_agent_does_not_wait_on_a_503_the_backend_did_not_write()
        {
            // Retry-After: 0 keeps a fetch that takes this for the backend's 503 from waiting 30 s.
            HostAnswer platformBusy = (_, __) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                response.Headers.TryAddWithoutValidation("Retry-After", "0");
                return Task.FromResult(response);
            };
            _handler.At(Device, platformBusy);

            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _client.GetAgentConfigAsync(TenantId));

            Assert.StartsWith("No answer of the backend at device.example: http 503", ex.Message);
            Assert.Single(_handler.CallsTo(Device));
            Assert.Empty(_handler.CallsTo(Legacy));
        }

        // ------------------------------------------------------------ an address the run cannot leave

        [Fact]
        public async Task A_run_that_fell_back_at_start_handles_a_page_as_before()
        {
            using var handler = new HostRoutingHandler();
            var endpoints = new BackendEndpointSelector(Device, Legacy, _clock);
            endpoints.SettleOnFallback("dns", null);
            using var client = NewClient(handler, endpoints);
            handler.At(Legacy, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage));

            var ex = await Assert.ThrowsAsync<BackendAuthException>(() => RegisterAsync(client));

            Assert.True(ex.IsForeignResponse);
            Assert.Empty(handler.CallsTo(Device));
        }

        [Fact]
        public async Task A_single_address_handles_a_page_as_before()
        {
            using var handler = new HostRoutingHandler();
            using var client = NewClient(handler, new BackendEndpointSelector(Device, null, _clock));
            handler.At(Device, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.StoppedAppPage));

            var ex = await Assert.ThrowsAsync<BackendAuthException>(() => RegisterAsync(client));

            Assert.True(ex.EndpointUnavailable);
        }

        // ------------------------------------------------------------ what a registration says about the address

        /// <summary>The backend registers the session; <paramref name="reasons"/> keeps the fallback reason each registration named.</summary>
        private static HostAnswer RegistersKeepingTheReason(List<string?> reasons) =>
            async (request, abort) =>
            {
                var body = JObject.Parse(await request.Content!.ReadAsStringAsync().ConfigureAwait(false));
                reasons.Add((string?)body["Registration"]!["EndpointFallbackReason"]);
                return await FromBackend(HttpStatusCode.OK, Registered)(request, abort).ConfigureAwait(false);
            };

        [Fact]
        public async Task A_registration_on_the_preferred_address_names_no_fallback_reason()
        {
            var reasons = new List<string?>();
            _handler.At(Device, RegistersKeepingTheReason(reasons));
            // The value is the client's to set: one left in the object is not sent.
            var registration = new SessionRegistration { SessionId = "session-1", TenantId = TenantId, EndpointFallbackReason = "dns" };

            await _client.RegisterSessionAsync(registration);

            Assert.Equal(new string?[] { null }, reasons);
        }

        [Fact]
        public async Task The_registration_that_moves_the_run_names_no_reason_and_the_next_one_names_it()
        {
            var reasons = new List<string?>();
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, RegistersKeepingTheReason(reasons));
            // One object for every attempt, as the registration retries send it.
            var registration = new SessionRegistration { SessionId = "session-1", TenantId = TenantId };

            await Assert.ThrowsAsync<HttpRequestException>(() => _client.RegisterSessionAsync(registration));
            _clock.Advance(Outage);
            await _client.RegisterSessionAsync(registration);   // repeated at the fallback address: moves the run
            await _client.RegisterSessionAsync(registration);   // a later one, e.g. after a session rotation

            Assert.Equal(new[] { null, "connect" }, reasons);
        }

        [Fact]
        public async Task A_registration_after_a_fallback_at_start_names_the_reason()
        {
            var reasons = new List<string?>();
            using var handler = new HostRoutingHandler();
            var endpoints = new BackendEndpointSelector(Device, Legacy, _clock);
            endpoints.SettleOnFallback(EndpointFallbackReason.ServerCertificate, null);
            using var client = NewClient(handler, endpoints);
            handler.At(Legacy, RegistersKeepingTheReason(reasons));

            await RegisterAsync(client);

            Assert.Equal(new string?[] { "server_certificate" }, reasons);
            Assert.Empty(handler.CallsTo(Device));
        }
    }
}
