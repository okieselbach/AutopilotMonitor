using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AutopilotMonitor.Functions.Middleware;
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
/// The System Health card asks single addresses through <see cref="AskAsync"/>: the same request
/// and the same test of an answer, without the availability result.
/// </para>
/// </summary>
public sealed class DeviceApiAvailabilityProbe
{
    /// <summary>Name of the HttpClient whose handler presents the client certificate.</summary>
    internal const string HttpClientName = "device-api-availability";

    /// <summary>Name of the availability results, in line with the platform's tests of the other apps.</summary>
    internal const string TestName = "device-api-autopilotmonitor-availability";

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
        public string Describe() => this switch
        {
            { Reachable: true } => "the backend answered",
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
    }

    /// <summary>
    /// One run: the address devices use, and the platform name when the first one did not reach
    /// the backend. <see cref="FailureMessage"/> holds both answers of a failed run.
    /// </summary>
    internal sealed record Result(Answer Domain, Answer? PlatformName, string? FailureMessage)
    {
        public bool Success => Domain.Reachable;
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

    /// <summary>Asks, reports the availability result and returns it. A failure is logged as a warning.</summary>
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

        return result;
    }

    /// <summary>
    /// Asks one address once. Everything but a cancellation through <paramref name="ct"/> comes
    /// back as an answer; a connection that fails is logged as a warning.
    /// </summary>
    internal async Task<Answer> AskAsync(string baseUrl, CancellationToken ct)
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

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(Budget);
            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, budget.Token).ConfigureAwait(false);

            var fromBackend = response.Headers.TryGetValues(CorrelationIdMiddleware.HeaderName, out var echo)
                && echo.Contains(correlationId, StringComparer.Ordinal);
            var answer = new Answer(host, (int)response.StatusCode, fromBackend, stopwatch.ElapsedMilliseconds, Failure: null);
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
    /// The handler of the probe's HttpClient. Its client certificate exists only in this process:
    /// self-signed, never stored, trusted by nothing. Registered with an unlimited handler
    /// lifetime, so the key is made once per process.
    /// </summary>
    internal static HttpMessageHandler CreateHandler()
    {
        var handler = new HttpClientHandler
        {
            ClientCertificateOptions = ClientCertificateOption.Manual,
            // A redirect is an answer that did not come from the backend, not a place to follow.
            AllowAutoRedirect = false,
        };
        handler.ClientCertificates.Add(CreateThrowawayCertificate(DateTimeOffset.UtcNow));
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
