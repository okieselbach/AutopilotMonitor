using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Notifications;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Notifications;
using Microsoft.ApplicationInsights;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Ingest
{
    /// <summary>
    /// Pre-auth distress channel: receives error signals from agents that CANNOT use the
    /// authenticated emergency channel (cert missing, hardware blocked, device not registered, etc.).
    ///
    /// Security: NO authentication. Protected by:
    ///   1. Tenant existence check (cheap, cached)
    ///   2. Three-layer rate limiting (per-IP, per-tenant, global circuit breaker)
    ///   3. Strict payload validation (2 KB max, fixed enum, field length and format limits)
    ///   4. Always returns 200 OK (zero information leakage)
    ///
    /// Storage: Application Insights custom event + Azure Table Storage (14-day retention).
    /// </summary>
    public class ReportDistressFunction
    {
        private readonly ILogger<ReportDistressFunction> _logger;
        private readonly TenantConfigurationService _tenantConfigService;
        private readonly DistressRateLimitService _rateLimitService;
        private readonly IDistressReportRepository _repository;
        private readonly TelemetryClient _telemetryClient;
        private readonly HardwareRejectionThrottleService _hardwareThrottle;
        private readonly INotificationDispatchProducer _notificationProducer;
        private readonly IHardwareRejectionNotificationTracker _hardwareBellTracker;
        private readonly TenantNotificationService _tenantNotificationService;

        // Strict limits for the unauthenticated endpoint. The body cap is shared with the agent,
        // which shortens its message to stay within it. Rate-limiting (per-IP + per-tenant +
        // global circuit breaker) remains the primary DoS defense — the size cap is a
        // payload-shape gate, not the throttle.
        internal const int MaxContentLength = Constants.DistressReportMaxBytes;
        internal const int MaxStringField64 = 64;
        internal const int MaxStringField32 = 32;
        internal const int MaxMessageLength = 256;
        internal const int MaxCertDnLength = 96;
        internal const int CertThumbprintLength = 40;
        internal const int MaxOsBuildLength = 32;
        internal const int MaxOobeStateLength = 16;
        internal const int MaxTpmVersionLength = 48;
        internal const int MaxEspPhaseLength = 32;
        internal static readonly TimeSpan MaxDeviceBootAge = TimeSpan.FromDays(30);
        internal static readonly TimeSpan MaxTimestampAge = TimeSpan.FromHours(24);
        internal static readonly TimeSpan MaxTimestampFuture = TimeSpan.FromMinutes(5);

        // Strip control characters (except common whitespace)
        internal static readonly Regex ControlChars = new Regex(@"[\x00-\x08\x0B\x0C\x0E-\x1F]", RegexOptions.Compiled);

        // Simple GUID format check (avoids injection)
        internal static readonly Regex GuidPattern = new Regex(
            @"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$",
            RegexOptions.Compiled);

        // SHA-1 thumbprint: exactly 40 hex chars
        internal static readonly Regex ThumbprintPattern = new Regex(
            @"^[0-9A-Fa-f]{40}$",
            RegexOptions.Compiled);

        // OS build with update revision, e.g. "26200.6899"
        internal static readonly Regex OsBuildPattern = new Regex(
            @"^[0-9]+(\.[0-9]+)*\z",
            RegexOptions.Compiled);

        // OobeStateReader tokens: not_started, in_progress, completed, unknown_<n>, unavailable
        internal static readonly Regex OobeStatePattern = new Regex(
            @"^[a-z0-9_]+\z",
            RegexOptions.Compiled);

        // EspPhaseSnapshot tokens: device_setup, account_setup_failed, esp_done, none, ...
        internal static readonly Regex EspPhasePattern = new Regex(
            @"^[a-z_]+\z",
            RegexOptions.Compiled);

        public ReportDistressFunction(
            ILogger<ReportDistressFunction> logger,
            TenantConfigurationService tenantConfigService,
            DistressRateLimitService rateLimitService,
            IDistressReportRepository repository,
            TelemetryClient telemetryClient,
            HardwareRejectionThrottleService hardwareThrottle,
            INotificationDispatchProducer notificationProducer,
            IHardwareRejectionNotificationTracker hardwareBellTracker,
            TenantNotificationService tenantNotificationService)
        {
            _logger = logger;
            _tenantConfigService = tenantConfigService;
            _rateLimitService = rateLimitService;
            _repository = repository;
            _telemetryClient = telemetryClient;
            _hardwareThrottle = hardwareThrottle;
            _notificationProducer = notificationProducer;
            _hardwareBellTracker = hardwareBellTracker;
            _tenantNotificationService = tenantNotificationService;
        }

        [Function("ReportDistress")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "agent/distress")] HttpRequestData req)
        {
            // All validation failures return 200 OK — zero information leakage.
            try
            {
                // Gate 1: Content-Length — a cheap header filter; Gate 6 counts the bytes actually read
                if (req.Headers.TryGetValues("Content-Length", out var clValues)
                    && long.TryParse(clValues.FirstOrDefault(), out var contentLength)
                    && contentLength > MaxContentLength)
                {
                    return req.CreateResponse(HttpStatusCode.OK);
                }

                // Gate 2: Extract TenantId from header
                var tenantId = req.Headers.Contains("X-Tenant-Id")
                    ? req.Headers.GetValues("X-Tenant-Id").FirstOrDefault()
                    : null;

                if (string.IsNullOrEmpty(tenantId))
                    return req.CreateResponse(HttpStatusCode.OK);

                // Gate 3: GUID format validation (prevents injection)
                if (!GuidPattern.IsMatch(tenantId))
                    return req.CreateResponse(HttpStatusCode.OK);

                // Gate 4: Rate limiting (IP + tenant + global circuit breaker).
                // One extraction serves both the bucket key and the stored forensic
                // SourceIp: rightmost X-Forwarded-For hop (host-appended, never the
                // caller-controlled leftmost), with X-Azure-ClientIP honored only behind
                // a verified Front Door FDID — direct callers cannot spoof either value.
                var clientIp = ClientIpExtractor.GetRateLimitClientIp(req);
                var rateLimitResult = _rateLimitService.Check(clientIp, tenantId);
                if (!rateLimitResult.IsAllowed)
                    return req.CreateResponse(HttpStatusCode.OK);

                // Gate 5: Tenant existence check (cached — cheap O(1) lookup). The config also decides
                // the effective error type below.
                var (tenantConfig, exists) = await _tenantConfigService.TryGetConfigurationAsync(tenantId);
                if (!exists)
                    return req.CreateResponse(HttpStatusCode.OK);

                // Gate 6: Parse and validate body
                DistressReport? report;
                try
                {
                    using var body = await req.ReadCappedAsync(MaxContentLength);
                    if (body == null)
                        return req.CreateResponse(HttpStatusCode.OK);

                    report = await JsonSerializer.DeserializeAsync<DistressReport>(
                        body,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                }
                catch
                {
                    return req.CreateResponse(HttpStatusCode.OK);
                }

                if (report == null)
                    return req.CreateResponse(HttpStatusCode.OK);

                // Validate enum (reject unknown values and the ones only this endpoint assigns)
                if (!IsAgentReportable(report.ErrorType))
                    return req.CreateResponse(HttpStatusCode.OK);

                // Validate timestamp (reject stale/future)
                if (!IsDistressTimestampValid(report.Timestamp, DateTime.UtcNow))
                    return req.CreateResponse(HttpStatusCode.OK);

                // Sanitize strings
                var manufacturer = Sanitize(report.Manufacturer, MaxStringField64);
                var model = Sanitize(report.Model, MaxStringField64);
                var serialNumber = Sanitize(report.SerialNumber, MaxStringField64);
                var agentVersion = Sanitize(report.AgentVersion, MaxStringField32);
                var message = Sanitize(report.Message, MaxMessageLength);

                // V2 cert-context (optional, all UNVERIFIED).
                // - CertSourceState: enum validated with IsDefined; unknown values are dropped to null
                //   so we never persist arbitrary integers.
                // - CertThumbprint: strict hex pattern (exactly 40 chars); anything else dropped.
                // - CertSubject/CertIssuer: sanitized + hard-capped to MaxCertDnLength.
                // - CertNotBefore/After: same past/future bounds as the report Timestamp; out-of-range
                //   values are dropped (prevents DateTime.MinValue/Epoch nonsense entering storage).
                string? certSourceState = null;
                if (report.CertSourceState.HasValue
                    && Enum.IsDefined(typeof(DistressCertSourceState), report.CertSourceState.Value)
                    && report.CertSourceState.Value != DistressCertSourceState.Unknown)
                {
                    certSourceState = report.CertSourceState.Value.ToString();
                }

                string? certThumbprint = null;
                if (!string.IsNullOrEmpty(report.CertThumbprint)
                    && ThumbprintPattern.IsMatch(report.CertThumbprint))
                {
                    certThumbprint = report.CertThumbprint.ToUpperInvariant();
                }

                var certSubject = Sanitize(report.CertSubject, MaxCertDnLength);
                var certIssuer = Sanitize(report.CertIssuer, MaxCertDnLength);
                var certNotBefore = SanitizeCertDate(report.CertNotBefore, DateTime.UtcNow);
                var certNotAfter = SanitizeCertDate(report.CertNotAfter, DateTime.UtcNow);

                // Device context: a value off its format is dropped, never truncated — a cut-off
                // build number would be a wrong one.
                var osBuild = SanitizeToken(report.OsBuild, MaxOsBuildLength, OsBuildPattern);
                var oobeState = SanitizeToken(report.OobeState, MaxOobeStateLength, OobeStatePattern);
                var tpmVersion = Sanitize(report.TpmVersion, MaxTpmVersionLength);
                var espPhase = SanitizeToken(report.EspPhase, MaxEspPhaseLength, EspPhasePattern);
                var deviceBootUtc = SanitizeDeviceBoot(report.DeviceBootUtc, report.Timestamp);

                var errorType = ResolveErrorType(
                    report.ErrorType, report.HttpStatusCode, manufacturer, model, report.CertSourceState, tenantConfig);

                // Persist to Table Storage
                var entry = new DistressReportEntry
                {
                    TenantId        = tenantId,
                    ErrorType       = errorType.ToString(),
                    Manufacturer    = manufacturer,
                    Model           = model,
                    SerialNumber    = serialNumber,
                    AgentVersion    = agentVersion,
                    HttpStatusCode  = report.HttpStatusCode,
                    Message         = message,
                    AgentTimestamp  = report.Timestamp,
                    IngestedAt      = DateTime.UtcNow,
                    SourceIp        = clientIp,
                    IsCloudPc       = report.IsCloudPc,
                    CertSourceState = certSourceState,
                    CertThumbprint  = certThumbprint,
                    CertSubject     = certSubject,
                    CertIssuer      = certIssuer,
                    CertNotBefore   = certNotBefore,
                    CertNotAfter    = certNotAfter,
                    OsBuild         = osBuild,
                    OobeState       = oobeState,
                    TpmVersion      = tpmVersion,
                    EspPhase        = espPhase,
                    DeviceBootUtc   = deviceBootUtc,
                };

                await _repository.SaveDistressReportAsync(tenantId, entry);

                // Notify tenant channels for hardware whitelist rejections (opt-in). Durable via
                // the notification-dispatch queue — a fire-and-forget send after the response was
                // not counted as open work by the host and could be dropped on scale-in.
                if (errorType == DistressErrorType.HardwareNotAllowed
                    && _hardwareThrottle.ShouldNotify(tenantId, manufacturer, model))
                {
                    try
                    {
                        var hwChannels = tenantConfig.GetNotificationChannels()
                            .Where(c => c.Enabled && c.NotifyOnHardwareRejection)
                            .ToList();
                        if (hwChannels.Count > 0)
                        {
                            var alert = NotificationAlertBuilder.BuildHardwareRejectedAlert(manufacturer, model, serialNumber);
                            await _notificationProducer.EnqueueAsync(new NotificationDispatchEnvelope
                            {
                                TenantId = tenantId,
                                ChannelIds = hwChannels.Select(c => c.Id).ToList(),
                                Alert = alert,
                                EnqueuedAt = DateTime.UtcNow,
                            });
                        }
                    }
                    catch (Exception notifyEx)
                    {
                        _logger.LogWarning(notifyEx, "HardwareRejected webhook notification failed for tenant {TenantId}", tenantId);
                    }
                }

                // In-app bell notification on first-ever hardware rejection per (tenant, manufacturer, model).
                // Lifetime dedup via tracker table — independent of the webhook 24h in-memory throttle so
                // tenant admins see a one-shot persistent notification even if the webhook is not configured.
                if (errorType == DistressErrorType.HardwareNotAllowed
                    && !string.IsNullOrEmpty(manufacturer) && !string.IsNullOrEmpty(model))
                {
                    try
                    {
                        var isFirst = await _hardwareBellTracker
                            .TryRegisterFirstNotificationAsync(tenantId, manufacturer, model);
                        if (isFirst)
                        {
                            await _tenantNotificationService.CreateNotificationAsync(
                                tenantId,
                                type: "hardware_rejection",
                                title: "New rejected hardware model",
                                message: $"{manufacturer} {model} was rejected by the hardware whitelist.",
                                href: Constants.PortalHardwareWhitelistPath);
                        }
                    }
                    catch (Exception bellEx)
                    {
                        _logger.LogWarning(bellEx, "HardwareRejected bell notification failed for tenant {TenantId}", tenantId);
                    }
                }

                // In-app bell notification on the first TPM-PSS report per (tenant, serial), right
                // away: a device that never connects needs it, and whether one connected later is
                // shown in the tenant insights panel (the bell row has no serial to resolve by).
                // No webhook — volume is tiny and the remediation is not time-critical. Reports
                // without a serial number cannot be deduped and fire no bell; they still appear
                // in the panel.
                if (errorType == DistressErrorType.TpmPssUnsupported
                    && !string.IsNullOrEmpty(serialNumber))
                {
                    try
                    {
                        var isFirst = await _hardwareBellTracker
                            .TryRegisterFirstTpmPssNotificationAsync(tenantId, serialNumber);
                        if (isFirst)
                        {
                            await _tenantNotificationService.CreateNotificationAsync(
                                tenantId,
                                type: "tpm_pss_unsupported",
                                title: "Device with incompatible TPM detected",
                                message: BuildTpmPssBellMessage(serialNumber, manufacturer, model),
                                href: Constants.PortalHardwareWhitelistPath);
                        }
                    }
                    catch (Exception bellEx)
                    {
                        _logger.LogWarning(bellEx, "TpmPssUnsupported bell notification failed for tenant {TenantId}", tenantId);
                    }
                }

                // In-app bell when a device reports TLS inspection: at most one per tenant until the
                // tracker's retention cleanup re-arms it. The text is ours alone: the issuer arrives
                // unauthenticated and shows only in the tenant's list, marked unverified.
                if (ReportsTlsInspection(errorType, message))
                {
                    try
                    {
                        if (await _hardwareBellTracker.TryRegisterFirstTlsInspectionNotificationAsync(tenantId))
                        {
                            await _tenantNotificationService.CreateNotificationAsync(
                                tenantId,
                                type: "tls_inspection",
                                title: TlsInspectionBellTitle,
                                message: TlsInspectionBellMessage,
                                href: Constants.PortalTlsInspectionPath);
                        }
                    }
                    catch (Exception bellEx)
                    {
                        _logger.LogWarning(bellEx, "TlsInspection bell notification failed for tenant {TenantId}", tenantId);
                    }
                }

                // Structured log (Warning, not Critical — data is unverified)
                _logger.LogWarning(
                    "AgentDistress [{ErrorType}] reported={ReportedErrorType} tenant={TenantId} mfr={Manufacturer} model={Model} sn={SerialNumber} cloudPc={IsCloudPc} http={HttpStatusCode} ver={AgentVersion} os={OsBuild} esp={EspPhase} oobe={OobeState} boot={DeviceBootUtc} tpm={TpmVersion} certState={CertSourceState} thumbprint={CertThumbprint}: {Message}",
                    errorType, report.ErrorType, tenantId, manufacturer, model, serialNumber, report.IsCloudPc,
                    report.HttpStatusCode, agentVersion, osBuild ?? "n/a", espPhase ?? "n/a", oobeState ?? "n/a",
                    deviceBootUtc?.ToString("O") ?? "n/a", tpmVersion ?? "n/a",
                    certSourceState ?? "n/a", certThumbprint ?? "n/a", message);

                // Custom event for KQL queries:
                //   customEvents | where name == "AgentDistressReport" | order by timestamp desc
                _telemetryClient.TrackEvent("AgentDistressReport", new Dictionary<string, string>
                {
                    ["TenantId"]        = tenantId,
                    ["ErrorType"]       = errorType.ToString(),
                    ["ReportedErrorType"] = report.ErrorType.ToString(),
                    ["Manufacturer"]    = manufacturer ?? string.Empty,
                    ["Model"]           = model ?? string.Empty,
                    ["SerialNumber"]    = serialNumber ?? string.Empty,
                    ["AgentVersion"]    = agentVersion ?? string.Empty,
                    ["HttpStatusCode"]  = report.HttpStatusCode?.ToString() ?? string.Empty,
                    ["Message"]         = message ?? string.Empty,
                    ["AgentTimestamp"]  = report.Timestamp.ToString("O"),
                    ["SourceIp"]        = clientIp,
                    ["IsCloudPc"]       = report.IsCloudPc.ToString(),
                    ["CertSourceState"] = certSourceState ?? string.Empty,
                    ["CertThumbprint"]  = certThumbprint ?? string.Empty,
                    ["CertSubject"]     = certSubject ?? string.Empty,
                    ["CertIssuer"]      = certIssuer ?? string.Empty,
                    ["CertNotBefore"]   = certNotBefore?.ToString("O") ?? string.Empty,
                    ["CertNotAfter"]    = certNotAfter?.ToString("O") ?? string.Empty,
                    ["OsBuild"]         = osBuild ?? string.Empty,
                    ["OobeState"]       = oobeState ?? string.Empty,
                    ["TpmVersion"]      = tpmVersion ?? string.Empty,
                    ["EspPhase"]        = espPhase ?? string.Empty,
                    ["DeviceBootUtc"]   = deviceBootUtc?.ToString("O") ?? string.Empty,
                });

                return req.CreateResponse(HttpStatusCode.OK);
            }
            catch (Exception ex)
            {
                // Swallow — distress channel must never leak errors
                _logger.LogError(ex, "ReportDistress: Unexpected error");
                return req.CreateResponse(HttpStatusCode.OK);
            }
        }

        /// <summary>
        /// A defined value an agent may send. <see cref="DistressErrorType.TenantGraphAccessLost"/> is
        /// assigned here by <see cref="ResolveErrorType"/> and never reported by an agent.
        /// </summary>
        internal static bool IsAgentReportable(DistressErrorType errorType)
            => Enum.IsDefined(typeof(DistressErrorType), errorType)
               && errorType != DistressErrorType.TenantGraphAccessLost;

        /// <summary>
        /// The error type to store and act on. The agent reports every backend 403 as
        /// <see cref="DistressErrorType.DeviceNotRegistered"/>, but <c>SecurityValidator</c> checks the
        /// hardware whitelist before it looks up the device's registration: a 403 for hardware
        /// outside the whitelist is a hardware rejection, and only as one does it reach the bell,
        /// the webhook and the rejected-hardware list. Right after the hardware check comes the
        /// confirmed Graph access loss: a 403 for allowed hardware from such a tenant is
        /// <see cref="DistressErrorType.TenantGraphAccessLost"/>, never an unregistered device, so it
        /// stays out of the not-registered list. The conditions follow the validator's order: a
        /// suspended tenant, a tenant without any validation and bootstrap-token auth (no
        /// certificate) are refused or let through before the hardware check, so their 403 stays as
        /// reported. If that order changes, this has to change with it.
        /// </summary>
        internal static DistressErrorType ResolveErrorType(
            DistressErrorType reported, int? httpStatusCode, string? manufacturer, string? model,
            DistressCertSourceState? certSourceState, TenantConfiguration config)
        {
            if (reported != DistressErrorType.DeviceNotRegistered || httpStatusCode != 403) return reported;
            if (string.IsNullOrEmpty(manufacturer) || string.IsNullOrEmpty(model)) return reported;
            if (config.IsCurrentlyDisabled()) return reported;
            if (!config.HasAnyDeviceValidation() && !config.AllowInsecureAgentRequests) return reported;
            if (certSourceState == DistressCertSourceState.NoCertInStore) return reported;

            var hardware = HardwareWhitelistValidator.ValidateHardware(
                manufacturer, model, config.GetManufacturerWhitelist(), config.GetModelWhitelist());
            if (!hardware.IsValid) return DistressErrorType.HardwareNotAllowed;
            return config.IsGraphAccessConfirmedLost() ? DistressErrorType.TenantGraphAccessLost : reported;
        }

        /// <summary>
        /// Validates that a distress report timestamp is within acceptable range.
        /// Rejects timestamps older than 24 hours or more than 5 minutes in the future.
        /// </summary>
        internal static bool IsDistressTimestampValid(DateTime reportTimestamp, DateTime utcNow)
        {
            var age = utcNow - reportTimestamp;
            return age >= -MaxTimestampFuture && age <= MaxTimestampAge;
        }

        internal static string? Sanitize(string? value, int maxLength)
        {
            if (string.IsNullOrEmpty(value)) return null;
            // Strip control characters
            var clean = ControlChars.Replace(value, string.Empty).Trim();
            // Truncate
            return clean.Length <= maxLength ? clean : clean.Substring(0, maxLength);
        }

        /// <summary>
        /// A fixed-format token: kept when it matches <paramref name="pattern"/> within
        /// <paramref name="maxLength"/> after trimming, otherwise null.
        /// </summary>
        internal static string? SanitizeToken(string? value, int maxLength, Regex pattern)
        {
            var trimmed = value?.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.Length > maxLength) return null;
            return pattern.IsMatch(trimmed) ? trimmed : null;
        }

        /// <summary>
        /// The device boot time as UTC when it lies within <see cref="MaxDeviceBootAge"/> before and
        /// <see cref="MaxTimestampFuture"/> after the report time, otherwise null.
        /// </summary>
        internal static DateTime? SanitizeDeviceBoot(DateTime? value, DateTime reportTimestamp)
        {
            if (!value.HasValue) return null;
            var boot = value.Value.Kind == DateTimeKind.Utc ? value.Value : DateTime.SpecifyKind(value.Value, DateTimeKind.Utc);
            var age = reportTimestamp - boot;
            return age >= -MaxTimestampFuture && age <= MaxDeviceBootAge ? boot : null;
        }

        /// <summary>
        /// True when a ClientCertificateNotReceived report proves TLS inspection: its message names a
        /// known server-certificate issuer that is none of the backend's own (one of those means the
        /// device lost its certificate, which has another remedy).
        /// </summary>
        internal static bool ReportsTlsInspection(DistressErrorType errorType, string? message) =>
            errorType == DistressErrorType.ClientCertificateNotReceived
            && ClientCertificateNotReceivedMessage.TryParse(message, out var finding)
            && ServerCertificateIssuer.InspectingIssuer(finding) != null;

        /// <summary>The tenant bell for TLS inspection: fixed text, the reported issuer never goes into it.</summary>
        internal const string TlsInspectionBellTitle = "TLS inspection is blocking device monitoring";

        internal const string TlsInspectionBellMessage =
            "A device reported that TLS inspection intercepted its connection to Autopilot Monitor. " +
            "Exclude the Autopilot Monitor API host from TLS inspection.";

        /// <summary>The tenant bell for the first TPM-PSS report of a device.</summary>
        internal static string BuildTpmPssBellMessage(string serialNumber, string? manufacturer, string? model)
        {
            var deviceLabel = string.Join(" ",
                new[] { manufacturer, model }.Where(s => !string.IsNullOrEmpty(s)));
            var device = deviceLabel.Length > 0 ? $"{serialNumber} ({deviceLabel})" : serialNumber;
            return $"Device {device} could not connect because its TPM cannot sign with RSA-PSS. " +
                   "It may connect after setup and a restart; Hardware settings show whether it did. " +
                   "Otherwise update the TPM firmware or replace the device.";
        }

        /// <summary>
        /// Rejects implausible cert NotBefore/NotAfter values to keep DateTime.MinValue,
        /// Epoch, and arbitrary-future-junk out of storage. Accepts dates within 50 years
        /// of <paramref name="utcNow"/> in either direction — wide enough for legitimate
        /// long-lived MDM certs, narrow enough to drop obvious clock-skew artifacts.
        /// </summary>
        internal static DateTime? SanitizeCertDate(DateTime? value, DateTime utcNow)
        {
            if (!value.HasValue) return null;
            var dt = value.Value;
            if (dt.Kind != DateTimeKind.Utc)
                dt = DateTime.SpecifyKind(dt, DateTimeKind.Utc);
            var lowerBound = utcNow.AddYears(-50);
            var upperBound = utcNow.AddYears(50);
            if (dt < lowerBound || dt > upperBound) return null;
            return dt;
        }
    }
}
