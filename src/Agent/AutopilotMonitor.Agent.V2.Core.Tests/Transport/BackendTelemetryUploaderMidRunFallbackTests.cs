#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Security;
using AutopilotMonitor.Agent.V2.Core.Tests.Harness;
using AutopilotMonitor.Agent.V2.Core.Transport;
using AutopilotMonitor.Agent.V2.Core.Transport.Telemetry;
using AutopilotMonitor.DecisionCore.Engine;
using AutopilotMonitor.Shared.Models;
using Xunit;
using static AutopilotMonitor.Agent.V2.Core.Tests.Harness.HostAnswers;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Transport
{
    /// <summary>
    /// <see cref="BackendTelemetryUploader"/> in a running agent that stands on the preferred
    /// address: a batch the backend did not answer there stays transient and is held against
    /// nobody; once such sends span the outage time the same batch goes to the fallback address.
    /// What answers at the fallback address is handled as it was before there were two addresses.
    /// </summary>
    public sealed class BackendTelemetryUploaderMidRunFallbackTests : IDisposable
    {
        private const string Device = "https://device.example";
        private const string Legacy = "https://legacy.example";
        private const string IngestPath = "/api/agent/telemetry";

        private static readonly DateTime Start = new DateTime(2026, 12, 13, 8, 0, 0, DateTimeKind.Utc);
        private static readonly TimeSpan Outage = TimeSpan.FromSeconds(20);

        private readonly TempDirectory _tmp = new TempDirectory();
        private readonly VirtualClock _clock = new VirtualClock(Start);
        private readonly HostRoutingHandler _handler = new HostRoutingHandler();
        private readonly FakeDistressReporter _distress = new FakeDistressReporter();
        private readonly AgentLogger _logger;
        private readonly AuthFailureTracker _tracker;
        private readonly BackendEndpointSelector _endpoints;
        private readonly HttpClient _http;
        private readonly BackendTelemetryUploader _sut;

        public BackendTelemetryUploaderMidRunFallbackTests()
        {
            _logger = new AgentLogger(_tmp.Path, AgentLogLevel.Debug);
            _tracker = new AuthFailureTracker(maxFailures: 5, timeoutMinutes: 0, SystemClock.Instance, _logger, _distress);
            _endpoints = new BackendEndpointSelector(Device, Legacy, _clock);
            _endpoints.SettleOnPreferred();   // the first config fetch chose the preferred address
            _http = new HttpClient(_handler);
            _sut = NewUploader(_http, _endpoints);
        }

        public void Dispose()
        {
            _http.Dispose();
            _tmp.Dispose();
        }

        private BackendTelemetryUploader NewUploader(
            HttpClient http,
            BackendEndpointSelector endpoints,
            ServerCertificateObserver? serverCertificates = null,
            ProxyObserver? proxy = null) =>
            new BackendTelemetryUploader(
                http, endpoints, "T1", authFailureTracker: _tracker, logger: _logger,
                serverCertificates: serverCertificates, proxy: proxy);

        private static TelemetryItem[] Batch(long id = 1) => new[]
        {
            new TelemetryItem(
                kind: TelemetryItemKind.Event,
                partitionKey: "T1_S1",
                rowKey: $"20261213080000000_{id:D10}",
                telemetryItemId: id,
                sessionTraceOrdinal: id,
                payloadJson: $"{{\"EventType\":\"test\",\"Sequence\":{id}}}",
                requiresImmediateFlush: false,
                enqueuedAtUtc: Start),
        };

        private Task<UploadResult> UploadAsync() => _sut.UploadBatchAsync(Batch(), CancellationToken.None);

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
                case "timeout": return Fails(new TaskCanceledException("The operation was canceled."));
                default: throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
            }
        }

        private sealed class Sent
        {
            public string Host = default!;
            public string? CorrelationId;
            public byte[] Body = default!;
        }

        private static HostAnswer Recording(List<Sent> sent, HostAnswer answer) =>
            async (request, abort) =>
            {
                request.Headers.TryGetValues(ResponseOriginClassifier.CorrelationIdHeader, out var ids);
                sent.Add(new Sent
                {
                    Host = request.RequestUri!.Host,
                    CorrelationId = ids?.FirstOrDefault(),
                    Body = await request.Content!.ReadAsByteArrayAsync().ConfigureAwait(false),
                });
                return await answer(request, abort).ConfigureAwait(false);
            };

        // ------------------------------------------------------------ no verdict at the preferred address

        [Theory]
        [InlineData("certificate_required", "client_certificate_not_received")]
        [InlineData("stopped_app", "endpoint_stopped")]
        [InlineData("proxy_page", "foreign_response")]
        [InlineData("bad_gateway", "server_error")]
        public async Task A_page_at_the_preferred_address_is_transient_and_held_against_nobody(string kind, string reason)
        {
            _handler.At(Device, NoBackendAnswer(kind));

            var result = await UploadAsync();

            Assert.False(result.Success);
            Assert.True(result.IsTransient);
            Assert.False(result.IsIntercepted);
            Assert.False(result.IsAuthFailure);
            Assert.StartsWith("no answer of the backend: http ", result.ErrorReason);
            Assert.EndsWith($"({reason})", result.ErrorReason);
            Assert.Equal(0, _tracker.ConsecutiveFailures);
            Assert.Empty(_distress.Calls);
            Assert.Empty(_handler.CallsTo(Legacy));
            Assert.Equal(Device, _endpoints.Current);
        }

        [Fact]
        public async Task A_page_at_the_preferred_address_is_logged_as_a_warning_that_names_what_answered()
        {
            using var certificate = ServerCertificateObserverTests.SelfSigned("CN=Example Inspection CA");
            var observer = new ServerCertificateObserver();
            observer.Validate("device.example", certificate, null, SslPolicyErrors.None);
            // What the fallback address presented is no evidence about the preferred one.
            using var other = ServerCertificateObserverTests.SelfSigned("CN=Example Other CA");
            observer.Validate("legacy.example", other, null, SslPolicyErrors.None);
            var sut = NewUploader(_http, _endpoints, observer);
            _handler.At(Device, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage));

            await sut.UploadBatchAsync(Batch(), CancellationToken.None);

            var log = _tmp.ReadLogs();
            Assert.Contains("[WARN] BackendTelemetryUploader: ingest UNANSWERED by the backend after ", log);
            Assert.Contains(
                "items=1, host=device.example, serverCertIssuer=\"CN=Example Inspection CA\"): " +
                "client_certificate_not_received: http 403 without the backend's echo, page \"Web App - Unavailable\"",
                log);
            Assert.DoesNotContain("ingest INTERCEPTED", log);
            Assert.DoesNotContain("ingest PERMANENT", log);
        }

        [Fact]
        public async Task An_unanswered_send_names_the_route_and_opens_a_series_of_failed_uploads()
        {
            var proxy = new ProxyObserver(
                () => new ProxySettings(false, null, null, null, null),
                () => "direct",
                _logger,
                _clock,
                TimeSpan.FromSeconds(30));
            var sut = NewUploader(_http, _endpoints, proxy: proxy);
            _handler.At(Device, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.ProxyPage));

            await sut.UploadBatchAsync(Batch(), CancellationToken.None);

            var log = _tmp.ReadLogs();
            Assert.Contains(
                "serverCertIssuer=\"(unknown)\", route=direct): " +
                "foreign_response: http 403 without the backend's echo, page \"Example Gateway - Notification\"",
                log);
            Assert.Contains("ProxyObserver: uploads are failing since", log);
        }

        [Fact]
        public async Task While_the_outage_is_younger_than_twenty_seconds_nothing_goes_to_the_fallback_address()
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, FromBackend(HttpStatusCode.OK));

            for (var i = 0; i < 5; i++)   // t = 0, 4, 8, 12, 16 s
            {
                Assert.True((await UploadAsync()).IsTransient);
                _clock.Advance(TimeSpan.FromSeconds(4));
            }

            Assert.Equal(5, _handler.CallsTo(Device).Count);
            Assert.Empty(_handler.CallsTo(Legacy));
            Assert.Equal(Device, _endpoints.Current);
        }

        // ------------------------------------------------------------ the host a batch was sent to
        //
        // .NET Framework has rewritten the request's URI to the target of a redirect by the time
        // the response is there, and the observer keeps a certificate under the host the request
        // was made for. So the uploader reads the host before it sends.

        private const string Elsewhere = "https://elsewhere.example/blocked";

        [Fact]
        public async Task A_page_behind_a_redirect_is_logged_under_the_host_the_batch_was_sent_to()
        {
            using var certificate = ServerCertificateObserverTests.SelfSigned("CN=Example Inspection CA");
            var observer = new ServerCertificateObserver();
            observer.Validate("device.example", certificate, null, SslPolicyErrors.None);
            var sut = NewUploader(_http, _endpoints, observer);
            _handler.At(Device, RedirectedTo(Elsewhere, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage)));

            await sut.UploadBatchAsync(Batch(), CancellationToken.None);

            Assert.Contains("items=1, host=device.example, serverCertIssuer=\"CN=Example Inspection CA\"): ", _tmp.ReadLogs());
        }

        [Fact]
        public async Task A_rejected_certificate_behind_a_redirect_is_looked_up_under_the_host_the_batch_was_sent_to()
        {
            using var certificate = ServerCertificateObserverTests.SelfSigned("CN=Example Inspection CA");
            var observer = new ServerCertificateObserver();
            observer.Validate("device.example", certificate, null, SslPolicyErrors.RemoteCertificateChainErrors);
            var sut = NewUploader(_http, _endpoints, observer);
            _handler.At(Device, RedirectedTo(Elsewhere, Fails(InterceptionFixtures.TrustFailure())));

            await sut.UploadBatchAsync(Batch(), CancellationToken.None);

            Assert.Contains(
                "): TLS trust failure: device.example presented a server certificate issued by \"CN=Example Inspection CA\"",
                _tmp.ReadLogs());
        }

        [Fact]
        public async Task An_interception_behind_a_redirect_names_the_host_the_batch_was_sent_to()
        {
            using var certificate = ServerCertificateObserverTests.SelfSigned("CN=Example Inspection CA");
            var observer = new ServerCertificateObserver();
            observer.Validate("legacy.example", certificate, null, SslPolicyErrors.None);
            // One address: what answers there is a verdict, as before there were two.
            var sut = NewUploader(_http, new BackendEndpointSelector(Legacy), observer);
            _handler.At(Legacy, RedirectedTo(Elsewhere, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage)));

            var result = await sut.UploadBatchAsync(Batch(), CancellationToken.None);

            Assert.Equal("legacy.example", result.Interception!.ServerHost);
            Assert.Equal("CN=Example Inspection CA", result.Interception.ServerCertIssuer);
        }

        // ------------------------------------------------------------ the move

        [Theory]
        [InlineData("connection_refused", "connect")]
        [InlineData("name_not_resolved", "dns")]
        [InlineData("timeout", "timeout")]
        [InlineData("certificate_required", "client_certificate_not_received")]
        [InlineData("stopped_app", "endpoint_stopped")]
        [InlineData("proxy_page", "foreign_response")]
        [InlineData("bad_gateway", "server_error")]
        public async Task The_second_send_of_an_outage_is_repeated_at_the_fallback_address_and_moves_the_run(string kind, string reason)
        {
            _handler.At(Device, NoBackendAnswer(kind));
            _handler.At(Legacy, FromBackend(HttpStatusCode.OK));

            Assert.True((await UploadAsync()).IsTransient);
            _clock.Advance(Outage);
            var result = await UploadAsync();

            Assert.True(result.Success);
            Assert.Equal(2, _handler.CallsTo(Device).Count);
            Assert.Equal(IngestPath, Assert.Single(_handler.CallsTo(Legacy)).AbsolutePath);

            Assert.Equal(Legacy, _endpoints.Current);
            var fallback = _endpoints.Fallback!;
            Assert.Equal(reason, fallback.Reason);
            Assert.Equal("mid_run", fallback.Phase);
            Assert.Equal(Start + Outage, fallback.AtUtc);
            Assert.False(string.IsNullOrEmpty(fallback.Detail));
            Assert.Equal(0, _tracker.ConsecutiveFailures);
            Assert.Empty(_distress.Calls);
        }

        [Fact]
        public async Task The_repeated_send_carries_the_same_batch_under_a_new_correlation_id()
        {
            var sent = new List<Sent>();
            _handler.At(Device, Recording(sent, Fails(InterceptionFixtures.ConnectionRefused())));
            _handler.At(Legacy, Recording(sent, FromBackend(HttpStatusCode.OK)));

            await UploadAsync();
            _clock.Advance(Outage);
            await UploadAsync();

            Assert.Equal(new[] { "device.example", "device.example", "legacy.example" }, sent.Select(s => s.Host).ToArray());
            Assert.Equal(sent[1].Body, sent[2].Body);
            Assert.NotEmpty(sent[2].Body);
            Assert.False(string.IsNullOrEmpty(sent[2].CorrelationId));
            Assert.NotEqual(sent[1].CorrelationId, sent[2].CorrelationId);
        }

        [Fact]
        public async Task The_move_names_the_issuer_of_a_server_certificate_this_device_rejected()
        {
            using var certificate = ServerCertificateObserverTests.SelfSigned("CN=Example Inspection CA");
            var observer = new ServerCertificateObserver();
            observer.Validate("device.example", certificate, null, SslPolicyErrors.RemoteCertificateChainErrors);
            var sut = NewUploader(_http, _endpoints, observer);
            _handler.At(Device, Fails(InterceptionFixtures.TrustFailure()));
            _handler.At(Legacy, FromBackend(HttpStatusCode.OK));

            await sut.UploadBatchAsync(Batch(), CancellationToken.None);
            _clock.Advance(Outage);
            await sut.UploadBatchAsync(Batch(), CancellationToken.None);

            var fallback = _endpoints.Fallback!;
            Assert.Equal("server_certificate", fallback.Reason);
            Assert.StartsWith(
                "TLS trust failure: device.example presented a server certificate issued by \"CN=Example Inspection CA\"",
                fallback.Detail);
        }

        [Fact]
        public async Task After_the_move_every_batch_goes_to_the_fallback_address_and_is_handled_as_before()
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy,
                FromBackend(HttpStatusCode.OK),
                NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage));
            await UploadAsync();
            _clock.Advance(Outage);
            await UploadAsync();

            _clock.Advance(TimeSpan.FromMinutes(5));
            var result = await UploadAsync();

            Assert.True(result.IsIntercepted);
            Assert.Equal(ResponseClassification.ClientCertificateRequired, result.Interception!.ForeignReason);
            Assert.Equal(DistressErrorType.ClientCertificateNotReceived, Assert.Single(_distress.Calls).ErrorType);
            Assert.Equal(2, _handler.CallsTo(Device).Count);
            Assert.Equal(2, _handler.CallsTo(Legacy).Count);
            Assert.Equal(Legacy, _endpoints.Current);
        }

        // ------------------------------------------------------------ the fallback address does not answer either

        [Fact]
        public async Task A_certificate_page_at_the_fallback_address_is_the_interception_it_always_was()
        {
            _handler.At(Device, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage));
            _handler.At(Legacy, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage));

            Assert.True((await UploadAsync()).IsTransient);
            _clock.Advance(Outage);
            var result = await UploadAsync();

            Assert.True(result.IsIntercepted);
            Assert.False(result.IsTransient);
            Assert.Equal(403, result.Interception!.StatusCode);
            Assert.Equal(ResponseClassification.ClientCertificateRequired, result.Interception.ForeignReason);
            Assert.Equal(0, _tracker.ConsecutiveFailures);
            Assert.Equal(DistressErrorType.ClientCertificateNotReceived, Assert.Single(_distress.Calls).ErrorType);
            Assert.Equal(Device, _endpoints.Current);
            Assert.Null(_endpoints.Fallback);
        }

        [Fact]
        public async Task A_stopped_app_at_the_fallback_address_counts_as_it_always_did()
        {
            _handler.At(Device, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.StoppedAppPage));
            _handler.At(Legacy, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.StoppedAppPage));

            Assert.True((await UploadAsync()).IsTransient);
            _clock.Advance(Outage);
            var result = await UploadAsync();

            Assert.True(result.IsAuthFailure);
            Assert.False(result.IsIntercepted);
            Assert.Equal(1, _tracker.ConsecutiveFailures);
            Assert.Empty(_distress.Calls);
            Assert.Equal(Device, _endpoints.Current);
        }

        [Fact]
        public async Task A_failed_send_at_the_fallback_address_too_stays_transient_and_the_run_stays()
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, Fails(InterceptionFixtures.NameResolutionFailure()));

            await UploadAsync();
            _clock.Advance(Outage);
            var result = await UploadAsync();

            Assert.True(result.IsTransient);
            Assert.StartsWith("network: status=NameResolutionFailure", result.ErrorReason);
            Assert.Single(_handler.CallsTo(Legacy));
            Assert.Equal(Device, _endpoints.Current);
            Assert.Null(_endpoints.Fallback);
        }

        [Fact]
        public async Task After_a_failed_try_the_fallback_address_is_asked_again_twenty_seconds_later()
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, Fails(InterceptionFixtures.NameResolutionFailure()));

            await UploadAsync();                          // t = 0
            _clock.Advance(Outage);
            await UploadAsync();                          // t = 20 s: both addresses
            _clock.Advance(TimeSpan.FromSeconds(5));
            await UploadAsync();                          // t = 25 s: the preferred one only
            _clock.Advance(TimeSpan.FromSeconds(15));
            await UploadAsync();                          // t = 40 s: both again

            Assert.Equal(4, _handler.CallsTo(Device).Count);
            Assert.Equal(2, _handler.CallsTo(Legacy).Count);
            Assert.Equal(Device, _endpoints.Current);
        }

        [Fact]
        public async Task A_verdict_of_the_backend_at_the_fallback_address_moves_the_run_and_counts()
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, FromBackend(HttpStatusCode.Forbidden, "{\"error\":\"Device validation failed\"}"));

            await UploadAsync();
            _clock.Advance(Outage);
            var result = await UploadAsync();

            Assert.True(result.IsAuthFailure);
            Assert.Equal(1, _tracker.ConsecutiveFailures);
            Assert.Equal(DistressErrorType.DeviceNotRegistered, Assert.Single(_distress.Calls).ErrorType);
            Assert.Equal(Legacy, _endpoints.Current);
            Assert.Equal("connect", _endpoints.Fallback!.Reason);
        }

        [Fact]
        public async Task A_caller_that_cancels_during_the_repeated_send_gets_the_cancellation()
        {
            using var cts = new CancellationTokenSource();
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, async (_, abort) =>
            {
                cts.Cancel();
                await Task.Delay(SafetyNet, abort).ConfigureAwait(false);
                throw new InvalidOperationException("The call was never aborted.");
            });

            await UploadAsync();
            _clock.Advance(Outage);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sut.UploadBatchAsync(Batch(), cts.Token));
            Assert.Equal(Device, _endpoints.Current);
        }

        // ------------------------------------------------------------ the backend answered

        [Theory]
        [InlineData(HttpStatusCode.Unauthorized)]
        [InlineData(HttpStatusCode.Forbidden)]
        public async Task A_verdict_of_the_backend_at_the_preferred_address_counts_and_is_never_repeated_elsewhere(HttpStatusCode status)
        {
            _handler.At(Device,
                Fails(InterceptionFixtures.ConnectionRefused()),
                FromBackend(status, "{\"error\":\"Device validation failed\"}"),
                Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, FromBackend(HttpStatusCode.OK));

            await UploadAsync();
            _clock.Advance(Outage);
            var result = await UploadAsync();

            Assert.True(result.IsAuthFailure);
            Assert.Equal(1, _tracker.ConsecutiveFailures);
            Assert.Empty(_handler.CallsTo(Legacy));

            // The answer ended the outage: the next failed send is the first of a new one.
            _clock.Advance(Outage);
            Assert.True((await UploadAsync()).IsTransient);
            Assert.Empty(_handler.CallsTo(Legacy));
            Assert.Equal(Device, _endpoints.Current);
        }

        [Fact]
        public async Task An_error_of_the_backend_itself_is_an_answer()
        {
            _handler.At(Device, Fails(InterceptionFixtures.ConnectionRefused()), FromBackend(HttpStatusCode.InternalServerError, "{\"error\":\"boom\"}"));
            _handler.At(Legacy, FromBackend(HttpStatusCode.OK));

            await UploadAsync();
            _clock.Advance(Outage);
            var result = await UploadAsync();

            Assert.True(result.IsTransient);
            Assert.DoesNotContain("no answer of the backend", result.ErrorReason);
            Assert.Empty(_handler.CallsTo(Legacy));
            Assert.Equal(Device, _endpoints.Current);
        }

        [Fact]
        public async Task An_accepted_batch_ends_the_outage()
        {
            _handler.At(Device,
                Fails(InterceptionFixtures.ConnectionRefused()),
                FromBackend(HttpStatusCode.OK),
                Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Legacy, FromBackend(HttpStatusCode.OK));

            await UploadAsync();                          // t = 0: the outage begins
            _clock.Advance(TimeSpan.FromSeconds(10));
            Assert.True((await UploadAsync()).Success);   // t = 10 s: and ends
            _clock.Advance(TimeSpan.FromSeconds(15));
            Assert.True((await UploadAsync()).IsTransient);   // t = 25 s: the first of a new one

            Assert.Empty(_handler.CallsTo(Legacy));
            Assert.Equal(Device, _endpoints.Current);
        }

        // ------------------------------------------------------------ an address the run cannot leave

        [Fact]
        public async Task A_run_that_fell_back_at_start_handles_a_page_as_before()
        {
            var endpoints = new BackendEndpointSelector(Device, Legacy, _clock);
            endpoints.SettleOnFallback("dns", null);
            var sut = NewUploader(_http, endpoints);
            _handler.At(Legacy, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage));

            var result = await sut.UploadBatchAsync(Batch(), CancellationToken.None);

            Assert.True(result.IsIntercepted);
            Assert.Equal(DistressErrorType.ClientCertificateNotReceived, Assert.Single(_distress.Calls).ErrorType);
            Assert.Empty(_handler.CallsTo(Device));
        }

        [Fact]
        public async Task A_single_address_handles_a_page_as_before()
        {
            var sut = NewUploader(_http, new BackendEndpointSelector(Device, null, _clock));
            _handler.At(Device, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.StoppedAppPage));

            var result = await sut.UploadBatchAsync(Batch(), CancellationToken.None);

            Assert.True(result.IsAuthFailure);
            Assert.Equal(1, _tracker.ConsecutiveFailures);
        }
    }
}
