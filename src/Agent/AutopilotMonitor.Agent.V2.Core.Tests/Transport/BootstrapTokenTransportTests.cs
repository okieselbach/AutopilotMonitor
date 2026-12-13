#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Transport;
using AutopilotMonitor.Agent.V2.Core.Tests.Harness;
using AutopilotMonitor.Agent.V2.Core.Transport;
using AutopilotMonitor.Agent.V2.Core.Transport.Telemetry;
using AutopilotMonitor.Shared.Models;
using Xunit;
using static AutopilotMonitor.Agent.V2.Core.Tests.Harness.HostAnswers;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Transport
{
    /// <summary>
    /// A run that authenticates with the bootstrap token: every authenticated call goes to its
    /// <c>/api/bootstrap</c> route with the token, at the address for requests without a
    /// certificate first and at the previous address by the same fallback rules. A run with a
    /// certificate sends no token and uses the certificate routes.
    /// </summary>
    public sealed class BootstrapTokenTransportTests : IDisposable
    {
        private const string Reports = "https://reports.example";
        private const string Legacy = "https://legacy.example";
        private const string TenantId = "11111111-1111-1111-1111-111111111111";
        private const string Token = "token-1";
        private const string ConfigJson = "{\"ConfigVersion\":7}";

        private static readonly DateTime Start = new DateTime(2026, 12, 13, 8, 0, 0, DateTimeKind.Utc);

        private readonly TempDirectory _tmp = new TempDirectory();
        private readonly AgentLogger _logger;
        private readonly HostRoutingHandler _handler = new HostRoutingHandler();
        private readonly List<Sent> _sent = new List<Sent>();

        public BootstrapTokenTransportTests()
        {
            _logger = new AgentLogger(_tmp.Path, AgentLogLevel.Debug);
        }

        public void Dispose()
        {
            _handler.Dispose();
            _tmp.Dispose();
        }

        private sealed class Sent
        {
            public string Host = default!;
            public string Path = default!;
            public string? Token;
        }

        /// <summary>The answer, and a record of where the call went and which token it carried.</summary>
        private HostAnswer Recording(HostAnswer answer) =>
            (request, abort) =>
            {
                request.Headers.TryGetValues("X-Bootstrap-Token", out var tokens);
                lock (_sent)
                {
                    _sent.Add(new Sent
                    {
                        Host = request.RequestUri!.Host,
                        Path = request.RequestUri.AbsolutePath,
                        Token = tokens?.FirstOrDefault(),
                    });
                }
                return answer(request, abort);
            };

        private string[] PathsAt(string baseUrl)
        {
            var host = new Uri(baseUrl).Host;
            lock (_sent) return _sent.Where(call => call.Host == host).Select(call => call.Path).ToArray();
        }

        private string?[] Tokens()
        {
            lock (_sent) return _sent.Select(call => call.Token).ToArray();
        }

        private BackendApiClient NewClient(BackendEndpointSelector endpoints, string? token) =>
            new BackendApiClient(
                new HttpClient(_handler, disposeHandler: false),
                endpoints,
                manufacturer: "Contoso",
                model: "TestBox",
                serialNumber: "SN123",
                useBootstrapTokenAuth: token != null,
                bootstrapToken: token,
                agentVersion: "2.0.0",
                logger: _logger);

        private static AgentErrorReport ErrorReport() =>
            new AgentErrorReport
            {
                SessionId = "22222222-2222-2222-2222-222222222222",
                TenantId = TenantId,
                ErrorType = AgentErrorType.ConfigFetchFailed,
                Message = "config fetch failed",
                AgentVersion = "2.0.0",
            };

        private static TelemetryItem[] Batch() => new[]
        {
            new TelemetryItem(
                kind: TelemetryItemKind.Event,
                partitionKey: "T1_S1",
                rowKey: "20261213080000000_0000000001",
                telemetryItemId: 1,
                sessionTraceOrdinal: 1,
                payloadJson: "{\"EventType\":\"test\",\"Sequence\":1}",
                requiresImmediateFlush: false,
                enqueuedAtUtc: Start),
        };

        private async Task CallEveryRouteAsync(BackendApiClient client)
        {
            await client.GetAgentConfigAsync(TenantId);
            await client.RegisterSessionAsync(new SessionRegistration());
            await client.GetDiagnosticsUploadUrlAsync(TenantId, "session-1", "diag.zip");
            Assert.True(await client.ReportAgentErrorAsync(ErrorReport()));
        }

        // ------------------------------------------------------------ the routes

        [Fact]
        public async Task With_the_token_every_call_goes_to_its_token_route_and_carries_the_token()
        {
            _handler.At(Reports, Recording(FromBackend(HttpStatusCode.OK, ConfigJson)), Recording(FromBackend(HttpStatusCode.OK, "{}")));
            using var client = NewClient(new BackendEndpointSelector(Reports), Token);

            await CallEveryRouteAsync(client);

            Assert.Equal(
                new[] { "/api/bootstrap/config", "/api/bootstrap/register-session", "/api/bootstrap/upload-url", "/api/bootstrap/error" },
                PathsAt(Reports));
            Assert.Equal(new string?[] { Token, Token, Token, Token }, Tokens());
        }

        [Fact]
        public async Task Without_the_token_every_call_goes_to_its_certificate_route_and_carries_no_token()
        {
            _handler.At(Reports, Recording(FromBackend(HttpStatusCode.OK, ConfigJson)), Recording(FromBackend(HttpStatusCode.OK, "{}")));
            using var client = NewClient(new BackendEndpointSelector(Reports), token: null);

            await CallEveryRouteAsync(client);

            Assert.Equal(
                new[] { "/api/agent/config", "/api/agent/register-session", "/api/agent/upload-url", "/api/agent/error" },
                PathsAt(Reports));
            Assert.Equal(new string?[] { null, null, null, null }, Tokens());
        }

        // ------------------------------------------------------------ the two addresses

        [Fact]
        public async Task With_the_token_the_first_config_fetch_falls_back_to_the_previous_address()
        {
            var endpoints = new BackendEndpointSelector(Reports, Legacy);
            _handler.At(Reports, Recording(Fails(InterceptionFixtures.ConnectionRefused())));
            _handler.At(Legacy, Recording(FromBackend(HttpStatusCode.OK, ConfigJson)), Recording(FromBackend(HttpStatusCode.OK, "{}")));
            using var client = NewClient(endpoints, Token);

            await CallEveryRouteAsync(client);

            Assert.Equal(new[] { "/api/bootstrap/config" }, PathsAt(Reports));
            Assert.Equal(
                new[] { "/api/bootstrap/config", "/api/bootstrap/register-session", "/api/bootstrap/upload-url", "/api/bootstrap/error" },
                PathsAt(Legacy));
            Assert.Equal(Legacy, endpoints.Current);
            Assert.Equal(EndpointFallbackReason.Connect, endpoints.Fallback!.Reason);
            Assert.All(Tokens(), token => Assert.Equal(Token, token));
        }

        [Theory]
        [InlineData(HttpStatusCode.Unauthorized)]
        [InlineData(HttpStatusCode.Forbidden)]
        public async Task A_refusal_of_the_token_at_the_first_address_is_not_repeated_at_the_previous_one(HttpStatusCode status)
        {
            var endpoints = new BackendEndpointSelector(Reports, Legacy);
            _handler.At(Reports, Recording(FromBackend(status, "{\"success\":false,\"message\":\"Invalid or expired bootstrap token\"}")));
            using var client = NewClient(endpoints, Token);

            var ex = await Assert.ThrowsAsync<BackendAuthException>(() => client.GetAgentConfigAsync(TenantId));

            Assert.Equal((int)status, ex.StatusCode);
            Assert.Equal(ResponseOrigin.Backend, ex.Origin);
            Assert.Equal(new[] { "/api/bootstrap/config" }, PathsAt(Reports));
            Assert.Empty(PathsAt(Legacy));
            Assert.Equal(Reports, endpoints.Current);
        }

        // ------------------------------------------------------------ telemetry

        [Fact]
        public async Task With_the_token_a_batch_the_backend_did_not_answer_goes_to_the_token_route_of_the_previous_address()
        {
            var clock = new VirtualClock(Start);
            var endpoints = new BackendEndpointSelector(Reports, Legacy, clock);
            endpoints.SettleOnPreferred();
            _handler.At(Reports, Recording(Fails(InterceptionFixtures.ConnectionRefused())));
            _handler.At(Legacy, Recording(FromBackend(HttpStatusCode.OK, "{}")));
            using var http = new HttpClient(_handler, disposeHandler: false);
            var uploader = new BackendTelemetryUploader(http, endpoints, "T1", bootstrapToken: Token, logger: _logger);

            var first = await uploader.UploadBatchAsync(Batch(), CancellationToken.None);
            clock.Advance(BackendEndpointSelector.MidRunMinOutage);
            var second = await uploader.UploadBatchAsync(Batch(), CancellationToken.None);

            Assert.False(first.Success);
            Assert.True(second.Success);
            Assert.Equal(new[] { "/api/bootstrap/telemetry", "/api/bootstrap/telemetry" }, PathsAt(Reports));
            Assert.Equal(new[] { "/api/bootstrap/telemetry" }, PathsAt(Legacy));
            Assert.Equal(Legacy, endpoints.Current);
            Assert.All(Tokens(), token => Assert.Equal(Token, token));
        }

        [Fact]
        public async Task Without_the_token_a_batch_goes_to_the_certificate_route_and_carries_no_token()
        {
            _handler.At(Reports, Recording(FromBackend(HttpStatusCode.OK, "{}")));
            using var http = new HttpClient(_handler, disposeHandler: false);
            var uploader = new BackendTelemetryUploader(http, new BackendEndpointSelector(Reports), "T1", logger: _logger);

            var result = await uploader.UploadBatchAsync(Batch(), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Equal(new[] { "/api/agent/telemetry" }, PathsAt(Reports));
            Assert.Equal(new string?[] { null }, Tokens());
        }
    }
}
