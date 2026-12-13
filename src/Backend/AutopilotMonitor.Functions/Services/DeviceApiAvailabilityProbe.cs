using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AutopilotMonitor.Functions.Middleware;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services;

/// <summary>
/// Asks the Function App for devices for its health and reports the answer as an availability
/// result. That app takes no request without a TLS client certificate, so an availability test of
/// the platform cannot ask it. This probe presents a certificate that means nothing: the platform
/// in front of the app takes any, and the health route checks none.
/// <para>
/// It asks the address devices use (<see cref="Constants.DeviceApiBaseUrl"/>). When the backend
/// does not answer there, it asks the same app under its platform name as well: the result then
/// holds both answers, and the second request starts a process of the app even when its domain
/// is the part that fails. That app runs the queue polling workers, and while no device reports
/// this probe is what keeps one of its processes up.
/// </para>
/// <para>
/// A run that got the answer of the health route asks once more, with a second certificate as
/// bytes in the header the platform uses to hand the handshake certificate to the backend, and
/// reports under <see cref="CertificateTestName"/> which one the backend was handed. That request
/// is one of its own, so the availability result never depends on what the platform does with
/// such a header.
/// </para>
/// <para>
/// The System Health card asks single addresses through <see cref="AskAsync"/>: the same request
/// and the same test of an answer, without a result of either kind.
/// </para>
/// </summary>
public sealed class DeviceApiAvailabilityProbe
{
    /// <summary>Name of the HttpClient whose handler presents the client certificate.</summary>
    internal const string HttpClientName = "device-api-availability";

    /// <summary>
    /// Name of the availability results, in line with the platform's tests of the other apps. Alert
    /// rules in the operator tooling filter on it: a rename silences them.
    /// </summary>
    internal const string TestName = "device-api-autopilotmonitor-availability";

    /// <summary>
    /// Name of the results of the certificate check, next to <see cref="TestName"/>, and like it the
    /// filter of alert rules in the operator tooling.
    /// </summary>
    internal const string CertificateTestName = "device-api-autopilotmonitor-client-certificate";

    /// <summary>
    /// How long one address may take. A warm answer takes about 0.1s and the start of a process
    /// 3..5s, so the budget covers a cold start.
    /// </summary>
    internal const int TimeoutSeconds = 10;

    /// <summary>
    /// What one address answered. <see cref="FromBackend"/>: the answer carries the echo of the
    /// request's correlation id. The backend writes it on every response; a page of the platform
    /// (certificate missing, app stopped) never carries it.
    /// </summary>
    internal sealed record Answer(string Host, int? Status, bool FromBackend, long ElapsedMs, string? Failure)
    {
        /// <summary>
        /// The backend behind this address runs: it served the health route, or refused it by the
        /// route's rate limit, which is an answer of a running host as well.
        /// </summary>
        public bool Reachable => FromBackend && Status is 200 or 429;

        /// <summary>The answer in words, for the failure message.</summary>
        public string Describe() => Reachable ? "the backend answered" : DescribeStatus();

        /// <summary>Status or failure in words, whatever the answer means to its reader.</summary>
        public string DescribeStatus() => this switch
        {
            { Status: null, Failure: TimeoutFailure } => "no answer in time",
            { Status: null } => $"connection failed ({Failure})",
            { FromBackend: true } => $"HTTP {Status} from the backend",
            _ => $"HTTP {Status}, not from the backend",
        };

        /// <summary>
        /// The build the backend named in its health body. Null when the answer carries none:
        /// not from the backend, another status than 200, or a body without a version.
        /// </summary>
        public HealthCheckResponse? Build { get; init; }

        /// <summary>
        /// SHA-256 thumbprint of the certificate the backend says it was handed for this request.
        /// Null when the answer names none: not from the backend, or from an app that serves
        /// routes without a client certificate.
        /// </summary>
        public string? HandedCertificateSha256 { get; init; }
    }

    /// <summary>Which certificate the backend was handed for a request of the probe.</summary>
    internal enum HandedCertificate
    {
        /// <summary>The one the connection presented.</summary>
        Connection,

        /// <summary>The one a request header carried: the platform let a caller's copy through.</summary>
        Header,

        /// <summary>The backend named none.</summary>
        None,

        /// <summary>One that is neither.</summary>
        Other,
    }

    /// <summary>
    /// What the request with a certificate in a header found. <see cref="Handed"/> is null when
    /// it got no answer of the health route, so there was nothing to compare.
    /// <see cref="WithoutHeader"/> is what the run's first request was handed.
    /// </summary>
    internal sealed record CertificateCheck(Answer Answer, HandedCertificate? Handed, HandedCertificate WithoutHeader, string? FailureMessage)
    {
        public bool Passed => Handed == HandedCertificate.Connection;
    }

    /// <summary>
    /// One run: the address devices use, and the platform name when the first one did not reach
    /// the backend. <see cref="FailureMessage"/> holds both answers of a failed run.
    /// </summary>
    internal sealed record Result(Answer Domain, Answer? PlatformName, string? FailureMessage)
    {
        public bool Success => Domain.Reachable;

        /// <summary>The certificate check of this run. Null when the run did not get to it.</summary>
        public CertificateCheck? Certificate { get; init; }
    }

    internal const string TimeoutFailure = "Timeout";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TelemetryClient _telemetry;
    private readonly ILogger<DeviceApiAvailabilityProbe> _logger;

    public DeviceApiAvailabilityProbe(
        IHttpClientFactory httpClientFactory,
        TelemetryClient telemetry,
        ILogger<DeviceApiAvailabilityProbe> logger)
    {
        _httpClientFactory = httpClientFactory;
        _telemetry = telemetry;
        _logger = logger;
    }

    /// <summary>Where the result says it was measured from: the app that asked.</summary>
    internal string RunLocation { get; init; } = Environment.GetEnvironmentVariable("WEBSITE_SITE_NAME") ?? "unknown";

    /// <summary>How long one address may take (<see cref="TimeoutSeconds"/>).</summary>
    internal TimeSpan Budget { get; init; } = TimeSpan.FromSeconds(TimeoutSeconds);

    private readonly DeviceProbeCertificates? _certificates;

    /// <summary>
    /// The certificates the check compares with: the pair of this process, whose first one the
    /// handler of the probe's client presents. A test sets its own.
    /// </summary>
    internal DeviceProbeCertificates Certificates
    {
        get => _certificates ?? DeviceProbeCertificates.OfThisProcess;
        init => _certificates = value;
    }

    /// <summary>
    /// Asks, reports the availability result, checks the handed-over certificate when the health
    /// route answered, and returns both. A failure is logged.
    /// </summary>
    internal async Task<Result> RunAsync(CancellationToken ct)
    {
        var startedUtc = DateTimeOffset.UtcNow;
        var domain = await AskAsync(Constants.DeviceApiBaseUrl, ct).ConfigureAwait(false);
        Answer? platformName = null;
        string? failure = null;
        if (!domain.Reachable)
        {
            platformName = await AskAsync(Constants.DeviceApiPlatformBaseUrl, ct).ConfigureAwait(false);
            failure = $"{domain.Host}: {domain.Describe()}. Asked right after under its platform name ({platformName.Host}): {platformName.Describe()}.";
        }
        var result = new Result(domain, platformName, failure);

        var availability = new AvailabilityTelemetry
        {
            Name = TestName,
            RunLocation = RunLocation,
            Timestamp = startedUtc,
            Duration = TimeSpan.FromMilliseconds(domain.ElapsedMs),
            Success = result.Success,
            Message = result.FailureMessage,
        };
        availability.Properties["host"] = domain.Host;
        availability.Properties["status"] = domain.Status?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        availability.Properties["failure"] = domain.Failure ?? string.Empty;
        if (platformName != null)
            availability.Properties["platformNameReachable"] = platformName.Reachable ? "true" : "false";
        // Availability results are not subject to the worker's adaptive sampling: every run arrives.
        _telemetry.TrackAvailability(availability);

        if (!result.Success)
            _logger.LogWarning("Device API availability probe failed. {Failure}", result.FailureMessage);

        // Only the health route names a certificate: a refusal by its rate limit proves a running
        // host and says nothing about the certificate that request was handed.
        if (domain is not { FromBackend: true, Status: 200 })
            return result;

        return result with { Certificate = await CheckCertificateAsync(Constants.DeviceApiBaseUrl, domain, ct).ConfigureAwait(false) };
    }

    /// <summary>
    /// Asks the address once more, its connection presenting the probe's certificate and the
    /// platform's header carrying the bytes of a second one, and reports which of them the
    /// backend was handed. Every certificate route rests on the answer: a platform that let the
    /// header through would let a caller name a certificate without holding its key.
    /// </summary>
    private async Task<CertificateCheck> CheckCertificateAsync(string baseUrl, Answer withoutHeader, CancellationToken ct)
    {
        var startedUtc = DateTimeOffset.UtcNow;
        var certificates = Certificates;
        var answer = await SendAsync(baseUrl, certificates.HeaderValue, ct).ConfigureAwait(false);

        HandedCertificate? handed = answer is { FromBackend: true, Status: 200 }
            ? Classify(answer.HandedCertificateSha256, certificates)
            : null;
        var handedWithoutHeader = Classify(withoutHeader.HandedCertificateSha256, certificates);
        var check = new CertificateCheck(
            answer,
            handed,
            handedWithoutHeader,
            handed == HandedCertificate.Connection ? null : DescribeCheckFailure(answer, handed, handedWithoutHeader));

        var availability = new AvailabilityTelemetry
        {
            Name = CertificateTestName,
            RunLocation = RunLocation,
            Timestamp = startedUtc,
            Duration = TimeSpan.FromMilliseconds(answer.ElapsedMs),
            Success = check.Passed,
            Message = check.FailureMessage,
        };
        availability.Properties["host"] = answer.Host;
        availability.Properties["handed"] = handed is null ? NotAnswered : NameOf(handed.Value);
        availability.Properties["withoutHeader"] = NameOf(handedWithoutHeader);
        availability.Properties["status"] = answer.Status?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        availability.Properties["failure"] = answer.Failure ?? string.Empty;
        _telemetry.TrackAvailability(availability);

        if (handed == HandedCertificate.Header)
            _logger.LogError("Device API certificate check failed. {Failure}", check.FailureMessage);
        else if (!check.Passed)
            _logger.LogWarning("Device API certificate check failed. {Failure}", check.FailureMessage);

        return check;
    }

    /// <summary>Value of the result's <c>handed</c> property when there was no answer to compare.</summary>
    internal const string NotAnswered = "not_answered";

    private static HandedCertificate Classify(string? sha256, DeviceProbeCertificates certificates)
    {
        if (string.IsNullOrEmpty(sha256))
            return HandedCertificate.None;
        if (string.Equals(sha256, certificates.ConnectionSha256, StringComparison.OrdinalIgnoreCase))
            return HandedCertificate.Connection;
        return string.Equals(sha256, certificates.HeaderSha256, StringComparison.OrdinalIgnoreCase)
            ? HandedCertificate.Header
            : HandedCertificate.Other;
    }

    /// <summary>
    /// Stable lower-case name for the properties of the result. The alert on a certificate that a
    /// request header carried filters on <c>handed</c> being <c>header</c>.
    /// </summary>
    private static string NameOf(HandedCertificate handed) => handed switch
    {
        HandedCertificate.Connection => "connection",
        HandedCertificate.Header => "header",
        HandedCertificate.None => "none",
        HandedCertificate.Other => "other",
        _ => throw new ArgumentOutOfRangeException(nameof(handed), handed, null),
    };

    private static string DescribeCheckFailure(Answer answer, HandedCertificate? handed, HandedCertificate withoutHeader)
    {
        var found = handed switch
        {
            HandedCertificate.Header =>
                "the backend was handed the certificate a request header carried, not the certificate of the connection",
            HandedCertificate.Other =>
                "the backend was handed a certificate that is neither the one of the connection nor the one a request header carried",
            HandedCertificate.None =>
                "the backend named no certificate for a request that carried one in a header",
            _ => $"the request that carried a certificate in a header got no answer to compare ({answer.DescribeStatus()})",
        };
        var plain = withoutHeader switch
        {
            HandedCertificate.Connection => "the certificate of the connection",
            HandedCertificate.Header => "the certificate the other request carried in a header",
            HandedCertificate.None => "no certificate",
            _ => "another certificate",
        };
        return $"{answer.Host}: {found}. Without that header it was handed {plain}.";
    }

    /// <summary>
    /// Asks one address once. Everything but a cancellation through <paramref name="ct"/> comes
    /// back as an answer; a connection that fails is logged as a warning.
    /// </summary>
    internal Task<Answer> AskAsync(string baseUrl, CancellationToken ct) => SendAsync(baseUrl, certificateInHeader: null, ct);

    private async Task<Answer> SendAsync(string baseUrl, string? certificateInHeader, CancellationToken ct)
    {
        var host = new Uri(baseUrl).Host;
        var correlationId = Guid.NewGuid().ToString("N");
        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/health");
            request.Headers.Add(CorrelationIdMiddleware.HeaderName, correlationId);
            // A connection of its own for every probe: name resolution, the certificate of the
            // address and the handshake with the client certificate are part of what is checked.
            request.Headers.ConnectionClose = true;
            // Add, not TryAdd: a header that was not taken would leave a request the check passes.
            if (certificateInHeader != null)
                request.Headers.Add(HandshakeCertificate.HeaderName, certificateInHeader);

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(Budget);
            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, budget.Token).ConfigureAwait(false);

            var fromBackend = response.Headers.TryGetValues(CorrelationIdMiddleware.HeaderName, out var echo)
                && echo.Contains(correlationId, StringComparer.Ordinal);
            var answer = new Answer(host, (int)response.StatusCode, fromBackend, stopwatch.ElapsedMilliseconds, Failure: null)
            {
                HandedCertificateSha256 = fromBackend && response.Headers.TryGetValues(HandshakeCertificate.Sha256ResponseHeader, out var named)
                    ? named.FirstOrDefault()
                    : null,
            };
            return fromBackend && response.StatusCode == System.Net.HttpStatusCode.OK
                ? answer with { Build = await ReadBuildAsync(response).ConfigureAwait(false) }
                : answer;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new Answer(host, Status: null, FromBackend: false, stopwatch.ElapsedMilliseconds, TimeoutFailure);
        }
        catch (HttpRequestException ex)
        {
            // The result carries the class of the failure (name resolution, TLS, connect); what the
            // exception says beyond that, such as why a certificate was refused, goes to the log.
            _logger.LogWarning(ex, "Device API availability probe: the connection to {Host} failed ({Error})", host, ex.HttpRequestError);
            return new Answer(host, Status: null, FromBackend: false, stopwatch.ElapsedMilliseconds, ex.HttpRequestError.ToString());
        }
    }

    /// <summary>
    /// Best-effort read of the build in a health body. A missing or malformed body is no failure:
    /// the answer already proved that the backend runs. The body is buffered by then, so the read
    /// takes no token and cannot turn an answer into a timeout.
    /// </summary>
    private async Task<HealthCheckResponse?> ReadBuildAsync(HttpResponseMessage response)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            var build = JsonSerializer.Deserialize<HealthCheckResponse>(body, HealthBodyJson);
            return string.IsNullOrWhiteSpace(build?.Version) ? null : build;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not parse the device API health body");
            return null;
        }
    }

    private static readonly JsonSerializerOptions HealthBodyJson = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// The handler of the probe's HttpClient. It presents the first certificate of this process's
    /// pair (<see cref="DeviceProbeCertificates"/>), the one the certificate check expects the
    /// backend to be handed.
    /// </summary>
    internal static HttpMessageHandler CreateHandler()
    {
        var handler = new HttpClientHandler
        {
            ClientCertificateOptions = ClientCertificateOption.Manual,
            // A redirect is an answer that did not come from the backend, not a place to follow.
            AllowAutoRedirect = false,
        };
        handler.ClientCertificates.Add(DeviceProbeCertificates.OfThisProcess.Connection);
        return handler;
    }

    internal static X509Certificate2 CreateThrowawayCertificate(DateTimeOffset now)
    {
        var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=availability-probe", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        // Backdated a little: a clock that runs behind must not see a certificate from the future.
        // Valid for longer than any process lives, so it never expires in the hands of one.
        return request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));
    }
}

/// <summary>
/// The certificates of the availability probe. Self-signed, made once per process, never stored,
/// trusted by nothing: the one its connections present, and a second one that only ever travels
/// as bytes in a request header.
/// </summary>
internal sealed class DeviceProbeCertificates
{
    private static readonly Lazy<DeviceProbeCertificates> ThisProcess = new(() => Create(DateTimeOffset.UtcNow));

    /// <summary>The pair of this process.</summary>
    internal static DeviceProbeCertificates OfThisProcess => ThisProcess.Value;

    private DeviceProbeCertificates(X509Certificate2 connection, X509Certificate2 inHeader)
    {
        Connection = connection;
        ConnectionSha256 = connection.GetCertHashString(HashAlgorithmName.SHA256);
        HeaderValue = Convert.ToBase64String(inHeader.RawData);
        HeaderSha256 = inHeader.GetCertHashString(HashAlgorithmName.SHA256);
    }

    /// <summary>What the probe's connections present, with its key.</summary>
    internal X509Certificate2 Connection { get; }

    internal string ConnectionSha256 { get; }

    /// <summary>The second certificate the way the platform's header carries one: Base64 of its DER bytes.</summary>
    internal string HeaderValue { get; }

    internal string HeaderSha256 { get; }

    internal static DeviceProbeCertificates Create(DateTimeOffset now)
    {
        // Only the bytes of the second one are ever used, so its key is of the kind that takes
        // no time to make.
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=availability-probe-header", key, HashAlgorithmName.SHA256);
        using var inHeader = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));
        return new DeviceProbeCertificates(DeviceApiAvailabilityProbe.CreateThrowawayCertificate(now), inHeader);
    }
}
