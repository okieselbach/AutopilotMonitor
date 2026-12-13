#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Transport;
using AutopilotMonitor.Agent.V2.Core.Tests.Harness;
using AutopilotMonitor.Agent.V2.Core.Transport;
using AutopilotMonitor.Shared.Models;
using Newtonsoft.Json;
using Xunit;
using static AutopilotMonitor.Agent.V2.Core.Tests.Harness.HostAnswers;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Transport
{
    /// <summary>
    /// Where a distress report goes: to the first address, and to the second one when the first
    /// did not take it. The report is the device's only word when its certificate does not get
    /// through, so an address the device cannot use must not swallow it.
    /// </summary>
    public sealed class DistressReporterDeliveryTests : IDisposable
    {
        private const string First = "https://reports.example";
        private const string Second = "https://previous.example";
        private const string DistressPath = "/api/agent/distress";
        private const string TenantId = "11111111-2222-3333-4444-555555555555";
        private const string Finding = "operation=agent/register-session";

        private readonly TempDirectory _tmp = new TempDirectory();
        private readonly AgentLogger _logger;
        private readonly HostRoutingHandler _handler = new HostRoutingHandler();
        private readonly List<SentReport> _sent = new List<SentReport>();
        private readonly DistressReporter _reporter;

        public DistressReporterDeliveryTests()
        {
            _logger = new AgentLogger(_tmp.Path, AgentLogLevel.Debug);
            _reporter = NewReporter(_handler, First, Second);
        }

        public void Dispose()
        {
            _reporter.Dispose();
            _tmp.Dispose();
        }

        private DistressReporter NewReporter(HostRoutingHandler handler, string baseUrl, string? fallbackBaseUrl) =>
            new DistressReporter(
                baseUrl: baseUrl,
                tenantId: TenantId,
                manufacturer: "Contoso",
                model: "TestBox",
                serialNumber: "SN123",
                agentVersion: "2.0.0",
                logger: _logger,
                fallbackBaseUrl: fallbackBaseUrl,
                httpMessageHandler: handler);

        private static Task SendAsync(DistressReporter reporter) =>
            reporter.TrySendAsync(DistressErrorType.ClientCertificateNotReceived, Finding, httpStatusCode: 403);

        private sealed class SentReport
        {
            public SentReport(Uri url, string? tenant, string? correlationId, string body)
            {
                Url = url;
                Tenant = tenant;
                CorrelationId = correlationId;
                Body = body;
            }

            public Uri Url { get; }
            public string? Tenant { get; }
            public string? CorrelationId { get; }
            public string Body { get; }
        }

        /// <summary>Notes what arrived, then answers with <paramref name="answer"/>.</summary>
        private HostAnswer Noting(HostAnswer answer) =>
            async (request, abort) =>
            {
                var body = await request.Content!.ReadAsStringAsync().ConfigureAwait(false);
                lock (_sent)
                {
                    _sent.Add(new SentReport(
                        request.RequestUri!,
                        Header(request, "X-Tenant-Id"),
                        Header(request, ResponseOriginClassifier.CorrelationIdHeader),
                        body));
                }
                return await answer(request, abort).ConfigureAwait(false);
            };

        private static string? Header(HttpRequestMessage request, string name) =>
            request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

        /// <summary>What an address can give instead of taking the report.</summary>
        private static HostAnswer NotTaken(string kind)
        {
            switch (kind)
            {
                case "page_with_200": return NotFromBackend(HttpStatusCode.OK, InterceptionFixtures.ProxyPage);
                case "unreadable_200": return UnreadableBody(HttpStatusCode.OK);
                case "page_with_403": return NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.ProxyPage);
                case "backend_500": return FromBackend(HttpStatusCode.InternalServerError, "{\"success\":false}");
                case "backend_421": return FromBackend((HttpStatusCode)421, "{\"success\":false}");
                case "connect": return Fails(InterceptionFixtures.ConnectionRefused());
                case "dns": return Fails(InterceptionFixtures.NameResolutionFailure());
                case "trust": return Fails(InterceptionFixtures.TrustFailure());
                default: throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
            }
        }

        /// <summary>An answer whose body names a character set that does not exist: reading it fails.</summary>
        private static HostAnswer UnreadableBody(HttpStatusCode status) =>
            (_, __) =>
            {
                var content = new ByteArrayContent(new byte[] { 0x3C, 0x68, 0x31, 0x3E });
                content.Headers.ContentType = new MediaTypeHeaderValue("text/html") { CharSet = "no-such-charset" };
                return Task.FromResult(new HttpResponseMessage(status) { Content = content });
            };

        // ============================================================ the first address

        [Fact]
        public async Task The_first_address_takes_the_report_and_the_second_is_never_asked()
        {
            _handler.At(First, Noting(FromBackend(HttpStatusCode.OK)));
            _handler.At(Second, Noting(FromBackend(HttpStatusCode.OK)));

            await SendAsync(_reporter);

            var sent = Assert.Single(_sent);
            Assert.Equal(First + DistressPath, sent.Url.ToString());
            Assert.Equal(TenantId, sent.Tenant);
            Assert.False(string.IsNullOrEmpty(sent.CorrelationId));

            var report = JsonConvert.DeserializeObject<DistressReport>(sent.Body)!;
            Assert.Equal(TenantId, report.TenantId);
            Assert.Equal(DistressErrorType.ClientCertificateNotReceived, report.ErrorType);
            Assert.Equal(403, report.HttpStatusCode);
            Assert.Equal(Finding, report.Message);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("\r\n")]
        public async Task A_200_without_a_body_counts_as_taken_even_without_the_echo(string? body)
        {
            // The backend answers a report with an empty 200. A proxy that drops the echo header
            // must not turn every report into two.
            _handler.At(First, NotFromBackend(HttpStatusCode.OK, body));
            _handler.At(Second, FromBackend(HttpStatusCode.OK));

            await SendAsync(_reporter);

            Assert.Single(_handler.CallsTo(First));
            Assert.Empty(_handler.CallsTo(Second));
        }

        [Fact]
        public async Task A_200_with_the_echo_counts_as_taken_whatever_its_body()
        {
            _handler.At(First, FromBackend(HttpStatusCode.OK, "{\"success\":true}"));
            _handler.At(Second, FromBackend(HttpStatusCode.OK));

            await SendAsync(_reporter);

            Assert.Single(_handler.CallsTo(First));
            Assert.Empty(_handler.CallsTo(Second));
        }

        // ============================================================ the second address

        [Fact]
        public async Task An_address_that_cannot_be_reached_passes_the_same_report_to_the_second_one()
        {
            _handler.At(First, Noting(Fails(InterceptionFixtures.ConnectionRefused())));
            _handler.At(Second, Noting(FromBackend(HttpStatusCode.OK)));

            await SendAsync(_reporter);

            Assert.Equal(2, _sent.Count);
            Assert.Equal(First + DistressPath, _sent[0].Url.ToString());
            Assert.Equal(Second + DistressPath, _sent[1].Url.ToString());
            Assert.Equal(_sent[0].Body, _sent[1].Body);
            Assert.Equal(TenantId, _sent[1].Tenant);

            // An id per call: its echo says which answer belongs to which call.
            Assert.False(string.IsNullOrEmpty(_sent[1].CorrelationId));
            Assert.NotEqual(_sent[0].CorrelationId, _sent[1].CorrelationId);
        }

        [Theory]
        [InlineData("page_with_200")]
        [InlineData("unreadable_200")]
        [InlineData("page_with_403")]
        [InlineData("backend_500")]
        [InlineData("backend_421")]
        [InlineData("connect")]
        [InlineData("dns")]
        [InlineData("trust")]
        public async Task Anything_but_the_backend_taking_the_report_sends_it_to_the_second_address(string kind)
        {
            _handler.At(First, NotTaken(kind));
            _handler.At(Second, FromBackend(HttpStatusCode.OK));

            await SendAsync(_reporter);

            Assert.Single(_handler.CallsTo(First));
            Assert.Single(_handler.CallsTo(Second));
        }

        [Fact]
        public async Task A_report_no_address_takes_is_given_up_without_an_exception()
        {
            _handler.At(First, Fails(InterceptionFixtures.ConnectionRefused()));
            _handler.At(Second, NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.ProxyPage));

            await SendAsync(_reporter);

            Assert.Single(_handler.CallsTo(First));
            Assert.Single(_handler.CallsTo(Second));
        }

        [Fact]
        public async Task A_reporter_with_one_address_asks_only_that_address()
        {
            var handler = new HostRoutingHandler();
            using var reporter = NewReporter(handler, First, fallbackBaseUrl: null);
            handler.At(First, Fails(InterceptionFixtures.ConnectionRefused()));

            await SendAsync(reporter);

            Assert.Equal(First + DistressPath, Assert.Single(handler.Calls).ToString());
        }

        // ============================================================ the time limit

        [Fact]
        public async Task An_address_that_never_answers_costs_its_time_limit_and_no_more()
        {
            _reporter.AddressTimeLimit = TimeSpan.FromMilliseconds(300);
            _handler.At(First, _handler.HangsWhateverHappens());
            _handler.At(Second, FromBackend(HttpStatusCode.OK));

            var watch = Stopwatch.StartNew();
            await SendAsync(_reporter);
            watch.Stop();

            Assert.Single(_handler.CallsTo(Second));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
        }

        [Fact]
        public async Task The_call_to_an_address_is_aborted_when_its_time_is_up()
        {
            var aborted = new TaskCompletionSource<bool>();
            _reporter.AddressTimeLimit = TimeSpan.FromMilliseconds(300);
            _handler.At(First, HangsUntilAborted(() => aborted.TrySetResult(true)));
            _handler.At(Second, FromBackend(HttpStatusCode.OK));

            await SendAsync(_reporter);

            Assert.Same(aborted.Task, await Task.WhenAny(aborted.Task, Task.Delay(TimeSpan.FromSeconds(5))));
            Assert.Single(_handler.CallsTo(Second));
        }

        [Fact]
        public void A_report_can_take_the_time_limit_of_every_address()
        {
            using var single = NewReporter(new HostRoutingHandler(), First, fallbackBaseUrl: null);

            Assert.Equal(TimeSpan.FromSeconds(5), single.MaxSendDuration);
            Assert.Equal(TimeSpan.FromSeconds(10), _reporter.MaxSendDuration);

            _reporter.AddressTimeLimit = TimeSpan.FromSeconds(2);
            Assert.Equal(TimeSpan.FromSeconds(4), _reporter.MaxSendDuration);
        }

        // ============================================================ the addresses

        [Fact]
        public void A_trailing_slash_of_an_address_is_dropped()
        {
            using var reporter = NewReporter(new HostRoutingHandler(), First + "/", Second + "/");

            Assert.Equal(new[] { First + DistressPath, Second + DistressPath }, reporter.DistressUrls);
        }
    }
}
