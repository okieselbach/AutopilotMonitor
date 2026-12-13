using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Functions.Infrastructure;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Tests.Caching;
using AutopilotMonitor.Functions.Tests.Push;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.Azure.Functions.Worker;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The availability probe of the app for devices: what counts as an answer of the backend, when
/// the platform name is asked as well, and what a run reports. Driven through a scripted HTTP
/// handler; the handshake with the client certificate is what the deployed timer proves.
/// </summary>
public class DeviceApiAvailabilityProbeTests
{
    // Literals on purpose: what the probe asks and reports is pinned here, not read from the code under test.
    private const string DomainHost = "agent.autopilotmonitor.com";
    private const string PlatformHost = "autopilotmonitor-device-api-eu.azurewebsites.net";
    private const string TestName = "device-api-autopilotmonitor-availability";
    private const string CorrelationHeader = "X-Correlation-ID";

    private sealed record SeenRequest(string Url, string? CorrelationId, bool? ConnectionClose);

    /// <summary>Answers per host. Only an answer of the backend echoes the correlation id of the request.</summary>
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _byHost =
            new(StringComparer.OrdinalIgnoreCase);

        public List<SeenRequest> Requests { get; } = new();

        public ScriptedHandler Backend(string host, HttpStatusCode status)
            => Script(host, (request, _) => Task.FromResult(Echoing(request, status)));

        public ScriptedHandler Platform(string host, HttpStatusCode status)
            => Script(host, (_, _) => Task.FromResult(new HttpResponseMessage(status)));

        /// <summary>An answer that carries a correlation id, but not the one this request sent.</summary>
        public ScriptedHandler ForeignEcho(string host, HttpStatusCode status)
            => Script(host, (_, _) =>
            {
                var response = new HttpResponseMessage(status);
                response.Headers.Add(CorrelationHeader, Guid.NewGuid().ToString("N"));
                return Task.FromResult(response);
            });

        public ScriptedHandler Fails(string host, Exception exception)
            => Script(host, (_, _) => Task.FromException<HttpResponseMessage>(exception));

        /// <summary>Answers as the backend after <paramref name="delay"/>, and ends early when the caller gives up.</summary>
        public ScriptedHandler Slow(string host, TimeSpan delay)
            => Script(host, async (request, ct) =>
            {
                await Task.Delay(delay, ct);
                return Echoing(request, HttpStatusCode.OK);
            });

        private static HttpResponseMessage Echoing(HttpRequestMessage request, HttpStatusCode status)
        {
            var response = new HttpResponseMessage(status);
            response.Headers.Add(CorrelationHeader, request.Headers.GetValues(CorrelationHeader).Single());
            return response;
        }

        private ScriptedHandler Script(string host, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer)
        {
            _byHost[host] = answer;
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new SeenRequest(
                request.RequestUri!.ToString(),
                request.Headers.TryGetValues(CorrelationHeader, out var ids) ? string.Join(",", ids) : null,
                request.Headers.ConnectionClose));
            if (!_byHost.TryGetValue(request.RequestUri.Host, out var answer))
                throw new InvalidOperationException($"unscripted host {request.RequestUri.Host}");
            return answer(request, cancellationToken);
        }
    }

    /// <summary>Hands out clients over one handler and keeps the names they were asked for.</summary>
    private sealed class RecordingFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public List<string> Names { get; } = new();
        public RecordingFactory(HttpMessageHandler handler) => _handler = handler;

        public HttpClient CreateClient(string name)
        {
            Names.Add(name);
            return new HttpClient(_handler, disposeHandler: false);
        }
    }

    private sealed class Rig
    {
        public ScriptedHandler Http { get; } = new();
        public RecordingFactory Factory { get; }
        public PushDeliveryServiceTests.CapturingChannel Channel { get; } = new();
        public CapturingLogger<DeviceApiAvailabilityProbe> Logger { get; } = new();
        public DeviceApiAvailabilityProbe Probe { get; }

        public Rig(TimeSpan? budget = null)
        {
            Factory = new RecordingFactory(Http);
            var probe = new DeviceApiAvailabilityProbe(Factory, PushDeliveryServiceTests.Telemetry(Channel), Logger)
            {
                RunLocation = "the-app-that-asked",
            };
            Probe = budget is null
                ? probe
                : new DeviceApiAvailabilityProbe(Factory, PushDeliveryServiceTests.Telemetry(Channel), Logger)
                {
                    RunLocation = "the-app-that-asked",
                    Budget = budget.Value,
                };
        }

        public AvailabilityTelemetry Reported() => Assert.Single(Channel.Items.OfType<AvailabilityTelemetry>());
    }

    // ── what counts as an answer ────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_backend_answer_under_the_domain_is_a_success_and_the_platform_name_is_not_asked()
    {
        var rig = new Rig();
        rig.Http.Backend(DomainHost, HttpStatusCode.OK);

        var result = await rig.Probe.RunAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Null(result.PlatformName);
        Assert.Equal(new[] { $"https://{DomainHost}/api/health" }, rig.Http.Requests.Select(r => r.Url));
        var reported = rig.Reported();
        Assert.Equal(TestName, reported.Name);
        Assert.True(reported.Success);
        Assert.Equal("the-app-that-asked", reported.RunLocation);
        Assert.True(string.IsNullOrEmpty(reported.Message));
        Assert.Equal(DomainHost, reported.Properties["host"]);
        Assert.Equal("200", reported.Properties["status"]);
        Assert.Equal("", reported.Properties["failure"]);
        Assert.False(reported.Properties.ContainsKey("platformNameReachable"));
        Assert.Equal(TimeSpan.FromMilliseconds(result.Domain.ElapsedMs), reported.Duration);
        Assert.Empty(rig.Logger.Warnings);
    }

    [Fact]
    public async Task Every_request_can_be_echoed_opens_a_connection_of_its_own_and_goes_through_the_client_with_the_certificate()
    {
        var rig = new Rig();
        rig.Http.Platform(DomainHost, HttpStatusCode.Forbidden).Backend(PlatformHost, HttpStatusCode.OK);

        await rig.Probe.RunAsync(CancellationToken.None);

        Assert.Equal(
            new[] { $"https://{DomainHost}/api/health", $"https://{PlatformHost}/api/health" },
            rig.Http.Requests.Select(r => r.Url));
        Assert.All(rig.Http.Requests, r =>
        {
            // What the backend's correlation id step takes over and echoes; anything else it replaces.
            Assert.Matches(@"^[A-Za-z0-9_-]{1,128}\z", r.CorrelationId!);
            Assert.True(r.ConnectionClose);
        });
        Assert.NotEqual(rig.Http.Requests[0].CorrelationId, rig.Http.Requests[1].CorrelationId);
        // The client of this name is the one whose handler presents the client certificate.
        Assert.Equal(new[] { "device-api-availability", "device-api-availability" }, rig.Factory.Names);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task An_answer_without_the_echo_did_not_come_from_the_backend(HttpStatusCode status)
    {
        var rig = new Rig();
        rig.Http.Platform(DomainHost, status).Backend(PlatformHost, HttpStatusCode.OK);

        var result = await rig.Probe.RunAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.False(result.Domain.FromBackend);
        var reported = rig.Reported();
        Assert.False(reported.Success);
        Assert.Equal(((int)status).ToString(), reported.Properties["status"]);
        Assert.Equal("true", reported.Properties["platformNameReachable"]);
        Assert.Equal(
            $"{DomainHost}: HTTP {(int)status}, not from the backend. Asked right after under its platform name ({PlatformHost}): the backend answered.",
            reported.Message);
        Assert.Equal(new[] { $"Device API availability probe failed. {reported.Message}" }, rig.Logger.Warnings);
    }

    [Fact]
    public async Task The_echo_of_another_request_does_not_count()
    {
        var rig = new Rig();
        rig.Http.ForeignEcho(DomainHost, HttpStatusCode.OK).Backend(PlatformHost, HttpStatusCode.OK);

        var result = await rig.Probe.RunAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.False(result.Domain.FromBackend);
        Assert.False(rig.Reported().Success);
    }

    [Fact]
    public async Task The_rate_limit_refusal_of_the_backend_is_the_answer_of_a_running_host()
    {
        var rig = new Rig();
        rig.Http.Backend(DomainHost, HttpStatusCode.TooManyRequests);

        var result = await rig.Probe.RunAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(rig.Reported().Success);
        Assert.Single(rig.Http.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.MisdirectedRequest)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Any_other_status_of_the_backend_fails_the_run(HttpStatusCode status)
    {
        var rig = new Rig();
        rig.Http.Backend(DomainHost, status).Platform(PlatformHost, HttpStatusCode.ServiceUnavailable);

        var result = await rig.Probe.RunAsync(CancellationToken.None);

        Assert.False(result.Success);
        var reported = rig.Reported();
        Assert.False(reported.Success);
        Assert.Equal("false", reported.Properties["platformNameReachable"]);
        Assert.Equal(
            $"{DomainHost}: HTTP {(int)status} from the backend. Asked right after under its platform name ({PlatformHost}): HTTP 503, not from the backend.",
            reported.Message);
    }

    // ── no answer ───────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(HttpRequestError.NameResolutionError)]
    [InlineData(HttpRequestError.SecureConnectionError)]
    [InlineData(HttpRequestError.ConnectionError)]
    public async Task A_failed_connection_reports_its_class_and_leaves_the_exception_text_to_the_log(HttpRequestError error)
    {
        var rig = new Rig();
        rig.Http.Fails(DomainHost, new HttpRequestException(error, "text-of-the-exception"))
            .Backend(PlatformHost, HttpStatusCode.OK);

        var result = await rig.Probe.RunAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Null(result.Domain.Status);
        var reported = rig.Reported();
        Assert.Equal(error.ToString(), reported.Properties["failure"]);
        Assert.Equal("", reported.Properties["status"]);
        Assert.Equal(
            $"{DomainHost}: connection failed ({error}). Asked right after under its platform name ({PlatformHost}): the backend answered.",
            reported.Message);
        // One warning for the connection (it carries the exception), one for the run.
        Assert.Equal(
            new[]
            {
                $"Device API availability probe: the connection to {DomainHost} failed ({error})",
                $"Device API availability probe failed. {reported.Message}",
            },
            rig.Logger.Warnings);
    }

    [Fact]
    public async Task No_answer_within_the_budget_ends_the_wait_and_is_reported_as_a_timeout()
    {
        var rig = new Rig(budget: TimeSpan.FromMilliseconds(50));
        // It would answer as the backend after five seconds: without the budget this run would pass.
        rig.Http.Slow(DomainHost, TimeSpan.FromSeconds(5)).Backend(PlatformHost, HttpStatusCode.OK);

        var result = await rig.Probe.RunAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Null(result.Domain.Status);
        var reported = rig.Reported();
        Assert.Equal("Timeout", reported.Properties["failure"]);
        Assert.Equal(
            $"{DomainHost}: no answer in time. Asked right after under its platform name ({PlatformHost}): the backend answered.",
            reported.Message);
        Assert.True(reported.Duration < TimeSpan.FromSeconds(5), $"the wait took {reported.Duration}: it did not end at the budget");
    }

    [Fact]
    public void The_budget_of_one_address_is_ten_seconds()
    {
        // Covers the start of a process (3..5s), and two addresses still end long before the next run.
        var probe = new Rig().Probe;

        Assert.Equal(TimeSpan.FromSeconds(10), probe.Budget);
    }

    [Fact]
    public async Task A_run_the_host_cancels_reports_nothing()
    {
        var rig = new Rig();
        rig.Http.Slow(DomainHost, TimeSpan.FromSeconds(5));
        using var stopping = new CancellationTokenSource();
        stopping.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Probe.RunAsync(stopping.Token));

        // A host that shuts down is not an outage of the app it was asking.
        Assert.Empty(rig.Channel.Items);
        Assert.Empty(rig.Logger.Warnings);
    }

    // ── the client certificate ──────────────────────────────────────────────────────────────

    [Fact]
    public void The_handler_presents_one_client_certificate_with_its_key_and_follows_no_redirect()
    {
        using var handler = Assert.IsType<HttpClientHandler>(DeviceApiAvailabilityProbe.CreateHandler());

        var certificate = Assert.IsType<X509Certificate2>(Assert.Single(handler.ClientCertificates.Cast<X509Certificate>()));
        Assert.True(certificate.HasPrivateKey);
        Assert.Equal(ClientCertificateOption.Manual, handler.ClientCertificateOptions);
        Assert.False(handler.AllowAutoRedirect);
    }

    [Fact]
    public void The_certificate_is_self_signed_backdated_and_outlives_any_process()
    {
        var now = new DateTimeOffset(2026, 12, 13, 9, 30, 0, TimeSpan.Zero);

        using var certificate = DeviceApiAvailabilityProbe.CreateThrowawayCertificate(now);

        Assert.Equal(certificate.SubjectName.RawData, certificate.IssuerName.RawData);
        Assert.Equal(now.AddMinutes(-5).UtcDateTime, certificate.NotBefore.ToUniversalTime());
        Assert.Equal(now.AddYears(1).UtcDateTime, certificate.NotAfter.ToUniversalTime());
        using var publicKey = certificate.GetRSAPublicKey();
        Assert.Equal(2048, publicKey!.KeySize);
        // sha256WithRSAEncryption
        Assert.Equal("1.2.840.113549.1.1.11", certificate.SignatureAlgorithm.Value);
    }

    [Fact]
    public void Program_gives_the_probe_s_client_the_certificate_handler_for_the_life_of_the_process()
    {
        var src = File.ReadAllText(TestRepository.Path("src", "Backend", "AutopilotMonitor.Functions", "Program.cs"));

        Assert.Matches(
            @"AddHttpClient\(DeviceApiAvailabilityProbe\.HttpClientName\)\s*"
            + @"\.ConfigurePrimaryHttpMessageHandler\(DeviceApiAvailabilityProbe\.CreateHandler\)\s*"
            + @"\.SetHandlerLifetime\(Timeout\.InfiniteTimeSpan\);",
            src);
        Assert.Contains("AddSingleton<DeviceApiAvailabilityProbe>()", src, StringComparison.Ordinal);
    }

    // ── the result ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Availability_results_are_outside_the_sampling_of_the_sdk()
    {
        // The count of results is the signal, and RunAsync sets no sampling percentage: the type
        // takes none. Should an SDK update change that, the percentage has to be set to 100 there.
        Assert.False(typeof(ISupportSampling).IsAssignableFrom(typeof(AvailabilityTelemetry)));
    }

    // ── the timer ───────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(BackendRole.All, 1)]
    [InlineData(BackendRole.Portal, 0)]
    [InlineData(BackendRole.Device, 0)]
    [InlineData(BackendRole.Standalone, 0)]
    public async Task The_timer_asks_only_in_the_app_that_runs_the_timers_next_to_the_app_for_devices(BackendRole role, int asks)
    {
        var rig = new Rig();
        rig.Http.Backend(DomainHost, HttpStatusCode.OK);
        var timer = new DeviceApiAvailabilityTimerFunction(rig.Probe, new BackendProcessShape(role, 0));

        await timer.Run(new object(), CancellationToken.None);

        Assert.Equal(asks, rig.Http.Requests.Count);
        Assert.Equal(asks, rig.Channel.Items.Count);
    }

    [Fact]
    public void The_timer_fires_every_two_minutes_under_the_name_the_deploy_and_the_logs_know()
    {
        var run = typeof(DeviceApiAvailabilityTimerFunction).GetMethod(nameof(DeviceApiAvailabilityTimerFunction.Run))!;

        Assert.Equal("DeviceApiAvailabilityTimer", run.GetCustomAttribute<FunctionAttribute>()!.Name);
        // An idle process of the app for devices is given up after 3 to 6 minutes (measured).
        Assert.Equal("0 */2 * * * *", run.GetParameters()[0].GetCustomAttribute<TimerTriggerAttribute>()!.Schedule);
    }
}
