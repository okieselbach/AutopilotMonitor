using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Telemetry.DeviceInfo;
using AutopilotMonitor.Agent.V2.Core.Transport;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using Newtonsoft.Json;

namespace AutopilotMonitor.Agent.V2.Core.Monitoring.Transport
{
    /// <summary>
    /// Sends pre-auth distress signals to the backend when the authenticated error channel
    /// is unreachable (cert missing, hardware blocked, device not registered, etc.).
    ///
    /// Uses its own plain HttpClient (no client certificate, no BackendApiClient dependency)
    /// so it works even when BackendApiClient cannot be constructed.
    ///
    /// A report is tried at each of its addresses in order until the backend takes it. Nothing
    /// is remembered between reports: a session sends at most <see cref="MaxReportsPerSession"/>.
    ///
    /// Anti-flood guarantees (per session):
    ///   - Same error key (ErrorType + HTTP status code) is only ever sent once per session
    ///   - At most <see cref="MaxReportsPerSession"/> distress reports total per session
    ///   - At most one report every <see cref="MinIntervalMinutes"/> minutes
    ///
    /// A failure in this reporter is silently swallowed — it must never cascade into the main loop.
    /// </summary>
    public class DistressReporter : IDisposable
    {
        private const int MaxReportsPerSession = 3;
        private const int MinIntervalMinutes = 30;

        private readonly HttpClient _httpClient;
        private readonly string[] _distressUrls;
        private readonly string _tenantId;
        private readonly string _manufacturer;
        private readonly string _model;
        private readonly string _serialNumber;
        private readonly string _agentVersion;
        private readonly AgentLogger _logger;

        /// <summary>Where a report is tried, in order.</summary>
        internal IReadOnlyList<string> DistressUrls => _distressUrls;

        /// <summary>How long one address gets to take a report.</summary>
        internal TimeSpan AddressTimeLimit { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// The longest a report can be on its way: every address may use its whole time limit. A
        /// caller that ends the process waits this long for a report it dispatched.
        /// </summary>
        public TimeSpan MaxSendDuration => TimeSpan.FromTicks(AddressTimeLimit.Ticks * _distressUrls.Length);

        // Cert context captured once at construction. Used to enrich every outgoing distress
        // report with the agent's view of the client cert (UNVERIFIED on the backend; corroborates
        // / contradicts the server-side cert chain it actually saw). All-null when the agent
        // started without a client cert — that itself is the diagnostic signal.
        private readonly DistressCertSourceState _capturedCertState;
        private readonly string _capturedCertThumbprint;
        private readonly string _capturedCertSubject;
        private readonly string _capturedCertIssuer;
        private readonly DateTime? _capturedCertNotBefore;
        private readonly DateTime? _capturedCertNotAfter;

        private readonly HashSet<string> _reportedKeys = new HashSet<string>();
        private readonly object _antiFloodLock = new object();
        private DateTime? _lastReportTime;
        private int _reportCount;

        // Local W365 marker verdict, captured once at construction (same UNVERIFIED contract
        // as the hardware fields). Optional ctor arg so test fakes stay source-compatible.
        private readonly bool _isCloudPc;

        /// <param name="fallbackBaseUrl">The address tried when <paramref name="baseUrl"/> did not take a report; null = there is none.</param>
        /// <param name="httpMessageHandler">Test seam for the HTTP stack; null = the real one.</param>
        public DistressReporter(
            string baseUrl,
            string tenantId,
            string manufacturer,
            string model,
            string serialNumber,
            string agentVersion,
            AgentLogger logger,
            X509Certificate2 clientCertificate = null,
            bool isCloudPc = false,
            string fallbackBaseUrl = null,
            HttpMessageHandler httpMessageHandler = null)
        {
            _tenantId = tenantId;
            _manufacturer = manufacturer;
            _model = model;
            _serialNumber = serialNumber;
            _agentVersion = agentVersion;
            _logger = logger;
            _isCloudPc = isCloudPc;

            // Capture cert context. Each field is independently nullable so the backend can tell
            // "agent had no cert at all" (NoCertInStore + all-null fields) from "agent had a cert
            // but the backend rejected it" (Found + populated fields).
            if (clientCertificate != null)
            {
                _capturedCertThumbprint = clientCertificate.Thumbprint;
                _capturedCertSubject = clientCertificate.Subject;
                _capturedCertIssuer = clientCertificate.Issuer;
                _capturedCertNotBefore = clientCertificate.NotBefore.ToUniversalTime();
                _capturedCertNotAfter = clientCertificate.NotAfter.ToUniversalTime();

                var now = DateTime.UtcNow;
                if (now > _capturedCertNotAfter || now < _capturedCertNotBefore)
                    _capturedCertState = DistressCertSourceState.FoundExpired;
                else if (!clientCertificate.HasPrivateKey)
                    _capturedCertState = DistressCertSourceState.FoundMissingPrivateKey;
                else
                    _capturedCertState = DistressCertSourceState.Found;
            }
            else
            {
                _capturedCertState = DistressCertSourceState.NoCertInStore;
            }

            var first = DistressUrlAt(baseUrl ?? Constants.ApiBaseUrl);
            _distressUrls = fallbackBaseUrl == null
                ? new[] { first }
                : new[] { first, DistressUrlAt(fallbackBaseUrl) };

            // Plain HttpClient — no client cert, no mTLS.
            // Deliberately isolated from BackendApiClient.
            _httpClient = httpMessageHandler == null ? new HttpClient() : new HttpClient(httpMessageHandler);

            var ua = string.IsNullOrEmpty(agentVersion)
                ? "AutopilotMonitor.Agent"
                : $"AutopilotMonitor.Agent/{agentVersion}";
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(ua);
        }

        /// <summary>
        /// Attempts to send a distress report. Callers usually fire and forget
        /// (<c>_ = reporter.TrySendAsync(...)</c>); one that exits right after awaits it — the send
        /// is bounded by <see cref="MaxSendDuration"/>.
        ///
        /// All anti-flood checks are applied synchronously before the async HTTP call,
        /// so repeated calls are cheap when suppressed. Every report carries the OS build and a
        /// <see cref="DistressDeviceContext"/> — <paramref name="detail"/>'s, sampled when the
        /// failure was observed, or one sampled at send time; the TPM version comes only with the
        /// TPM-PSS report.
        /// </summary>
        public virtual async Task TrySendAsync(
            DistressErrorType errorType,
            string message,
            int? httpStatusCode = null,
            DistressDetail detail = null)
        {
            var key = $"{errorType}:{httpStatusCode}";
            int currentReportCount;

            lock (_antiFloodLock)
            {
                if (_reportCount >= MaxReportsPerSession)
                {
                    _logger?.Debug($"[DistressChannel] Suppressed ({_reportCount}/{MaxReportsPerSession} reports used): {key}");
                    return;
                }

                if (_reportedKeys.Contains(key))
                {
                    _logger?.Debug($"[DistressChannel] Suppressed (already reported): {key}");
                    return;
                }

                if (_lastReportTime != null &&
                    (DateTime.UtcNow - _lastReportTime.Value).TotalMinutes < MinIntervalMinutes)
                {
                    _logger?.Debug($"[DistressChannel] Suppressed (cooldown active, last report at {_lastReportTime.Value:HH:mm:ss}): {key}");
                    return;
                }

                _reportedKeys.Add(key);
                _reportCount++;
                _lastReportTime = DateTime.UtcNow;
                currentReportCount = _reportCount;
            }

            var statusText = httpStatusCode.HasValue ? $" HTTP {httpStatusCode}" : string.Empty;
            _logger?.Warning($"[DistressChannel] Sending report {currentReportCount}/{MaxReportsPerSession}: {errorType}{statusText}");

            var report = BuildReport(errorType, message, httpStatusCode, detail);

            foreach (var url in _distressUrls)
            {
                if (await TryDeliverAsync(url, report).ConfigureAwait(false)) return;
            }
        }

        /// <summary>
        /// One address, within <see cref="AddressTimeLimit"/>. False passes the report on to the
        /// next address. Never throws: the distress channel must never cascade a failure into
        /// the caller.
        /// </summary>
        private async Task<bool> TryDeliverAsync(string url, DistressReport report)
        {
            try
            {
                var correlationId = Guid.NewGuid().ToString("N");
                using (var httpRequest = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(SerializeWithinCap(report), Encoding.UTF8, "application/json")
                })
                {
                    // TenantId for the backend's first gate; the correlation id for its echo.
                    httpRequest.Headers.Add("X-Tenant-Id", _tenantId);
                    httpRequest.Headers.Add(ResponseOriginClassifier.CorrelationIdHeader, correlationId);

                    using (var response = await BoundedHttpSend.SendWithinAsync(
                        _httpClient, httpRequest, AddressTimeLimit, abortGrace: TimeSpan.Zero).ConfigureAwait(false))
                    {
                        if (await TookReportAsync(response, correlationId).ConfigureAwait(false)) return true;

                        _logger?.Debug($"[DistressChannel] {url} did not take the report (HTTP {(int)response.StatusCode}).");
                        return false;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.Debug($"[DistressChannel] Failed to send report to {url}: {TransportErrorCodes.DescribeSendFailure(ex)}");
                return false;
            }
        }

        /// <summary>
        /// True when the backend took the report. It answers every report with an empty 200 that
        /// echoes the correlation id of the request. An empty 200 without the echo counts too (a
        /// proxy may drop the header); a 200 without the echo whose body has text, or cannot be
        /// read, is a page that something on the network path served.
        /// </summary>
        private static async Task<bool> TookReportAsync(HttpResponseMessage response, string correlationId)
        {
            if (!response.IsSuccessStatusCode) return false;
            if (ResponseOriginClassifier.EchoesCorrelationId(response, correlationId)) return true;
            if (response.Content == null) return true;

            // Null = the body cannot be read, which is not an empty body.
            var body = await ResponseOriginClassifier.ReadBodyPrefixAsync(response).ConfigureAwait(false);
            return body != null && string.IsNullOrWhiteSpace(body);
        }

        private static string DistressUrlAt(string baseUrl) =>
            $"{baseUrl.TrimEnd('/')}{Constants.ApiEndpoints.ReportDistress}";

        private static string Truncate(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value)) return value;
            return value.Length <= maxLength ? value : value.Substring(0, maxLength);
        }

        /// <summary>
        /// The report as sent: construction-time device and cert context, the send-time OS build,
        /// and the device context of <paramref name="detail"/> (sampled now when it has none).
        /// </summary>
        internal DistressReport BuildReport(DistressErrorType errorType, string message, int? httpStatusCode, DistressDetail detail)
        {
            var context = detail?.Context ?? DistressDeviceContext.Capture();
            return new DistressReport
            {
                TenantId = _tenantId,
                ErrorType = errorType,
                Manufacturer = _manufacturer,
                Model = _model,
                SerialNumber = _serialNumber,
                AgentVersion = _agentVersion,
                HttpStatusCode = httpStatusCode,
                Message = Truncate(message, 256),
                Timestamp = DateTime.UtcNow,
                IsCloudPc = _isCloudPc,
                CertSourceState = _capturedCertState,
                CertThumbprint = _capturedCertThumbprint,
                CertSubject = Truncate(_capturedCertSubject, 96),
                CertIssuer = Truncate(_capturedCertIssuer, 96),
                CertNotBefore = _capturedCertNotBefore,
                CertNotAfter = _capturedCertNotAfter,
                OsBuild = NullIfEmpty(DeviceInfoProvider.GetOsBuild()),
                OobeState = context.OobeState,
                EspPhase = context.EspPhase,
                DeviceBootUtc = context.DeviceBootUtc,
                TpmVersion = Truncate(detail?.TpmVersion, 48),
            };
        }

        private static string NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

        /// <summary>
        /// The report as JSON within <see cref="Constants.DistressReportMaxBytes"/>: the backend drops
        /// a larger body without a word, so an oversized report gives up message characters
        /// (each removed character removes at least one byte).
        /// </summary>
        internal static string SerializeWithinCap(DistressReport report)
        {
            var json = JsonConvert.SerializeObject(report);
            var overflow = Encoding.UTF8.GetByteCount(json) - Constants.DistressReportMaxBytes;
            if (overflow <= 0 || string.IsNullOrEmpty(report.Message))
                return json;

            report.Message = report.Message.Substring(0, Math.Max(0, report.Message.Length - overflow));
            return JsonConvert.SerializeObject(report);
        }

        public void Dispose()
        {
            _httpClient?.Dispose();
        }
    }
}
