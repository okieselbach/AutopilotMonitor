using Microsoft.Azure.Functions.Worker.Http;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Security
{
    /// <summary>
    /// Request-row dimensions the agent security gate stamps via <c>FunctionContext.Items</c>;
    /// <c>RequestTelemetryMiddleware</c> copies them onto the <c>requests</c> row it emits per call.
    /// Same carrier as <see cref="CertTenantBinding.RequestItemKey"/>: worker-side
    /// <c>LogInformation</c> never reaches App Insights, so the accepting path would otherwise be
    /// invisible — only its failures would leave a trace.
    /// </summary>
    public static class RequestRowMarkers
    {
        /// <summary>
        /// The tenant the request was proven to belong to (certificate tenant binding matched, or
        /// the bootstrap token belongs to it). Agent routes that take the tenant from the body or
        /// the query string carry no trusted header, so this is the only safe source for the
        /// <c>TenantId</c> dimension on register / config / upload-url rows.
        /// </summary>
        public const string ValidatedTenantKey = "ValidatedTenantId";

        /// <summary>
        /// Outcome of the device-validation chain: the admitting <see cref="ValidatorType"/> name,
        /// or one of <see cref="DeviceValidation"/>. Absent when an earlier stage (certificate,
        /// certificate tenant, hardware, rate limit) ended the request — the chain never ran
        /// (<see cref="DeviceValidation.AccessLost"/> marks the one case that ends it unrun).
        /// </summary>
        public const string DeviceValidationKey = "DeviceValidation";

        /// <summary>Closed set of non-validator values, so <c>summarize by</c> stays stable.</summary>
        public static class DeviceValidation
        {
            /// <summary>Tenant runs without a device validator (<c>AllowInsecureAgentRequests</c>).</summary>
            public const string None = "None";
            /// <summary>Every enabled validator failed transiently — the agent got 503 Retry-After.</summary>
            public const string Transient = "Transient";
            /// <summary>Every enabled validator missed definitively — the agent got 403.</summary>
            public const string Rejected = "Rejected";
            /// <summary>
            /// The tenant's Graph access is confirmed lost: the chain did not run, the agent got 403
            /// <c>TenantGraphAccessLost</c>.
            /// </summary>
            public const string AccessLost = "AccessLost";
        }

        public static string DeviceValidationValue(ValidatorType validatedBy)
            => validatedBy == ValidatorType.Unknown ? DeviceValidation.None : validatedBy.ToString();

        /// <summary>
        /// TLS protocol version of a device call that reached the certificate stage, as the platform
        /// reports it (<c>1.2</c>, <c>1.3</c>). Absent where the platform passes no such header.
        /// Observation only.
        /// </summary>
        public const string TlsVersionKey = "TlsVersion";

        /// <summary>The header the platform's front end writes the negotiated version into.</summary>
        internal const string TlsVersionHeader = "X-Forwarded-TlsVersion";

        /// <summary>Longest value that lands on the row; a version is three characters.</summary>
        internal const int MaxTlsVersionLength = 8;

        /// <summary>Stamps <see cref="TlsVersionKey"/> when the platform reports a version for this request.</summary>
        public static void StampTlsVersion(HttpRequestData req)
        {
            var version = ClientIpExtractor.GetForwardedHeader(req, TlsVersionHeader)?.Trim();
            if (!string.IsNullOrEmpty(version) && version.Length <= MaxTlsVersionLength)
                Stamp(req, TlsVersionKey, version);
        }

        /// <summary>
        /// Why a telemetry batch was refused with 410: the session is locked by a cascade delete,
        /// or the backend has no Sessions row for it. Both share the status so the agent treats
        /// them alike; the row keeps them apart.
        /// </summary>
        public const string IngestRefusalKey = "IngestRefusal";

        /// <summary>Closed set of <see cref="IngestRefusalKey"/> values.</summary>
        public static class IngestRefusal
        {
            /// <summary>The Sessions row is in a cascade lock state (or freshly tombstoned).</summary>
            public const string CascadeLocked = "cascade_locked";
            /// <summary>No Sessions row and no tombstone: never registered, or deleted longer ago than the marker lives.</summary>
            public const string SessionUnknown = "session_unknown";
        }

        /// <summary>
        /// On a session registration: why the agent sends it to its fallback address, as a word of
        /// <see cref="EndpointFallbackReason"/> (open set), or
        /// <see cref="EndpointFallbackReasonInvalid"/> when the agent sent something that is no such
        /// word. Absent on a registration that names no reason, which is the normal case.
        /// </summary>
        public const string EndpointFallbackReasonKey = "EndpointFallbackReason";

        /// <summary>Stands for a sent value that was dropped. Capitalized, so it never equals a reason word.</summary>
        public const string EndpointFallbackReasonInvalid = "Invalid";

        /// <summary>
        /// The agent gate read the stored tenant configuration before refusing a request the cached
        /// copy would have refused (<c>TenantConfigurationService.ConfirmBeforeRefusalAsync</c>).
        /// Absent on requests that pass on the cached copy and within the confirm interval.
        /// </summary>
        public const string ConfigConfirmKey = "ConfigConfirm";

        /// <summary>Closed set of <see cref="ConfigConfirmKey"/> values.</summary>
        public static class ConfigConfirm
        {
            /// <summary>The stored row no longer refuses: another instance's write had outdated the copy.</summary>
            public const string Averted = "averted";
            /// <summary>The stored row refuses as well.</summary>
            public const string Confirmed = "confirmed";
            /// <summary>The stored row switches on a validation the chain had not asked; the chain ran again.</summary>
            public const string Rerun = "rerun";
        }

        /// <summary>
        /// A signed-in request asked for the stored tenant configuration (<c>StoredConfigHeader</c>):
        /// its caller wrote the configuration within the last minutes.
        /// </summary>
        public const string ConfigRefreshKey = "ConfigRefresh";

        /// <summary>The one <see cref="ConfigRefreshKey"/> value.</summary>
        public const string ConfigRefreshHint = "hint";

        /// <summary>
        /// On a tenant-configuration field patch: how many of the sent fields the stored row already
        /// held. The client believed they differed, so it was showing an outdated configuration.
        /// Absent when every sent field changed.
        /// </summary>
        public const string ConfigPatchUnchangedKey = "ConfigPatchUnchanged";

        /// <summary>
        /// On a script display-name lookup: one of <see cref="ScriptNameLookup"/>. Absent on a
        /// first lookup that stayed within its time limits, which is the normal case.
        /// </summary>
        public const string ScriptNameLookupKey = "ScriptNameLookup";

        /// <summary>Closed set of <see cref="ScriptNameLookupKey"/> values.</summary>
        public static class ScriptNameLookup
        {
            /// <summary>A first lookup ran into a time limit; the portal asks again once.</summary>
            public const string TimedOut = "timedOut";
            /// <summary>The portal's follow-up lookup, answered within the limits.</summary>
            public const string Retry = "retry";
            /// <summary>The follow-up ran into a time limit too: the names stay missing until a reload.</summary>
            public const string RetryTimedOut = "retryTimedOut";

            /// <summary>The value for one lookup, or null when the row gets no marker.</summary>
            public static string? For(bool timedOut, bool isRetry)
            {
                if (isRetry) return timedOut ? RetryTimedOut : Retry;
                return timedOut ? TimedOut : null;
            }
        }

        /// <summary>
        /// Outcome of the Intune device lookup behind the client certificate
        /// (<see cref="IntuneDeviceBindingOutcome"/> name). Absent when no lookup result exists for
        /// the request: the tenant granted no permission, or an observation is still running.
        /// </summary>
        public const string CertDeviceBindingKey = "CertDeviceBinding";

        /// <summary>
        /// <see cref="IntuneDeviceBindingRole"/> of that lookup: <c>Admitting</c> when it decided
        /// admission, <c>Observing</c> when another validator had already admitted the device.
        /// </summary>
        public const string CertDeviceBindingRoleKey = "CertDeviceBindingRole";

        /// <summary>
        /// <c>true</c> / <c>false</c>: whether the agent's serial header equals the serial Intune
        /// recorded for the certificate's device. Absent when either side is unknown. Observation
        /// only: nothing rejects on it.
        /// </summary>
        public const string CertDeviceSerialMatchKey = "CertDeviceSerialMatch";

        /// <summary>Intune managedDeviceOwnerType of the certificate's device (company / personal / unknown).</summary>
        public const string CertDeviceOwnerTypeKey = "CertDeviceOwnerType";

        /// <summary>Intune deviceEnrollmentType of the certificate's device.</summary>
        public const string CertDeviceEnrollmentTypeKey = "CertDeviceEnrollmentType";

        /// <summary>Every cert-device key; <c>RequestTelemetryMiddleware</c> copies them onto the request row.</summary>
        public static readonly string[] CertDeviceBindingKeys =
        {
            CertDeviceBindingKey, CertDeviceBindingRoleKey, CertDeviceSerialMatchKey,
            CertDeviceOwnerTypeKey, CertDeviceEnrollmentTypeKey,
        };

        /// <summary>The tenant-configuration freshness keys; copied onto the request row like the ones above.</summary>
        public static readonly string[] ConfigFreshnessKeys =
        {
            ConfigConfirmKey, ConfigRefreshKey, ConfigPatchUnchangedKey,
        };

        /// <summary>
        /// Stamps one Intune device lookup onto the request row. <paramref name="headerSerial"/> is
        /// the agent-supplied serial, compared case-insensitively against the one Intune recorded.
        /// </summary>
        public static void StampCertDeviceBinding(
            HttpRequestData req, IntuneDeviceBindingResult result, IntuneDeviceBindingRole role, string? headerSerial)
        {
            Stamp(req, CertDeviceBindingKey, result.Outcome.ToString());
            Stamp(req, CertDeviceBindingRoleKey, role.ToString());

            var serialMatch = SerialMatch(headerSerial, result.SerialNumber);
            if (serialMatch.HasValue)
                Stamp(req, CertDeviceSerialMatchKey, serialMatch.Value ? "true" : "false");
            if (!string.IsNullOrEmpty(result.OwnerType))
                Stamp(req, CertDeviceOwnerTypeKey, result.OwnerType!);
            if (!string.IsNullOrEmpty(result.EnrollmentType))
                Stamp(req, CertDeviceEnrollmentTypeKey, result.EnrollmentType!);
        }

        /// <summary>Null when either serial is unknown; otherwise a trimmed, case-insensitive comparison.</summary>
        internal static bool? SerialMatch(string? headerSerial, string? intuneSerial)
        {
            if (string.IsNullOrWhiteSpace(headerSerial) || string.IsNullOrWhiteSpace(intuneSerial))
                return null;
            return string.Equals(headerSerial!.Trim(), intuneSerial!.Trim(), System.StringComparison.OrdinalIgnoreCase);
        }

        public static void Stamp(HttpRequestData req, string key, string value)
        {
            var items = req.FunctionContext?.Items;
            if (items != null)
                items[key] = value;
        }
    }
}
