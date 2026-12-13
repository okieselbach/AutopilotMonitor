using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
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
using Microsoft.Extensions.Logging;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The availability probe of the app for devices: what counts as an answer of the backend, when
/// the platform name is asked as well, which certificate the backend was handed, and what a run
/// reports. Driven through a scripted HTTP handler; the handshake with the client certificate and
/// what the platform does with a certificate in a header are what the deployed timer proves.
/// </summary>
public class DeviceApiAvailabilityProbeTests
{
    // Literals on purpose: what the probe asks and reports is pinned here, not read from the code under test.
    private const string DomainHost = "agent.autopilotmonitor.com";
    private const string PlatformHost = "autopilotmonitor-device-api-eu.azurewebsites.net";
    private const string TestName = "device-api-autopilotmonitor-availability";
    private const string CertificateTestName = "device-api-autopilotmonitor-client-certificate";

    // One pair for the class: making its key takes long enough to count over all tests.
    private static readonly DeviceProbeCertificates Certificates = DeviceProbeCertificates.Create(DateTimeOffset.UtcNow);

    // The thumbprint as a tool outside the backend would compute it: the hash of the bytes.
    private static string Sha256Of(byte[] der) => Convert.ToHexString(SHA256.HashData(der));

    private static readonly string ConnectionSha256 = Sha256Of(Certificates.Connection.RawData);
    private static readonly string AnotherSha256 = Sha256Of(new byte[] { 1, 2, 3 });

    private sealed class Rig
    {
        public ScriptedProbeHandler Http { get; } = new();
        public RecordingHttpClientFactory Factory { get; }
        public PushDeliveryServiceTests.CapturingChannel Channel { get; } = new();
        public CapturingLogger<DeviceApiAvailabilityProbe> Logger { get; } = new();
        public DeviceApiAvailabilityProbe Probe { get; }

        public Rig(TimeSpan? budget = null)
        {
            Factory = new RecordingHttpClientFactory(Http);
            var probe = new DeviceApiAvailabilityProbe(Factory, PushDeliveryServiceTests.Telemetry(Channel), Logger)
            {
                RunLocation = "the-app-that-asked",
                Certificates = Certificates,
            };
            Probe = budget is null
                ? probe
                : new DeviceApiAvailabilityProbe(Factory, PushDeliveryServiceTests.Telemetry(Channel), Logger)
                {
                    RunLocation = "the-app-that-asked",
                    Certificates = Certificates,
                    Budget = budget.Value,
                };
        }

        /// <summary>The platform as measured: whatever a request carries, the backend is handed the certificate of the connection.</summary>
        public Rig PlatformReplacesTheHeader()
        {
            Http.BackendNaming(DomainHost, _ => ConnectionSha256);
            return this;
        }

        /// <summary>A platform that hands the backend what a request carries in the header.</summary>
        public Rig PlatformLetsTheHeaderThrough()
        {
            Http.BackendNaming(DomainHost, inHeader => inHeader is null ? ConnectionSha256 : Sha256Of(Convert.FromBase64String(inHeader)));
            return this;
        }

        public List<AvailabilityTelemetry> Results(string name)
            => Channel.Items.OfType<AvailabilityTelemetry>().Where(a => a.Name == name).ToList();

        public AvailabilityTelemetry Reported() => Assert.Single(Results(TestName));

        public AvailabilityTelemetry ReportedCheck() => Assert.Single(Results(CertificateTestName));

        public IReadOnlyList<string> Errors => Logger.Entries.Where(e => e.Level == LogLevel.Error).Select(e => e.Message).ToList();
    }

    // ── what counts as an answer ────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_backend_answer_under_the_domain_is_a_success_and_the_platform_name_is_not_asked()
    {
        var rig = new Rig().PlatformReplacesTheHeader();

        var result = await rig.Probe.RunAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Null(result.PlatformName);
        Assert.All(rig.Http.Requests, r => Assert.Equal($"https://{DomainHost}/api/health", r.Url));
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
        Assert.Empty(rig.Errors);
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
    [InlineData("the rate limit of the backend")]
    [InlineData("a page of the platform")]
    [InlineData("a page of the platform that says 200")]
    [InlineData("a failing backend")]
    public async Task Without_an_answer_of_the_health_route_under_the_domain_there_is_no_certificate_check(string domain)
    {
        var rig = new Rig();
        // The platform name answers as the health route does: the check is about the address devices use.
        rig.Http.BackendNaming(PlatformHost, _ => ConnectionSha256);
        _ = domain switch
        {
            "the rate limit of the backend" => rig.Http.Backend(DomainHost, HttpStatusCode.TooManyRequests),
            "a page of the platform" => rig.Http.Platform(DomainHost, HttpStatusCode.Forbidden),
            "a page of the platform that says 200" => rig.Http.Platform(DomainHost, HttpStatusCode.OK),
            "a failing backend" => rig.Http.Backend(DomainHost, HttpStatusCode.InternalServerError),
            _ => throw new ArgumentOutOfRangeException(nameof(domain), domain, null),
        };

        var result = await rig.Probe.RunAsync(CancellationToken.None);

        Assert.Null(result.Certificate);
        Assert.Empty(rig.Results(CertificateTestName));
        Assert.All(rig.Http.Requests, r => Assert.Null(r.CertificateInHeader));
        rig.Reported();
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

    // ── the single ask ──────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("the backend with 200", "1.5.1369")]
    [InlineData("the backend with 429", null)]
    [InlineData("somebody else with 200", null)]
    [InlineData("the backend with 200 and no body", null)]
    public async Task A_single_ask_names_a_build_only_from_a_health_body_of_the_backend(string answer, string? expectedVersion)
    {
        const string body = "{\"status\":\"healthy\",\"version\":\"1.5.1369\",\"commitHash\":\"f855546\"}";
        var rig = new Rig();
        _ = answer switch
        {
            "the backend with 200" => rig.Http.Backend(DomainHost, HttpStatusCode.OK, body),
            "the backend with 429" => rig.Http.Backend(DomainHost, HttpStatusCode.TooManyRequests, body),
            "somebody else with 200" => rig.Http.Platform(DomainHost, HttpStatusCode.OK, body),
            "the backend with 200 and no body" => rig.Http.Backend(DomainHost, HttpStatusCode.OK),
            _ => throw new ArgumentOutOfRangeException(nameof(answer), answer, null),
        };

        var asked = await rig.Probe.AskAsync($"https://{DomainHost}", CancellationToken.None);

        Assert.Equal(expectedVersion, asked.Build?.Version);
        // An availability result is the run's to report: the System Health card asks without one.
        Assert.Empty(rig.Channel.Items);
        // And it asks once, without a certificate in a header: the check is the run's as well.
        Assert.Null(Assert.Single(rig.Http.Requests).CertificateInHeader);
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
        // The one the certificate check expects the backend to be handed.
        Assert.Same(DeviceProbeCertificates.OfThisProcess.Connection, certificate);
    }

    [Fact]
    public void A_process_has_one_pair_of_certificates_and_the_probe_compares_with_it_unless_given_another()
    {
        var probe = new DeviceApiAvailabilityProbe(
            new RecordingHttpClientFactory(new ScriptedProbeHandler()),
            PushDeliveryServiceTests.Telemetry(new PushDeliveryServiceTests.CapturingChannel()),
            new CapturingLogger<DeviceApiAvailabilityProbe>());

        Assert.Same(DeviceProbeCertificates.OfThisProcess, DeviceProbeCertificates.OfThisProcess);
        Assert.Same(DeviceProbeCertificates.OfThisProcess, probe.Certificates);
        Assert.Same(Certificates, new Rig().Probe.Certificates);
    }

    [Fact]
    public void The_pair_is_two_different_certificates_and_the_second_exists_as_bytes_only()
    {
        var pair = DeviceProbeCertificates.Create(new DateTimeOffset(2026, 12, 13, 9, 30, 0, TimeSpan.Zero));

        Assert.True(pair.Connection.HasPrivateKey);
        Assert.Equal(Sha256Of(pair.Connection.RawData), pair.ConnectionSha256);
        // What the platform's header carries: Base64 of the bytes of a certificate.
        var bytes = Convert.FromBase64String(pair.HeaderValue);
        using var inHeader = X509CertificateLoader.LoadCertificate(bytes);
        Assert.False(inHeader.HasPrivateKey);
        Assert.Equal(Sha256Of(bytes), pair.HeaderSha256);
        Assert.NotEqual(pair.ConnectionSha256, pair.HeaderSha256);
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

    // ── the certificate the backend was handed ──────────────────────────────────────────────

    [Fact]
    public async Task A_run_asks_once_more_with_a_second_certificate_in_the_header_of_the_platform()
    {
        var rig = new Rig().PlatformReplacesTheHeader();

        await rig.Probe.RunAsync(CancellationToken.None);

        Assert.Equal(
            new[] { $"https://{DomainHost}/api/health", $"https://{DomainHost}/api/health" },
            rig.Http.Requests.Select(r => r.Url));
        var first = rig.Http.Requests[0];
        var second = rig.Http.Requests[1];
        // The availability result rests on a request without the header.
        Assert.Null(first.CertificateInHeader);
        // What the header carries is a certificate, and not the one the connection presents.
        using var inHeader = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(second.CertificateInHeader!));
        Assert.NotEqual(Certificates.Connection.RawData, inHeader.RawData);
        Assert.True(second.ConnectionClose);
        Assert.Matches(@"^[A-Za-z0-9_-]{1,128}\z", second.CorrelationId!);
        Assert.NotEqual(first.CorrelationId, second.CorrelationId);
        Assert.Equal(new[] { "device-api-availability", "device-api-availability" }, rig.Factory.Names);
    }

    [Fact]
    public async Task The_check_passes_when_the_backend_was_handed_the_certificate_of_the_connection()
    {
        var rig = new Rig().PlatformReplacesTheHeader();

        var result = await rig.Probe.RunAsync(CancellationToken.None);

        Assert.True(result.Certificate!.Passed);
        var reported = rig.ReportedCheck();
        Assert.True(reported.Success);
        Assert.Equal("the-app-that-asked", reported.RunLocation);
        Assert.True(string.IsNullOrEmpty(reported.Message));
        Assert.Equal(DomainHost, reported.Properties["host"]);
        Assert.Equal("connection", reported.Properties["handed"]);
        Assert.Equal("connection", reported.Properties["withoutHeader"]);
        Assert.Equal("200", reported.Properties["status"]);
        Assert.Equal("", reported.Properties["failure"]);
        Assert.Equal(TimeSpan.FromMilliseconds(result.Certificate.Answer.ElapsedMs), reported.Duration);
        Assert.Empty(rig.Logger.Warnings);
        Assert.Empty(rig.Errors);
    }

    [Fact]
    public async Task The_availability_result_is_stamped_with_the_start_of_its_request()
    {
        var rig = new Rig();
        DateTimeOffset? arrived = null;
        rig.Http.Answers(DomainHost, async (request, ct) =>
        {
            arrived ??= DateTimeOffset.UtcNow;
            await Task.Delay(TimeSpan.FromMilliseconds(80), ct);
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.Add(ScriptedProbeHandler.CorrelationHeader, request.Headers.GetValues(ScriptedProbeHandler.CorrelationHeader).Single());
            response.Headers.Add(ScriptedProbeHandler.NamedCertificateHeader, ConnectionSha256);
            return response;
        });
        var before = DateTimeOffset.UtcNow;

        await rig.Probe.RunAsync(CancellationToken.None);

        // A result stamped when it is reported would lie behind the arrival of its request.
        Assert.NotNull(arrived);
        Assert.InRange(rig.Reported().Timestamp, before, arrived.Value);
    }

    [Fact]
    public async Task The_result_of_the_check_is_timed_by_the_request_with_the_header()
    {
        var rig = new Rig().PlatformReplacesTheHeader();
        DateTimeOffset? arrived = null;
        rig.Http.WithCertificateInHeader.Answers(DomainHost, async (request, ct) =>
        {
            arrived = DateTimeOffset.UtcNow;
            await Task.Delay(TimeSpan.FromMilliseconds(80), ct);
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.Add(ScriptedProbeHandler.CorrelationHeader, request.Headers.GetValues(ScriptedProbeHandler.CorrelationHeader).Single());
            response.Headers.Add(ScriptedProbeHandler.NamedCertificateHeader, ConnectionSha256);
            return response;
        });
        var before = DateTimeOffset.UtcNow;

        var result = await rig.Probe.RunAsync(CancellationToken.None);

        var after = DateTimeOffset.UtcNow;
        var availability = rig.Reported();
        var check = rig.ReportedCheck();
        Assert.True(check.Success);
        Assert.True(check.Duration >= TimeSpan.FromMilliseconds(50), $"the check took {check.Duration}: that is not the request that waited");
        Assert.Equal(TimeSpan.FromMilliseconds(result.Certificate!.Answer.ElapsedMs), check.Duration);
        Assert.InRange(check.Timestamp, before, after);
        // The check starts once the first request has its answer, and its time is that start:
        // a result stamped when it is reported would lie behind the request's arrival.
        Assert.True(check.Timestamp >= availability.Timestamp);
        Assert.NotNull(arrived);
        Assert.True(check.Timestamp <= arrived, $"the check is stamped {check.Timestamp:O}, after its request arrived at {arrived:O}");
    }

    [Fact]
    public async Task A_platform_that_lets_the_header_through_fails_the_check_and_is_logged_as_an_error()
    {
        var rig = new Rig().PlatformLetsTheHeaderThrough();

        var result = await rig.Probe.RunAsync(CancellationToken.None);

        Assert.False(result.Certificate!.Passed);
        var reported = rig.ReportedCheck();
        Assert.False(reported.Success);
        Assert.Equal("header", reported.Properties["handed"]);
        Assert.Equal("connection", reported.Properties["withoutHeader"]);
        Assert.Equal("200", reported.Properties["status"]);
        Assert.Equal(
            $"{DomainHost}: the backend was handed the certificate a request header carried, not the certificate of the connection. "
            + "Without that header it was handed the certificate of the connection.",
            reported.Message);
        Assert.Equal(new[] { $"Device API certificate check failed. {reported.Message}" }, rig.Errors);
        Assert.Empty(rig.Logger.Warnings);
        // The address answered: whether it is available is the other result's question.
        Assert.True(result.Success);
        Assert.True(rig.Reported().Success);
    }

    [Theory]
    [InlineData("another certificate", "other", "the backend was handed a certificate that is neither the one of the connection nor the one a request header carried")]
    [InlineData("no certificate", "none", "the backend named no certificate for a request that carried one in a header")]
    public async Task Any_other_certificate_or_none_fails_the_check_as_a_warning(string named, string handed, string found)
    {
        var rig = new Rig();
        rig.Http.BackendNaming(DomainHost, inHeader => inHeader is null ? ConnectionSha256 : named == "no certificate" ? null : AnotherSha256);

        var result = await rig.Probe.RunAsync(CancellationToken.None);

        Assert.False(result.Certificate!.Passed);
        var reported = rig.ReportedCheck();
        Assert.False(reported.Success);
        Assert.Equal(handed, reported.Properties["handed"]);
        Assert.Equal(
            $"{DomainHost}: {found}. Without that header it was handed the certificate of the connection.",
            reported.Message);
        Assert.Equal(new[] { $"Device API certificate check failed. {reported.Message}" }, rig.Logger.Warnings);
        Assert.Empty(rig.Errors);
        Assert.True(rig.Reported().Success);
    }

    [Theory]
    [InlineData("the certificate of the connection", "connection")]
    [InlineData("no certificate", "none")]
    [InlineData("another certificate", "other")]
    [InlineData("the certificate the other request carried in a header", "header")]
    public async Task A_failed_check_says_what_the_request_without_the_header_was_handed(string words, string property)
    {
        var rig = new Rig();
        rig.Http.BackendNaming(DomainHost, inHeader => inHeader != null ? null : property switch
        {
            "connection" => ConnectionSha256,
            "none" => null,
            "other" => AnotherSha256,
            "header" => Sha256Of(Convert.FromBase64String(Certificates.HeaderValue)),
            _ => throw new ArgumentOutOfRangeException(nameof(property), property, null),
        });

        await rig.Probe.RunAsync(CancellationToken.None);

        var reported = rig.ReportedCheck();
        Assert.Equal("none", reported.Properties["handed"]);
        Assert.Equal(property, reported.Properties["withoutHeader"]);
        Assert.Equal(
            $"{DomainHost}: the backend named no certificate for a request that carried one in a header. Without that header it was handed {words}.",
            reported.Message);
    }

    [Fact]
    public async Task The_check_rests_on_the_request_with_the_header_alone()
    {
        // The first request reached a process that names nothing, as one of an older build would.
        var rig = new Rig();
        rig.Http.BackendNaming(DomainHost, inHeader => inHeader is null ? null : ConnectionSha256);

        var result = await rig.Probe.RunAsync(CancellationToken.None);

        Assert.True(result.Certificate!.Passed);
        var reported = rig.ReportedCheck();
        Assert.True(reported.Success);
        Assert.Equal("connection", reported.Properties["handed"]);
        Assert.Equal("none", reported.Properties["withoutHeader"]);
        Assert.Empty(rig.Logger.Warnings);
    }

    [Fact]
    public async Task A_thumbprint_in_lower_case_names_the_same_certificate()
    {
        var rig = new Rig();
        rig.Http.BackendNaming(DomainHost, _ => ConnectionSha256.ToLowerInvariant());

        await rig.Probe.RunAsync(CancellationToken.None);

        Assert.True(rig.ReportedCheck().Success);
    }

    [Theory]
    [InlineData("a page of the platform", "403", "", "HTTP 403, not from the backend")]
    [InlineData("an error of the backend", "500", "", "HTTP 500 from the backend")]
    [InlineData("the rate limit of the backend", "429", "", "HTTP 429 from the backend")]
    [InlineData("a failed connection", "", "ConnectionError", "connection failed (ConnectionError)")]
    public async Task A_request_with_the_header_that_the_health_route_did_not_answer_fails_the_check(
        string answer, string status, string failure, string words)
    {
        var rig = new Rig().PlatformReplacesTheHeader();
        _ = answer switch
        {
            "a page of the platform" => rig.Http.WithCertificateInHeader.Platform(DomainHost, HttpStatusCode.Forbidden),
            "an error of the backend" => rig.Http.WithCertificateInHeader.Backend(DomainHost, HttpStatusCode.InternalServerError),
            "the rate limit of the backend" => rig.Http.WithCertificateInHeader.Backend(DomainHost, HttpStatusCode.TooManyRequests),
            "a failed connection" => rig.Http.WithCertificateInHeader.Fails(DomainHost, new HttpRequestException(HttpRequestError.ConnectionError, "text-of-the-exception")),
            _ => throw new ArgumentOutOfRangeException(nameof(answer), answer, null),
        };

        var result = await rig.Probe.RunAsync(CancellationToken.None);

        Assert.False(result.Certificate!.Passed);
        Assert.Null(result.Certificate.Handed);
        var reported = rig.ReportedCheck();
        Assert.False(reported.Success);
        Assert.Equal("not_answered", reported.Properties["handed"]);
        Assert.Equal("connection", reported.Properties["withoutHeader"]);
        Assert.Equal(status, reported.Properties["status"]);
        Assert.Equal(failure, reported.Properties["failure"]);
        Assert.Equal(
            $"{DomainHost}: the request that carried a certificate in a header got no answer to compare ({words}). "
            + "Without that header it was handed the certificate of the connection.",
            reported.Message);
        Assert.Equal($"Device API certificate check failed. {reported.Message}", rig.Logger.Warnings[^1]);
        Assert.Empty(rig.Errors);
        // A run that could not compare is not a green one, and the address is still available.
        Assert.True(rig.Reported().Success);
    }

    [Fact]
    public async Task A_status_other_than_200_names_no_certificate_whatever_its_headers_say()
    {
        var rig = new Rig().PlatformReplacesTheHeader();
        rig.Http.WithCertificateInHeader.Answers(DomainHost, (request, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            response.Headers.Add(ScriptedProbeHandler.CorrelationHeader, request.Headers.GetValues(ScriptedProbeHandler.CorrelationHeader).Single());
            response.Headers.Add(ScriptedProbeHandler.NamedCertificateHeader, ConnectionSha256);
            return Task.FromResult(response);
        });

        var result = await rig.Probe.RunAsync(CancellationToken.None);

        Assert.False(result.Certificate!.Passed);
        Assert.Equal("not_answered", rig.ReportedCheck().Properties["handed"]);
    }

    [Fact]
    public async Task A_thumbprint_in_an_answer_that_is_not_the_backend_s_names_no_certificate()
    {
        var rig = new Rig().PlatformReplacesTheHeader();
        rig.Http.WithCertificateInHeader.Answers(DomainHost, (_, _) =>
        {
            // 200 with the thumbprint, but without the echo: somebody else answered.
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.Add(ScriptedProbeHandler.NamedCertificateHeader, ConnectionSha256);
            return Task.FromResult(response);
        });

        var result = await rig.Probe.RunAsync(CancellationToken.None);

        Assert.False(result.Certificate!.Passed);
        Assert.Null(result.Certificate.Answer.HandedCertificateSha256);
        Assert.Equal("not_answered", rig.ReportedCheck().Properties["handed"]);
    }

    [Fact]
    public async Task The_budget_of_one_address_holds_for_the_request_with_the_header()
    {
        var rig = new Rig(budget: TimeSpan.FromMilliseconds(50)).PlatformReplacesTheHeader();
        // It would answer as the health route after five seconds: without the budget the check would pass.
        rig.Http.WithCertificateInHeader.Answers(DomainHost, async (request, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.Add(ScriptedProbeHandler.CorrelationHeader, request.Headers.GetValues(ScriptedProbeHandler.CorrelationHeader).Single());
            response.Headers.Add(ScriptedProbeHandler.NamedCertificateHeader, ConnectionSha256);
            return response;
        });

        var result = await rig.Probe.RunAsync(CancellationToken.None);

        Assert.False(result.Certificate!.Passed);
        var reported = rig.ReportedCheck();
        Assert.Equal("not_answered", reported.Properties["handed"]);
        Assert.Equal("Timeout", reported.Properties["failure"]);
        Assert.Equal("", reported.Properties["status"]);
        Assert.Equal(
            $"{DomainHost}: the request that carried a certificate in a header got no answer to compare (no answer in time). "
            + "Without that header it was handed the certificate of the connection.",
            reported.Message);
        Assert.True(reported.Duration < TimeSpan.FromSeconds(5), $"the wait took {reported.Duration}: it did not end at the budget");
    }

    [Fact]
    public async Task A_host_that_stops_during_the_check_has_reported_the_availability_and_reports_no_check()
    {
        var rig = new Rig().PlatformReplacesTheHeader();
        using var stopping = new CancellationTokenSource();
        rig.Http.WithCertificateInHeader.Answers(DomainHost, async (_, ct) =>
        {
            stopping.Cancel();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Probe.RunAsync(stopping.Token));

        Assert.True(rig.Reported().Success);
        Assert.Empty(rig.Results(CertificateTestName));
        Assert.Empty(rig.Logger.Warnings);
        Assert.Empty(rig.Errors);
    }

    [Theory]
    [InlineData(true, "connection")]
    [InlineData(false, "header")]
    public async Task What_the_health_route_of_the_app_for_devices_names_is_what_the_probe_compares(bool platformReplacesTheHeader, string handed)
    {
        // Behind the probe is the real health route, handed a certificate the way the platform
        // hands one over: the one of the connection, or what the request carried in the header.
        var ofTheConnection = Convert.ToBase64String(Certificates.Connection.RawData);
        var rig = new Rig();
        rig.Http.Answers(DomainHost, async (request, _) =>
        {
            var inHeader = request.Headers.TryGetValues(ScriptedProbeHandler.CertificateHeader, out var values) ? values.Single() : null;
            var route = await HealthRouteHandshakeCertificateTests.CallAsync(
                BackendRole.Device, platformReplacesTheHeader || inHeader is null ? ofTheConnection : inHeader);
            var response = new HttpResponseMessage(route.StatusCode);
            response.Headers.Add(ScriptedProbeHandler.CorrelationHeader, request.Headers.GetValues(ScriptedProbeHandler.CorrelationHeader).Single());
            // Every header of the route, by whatever name it chose: the probe has to find its own.
            foreach (var header in route.Headers)
                response.Headers.TryAddWithoutValidation(header.Key, header.Value);
            return response;
        });

        await rig.Probe.RunAsync(CancellationToken.None);

        var reported = rig.ReportedCheck();
        Assert.Equal(handed, reported.Properties["handed"]);
        Assert.Equal("connection", reported.Properties["withoutHeader"]);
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
    public async Task The_timer_asks_only_in_the_app_that_runs_the_timers_next_to_the_app_for_devices(BackendRole role, int runs)
    {
        var rig = new Rig().PlatformReplacesTheHeader();
        var timer = new DeviceApiAvailabilityTimerFunction(rig.Probe, new BackendProcessShape(role, 0));

        await timer.Run(new object(), CancellationToken.None);

        // A run is the availability and the certificate check: two requests, one result each.
        Assert.Equal(runs * 2, rig.Http.Requests.Count);
        Assert.Equal(runs, rig.Results(TestName).Count);
        Assert.Equal(runs, rig.Results(CertificateTestName).Count);
        Assert.Equal(runs * 2, rig.Channel.Items.Count);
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
