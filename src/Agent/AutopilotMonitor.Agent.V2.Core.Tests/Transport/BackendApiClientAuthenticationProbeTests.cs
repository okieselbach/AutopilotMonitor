#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Transport;
using AutopilotMonitor.Agent.V2.Core.Tests.Harness;
using AutopilotMonitor.Agent.V2.Core.Transport;
using Xunit;
using static AutopilotMonitor.Agent.V2.Core.Tests.Harness.HostAnswers;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Transport
{
    /// <summary>
    /// <see cref="BackendApiClient.ProbeAuthenticationAsync"/>: one config fetch at an address,
    /// read as the backend's word on the way the client authenticates. Only a config with the
    /// backend's echo is an acceptance; the run's own address is never touched.
    /// </summary>
    public sealed class BackendApiClientAuthenticationProbeTests : IDisposable
    {
        private const string Device = "https://device.example";
        private const string Legacy = "https://legacy.example";
        private const string TenantId = "11111111-1111-1111-1111-111111111111";
        private const string ConfigJson = "{\"ConfigVersion\":7}";
        private const string Rejected = "{\"success\":false,\"message\":\"Device validation failed\"}";

        private readonly TempDirectory _tmp = new TempDirectory();
        private readonly HostRoutingHandler _handler = new HostRoutingHandler();
        private readonly BackendEndpointSelector _endpoints = new BackendEndpointSelector(Device, Legacy);
        private readonly List<HttpRequestMessage> _requests = new List<HttpRequestMessage>();
        private readonly BackendApiClient _client;

        public BackendApiClientAuthenticationProbeTests()
        {
            _client = new BackendApiClient(
                new HttpClient(_handler),
                _endpoints,
                manufacturer: "Contoso",
                model: "TestBox",
                serialNumber: "SN123",
                useBootstrapTokenAuth: false,
                bootstrapToken: null,
                agentVersion: "2.0.0",
                logger: new AgentLogger(_tmp.Path, AgentLogLevel.Debug));
        }

        public void Dispose()
        {
            _client.Dispose();   // disposes the handler, which ends every call still hanging
            _tmp.Dispose();
        }

        private HostAnswer Recording(HostAnswer answer) =>
            (request, abort) =>
            {
                lock (_requests) _requests.Add(request);
                return answer(request, abort);
            };

        private static string? Header(HttpRequestMessage request, string name) =>
            request.Headers.TryGetValues(name, out var values) ? values.Single() : null;

        /// <summary>The probe decided nothing about the address of the run.</summary>
        private void AssertRunAddressUntouched()
        {
            Assert.Equal(Device, _endpoints.Current);
            Assert.True(_endpoints.AwaitsStartDecision);
            Assert.Null(_endpoints.Fallback);
        }

        [Fact]
        public async Task A_config_of_the_backend_is_an_acceptance()
        {
            _handler.At(Legacy, FromBackend(HttpStatusCode.OK, ConfigJson));

            var probe = await _client.ProbeAuthenticationAsync(TenantId, Legacy);

            Assert.Equal(AuthenticationProbeOutcome.Accepted, probe.Outcome);
            Assert.Null(probe.Detail);
            AssertRunAddressUntouched();
        }

        [Fact]
        public async Task The_question_is_the_config_request_of_a_start()
        {
            _handler.At(Legacy, Recording(FromBackend(HttpStatusCode.OK, ConfigJson)));

            await _client.ProbeAuthenticationAsync(TenantId, Legacy);

            var request = Assert.Single(_requests);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://legacy.example/api/agent/config?tenantId=" + TenantId, request.RequestUri!.AbsoluteUri);
            Assert.Equal("Contoso", Header(request, "X-Device-Manufacturer"));
            Assert.Equal("TestBox", Header(request, "X-Device-Model"));
            Assert.Equal("SN123", Header(request, "X-Device-SerialNumber"));
            Assert.Equal("2.0.0", Header(request, "X-Agent-Version"));
            Assert.False(string.IsNullOrEmpty(Header(request, ResponseOriginClassifier.CorrelationIdHeader)));
            Assert.Null(Header(request, "X-Bootstrap-Token"));
        }

        [Theory]
        [InlineData(HttpStatusCode.Unauthorized)]
        [InlineData(HttpStatusCode.Forbidden)]
        public async Task A_refusal_of_the_backend_is_a_refusal(HttpStatusCode status)
        {
            _handler.At(Legacy, FromBackend(status, Rejected));

            var probe = await _client.ProbeAuthenticationAsync(TenantId, Legacy);

            Assert.Equal(AuthenticationProbeOutcome.Refused, probe.Outcome);
            Assert.Equal($"http {(int)status} from the backend", probe.Detail);
            AssertRunAddressUntouched();
        }

        [Theory]
        [InlineData((HttpStatusCode)429)]
        [InlineData(HttpStatusCode.ServiceUnavailable)]
        public async Task A_backend_that_says_come_back_later_gives_no_verdict(HttpStatusCode status)
        {
            _handler.At(Legacy, FromBackend(status, "{\"success\":false}"));

            var probe = await _client.ProbeAuthenticationAsync(TenantId, Legacy);

            Assert.Equal(AuthenticationProbeOutcome.Busy, probe.Outcome);
            Assert.Equal($"http {(int)status} from the backend", probe.Detail);
            AssertRunAddressUntouched();
        }

        /// <summary>What an address can give that settles nothing.</summary>
        private static HostAnswer NoAnswer(string kind)
        {
            switch (kind)
            {
                case "connection_refused": return Fails(InterceptionFixtures.ConnectionRefused());
                case "name_not_resolved": return Fails(InterceptionFixtures.NameResolutionFailure());
                case "certificate_required": return NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage);
                case "stopped_app": return NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.StoppedAppPage);
                case "refusal_without_echo": return NotFromBackend(HttpStatusCode.Forbidden, Rejected, "application/json");
                case "busy_without_echo": return NotFromBackend(HttpStatusCode.ServiceUnavailable, "{\"success\":false}", "application/json");
                case "page_with_200": return NotFromBackend(HttpStatusCode.OK, InterceptionFixtures.ProxyPage);
                case "config_without_echo": return NotFromBackend(HttpStatusCode.OK, ConfigJson, "application/json");
                case "server_error": return FromBackend(HttpStatusCode.InternalServerError, "{\"success\":false}");
                case "route_not_served": return FromBackend((HttpStatusCode)421, "{\"success\":false}");
                case "bad_request": return FromBackend(HttpStatusCode.BadRequest, "{\"success\":false}");
                default: throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
            }
        }

        [Theory]
        [InlineData("connection_refused")]
        [InlineData("name_not_resolved")]
        [InlineData("certificate_required")]
        [InlineData("stopped_app")]
        [InlineData("refusal_without_echo")]
        [InlineData("busy_without_echo")]
        [InlineData("page_with_200")]
        [InlineData("config_without_echo")]
        [InlineData("server_error")]
        [InlineData("route_not_served")]
        [InlineData("bad_request")]
        public async Task Anything_else_is_no_answer(string kind)
        {
            _handler.At(Legacy, NoAnswer(kind));

            var probe = await _client.ProbeAuthenticationAsync(TenantId, Legacy);

            Assert.Equal(AuthenticationProbeOutcome.NoAnswer, probe.Outcome);
            Assert.False(string.IsNullOrEmpty(probe.Detail));
            Assert.Single(_handler.Calls);
            AssertRunAddressUntouched();
        }

        [Fact]
        public async Task A_call_still_open_at_the_time_limit_is_ended_and_is_no_answer()
        {
            _client.EndpointProbeTimeout = TimeSpan.FromMilliseconds(150);
            var aborted = false;
            _handler.At(Legacy, HangsUntilAborted(() => aborted = true));

            var probe = await _client.ProbeAuthenticationAsync(TenantId, Legacy);

            Assert.Equal(AuthenticationProbeOutcome.NoAnswer, probe.Outcome);
            Assert.StartsWith("timeout:", probe.Detail);
            Assert.True(aborted);
        }

        [Fact]
        public async Task A_question_that_cannot_be_built_is_no_answer_and_does_not_throw()
        {
            var probe = await _client.ProbeAuthenticationAsync(tenantId: null!, address: Legacy);

            Assert.Equal(AuthenticationProbeOutcome.NoAnswer, probe.Outcome);
            Assert.Empty(_handler.Calls);
        }
    }
}
