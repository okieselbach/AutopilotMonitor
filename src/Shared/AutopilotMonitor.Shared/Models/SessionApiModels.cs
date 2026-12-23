using System;
using System.Collections.Generic;

namespace AutopilotMonitor.Shared.Models
{
    /// <summary>
    /// Request to register a new session
    /// </summary>
    public class RegisterSessionRequest : IApiRequest
    {
        public SessionRegistration Registration { get; set; } = default!;
    }

    /// <summary>
    /// Identifies which validator authorized the device during session registration.
    /// Stored on the session row and echoed in the RegisterSession response. The agent parses
    /// that response strictly (an unknown name fails the registration), so a new member ships
    /// with an agent release BEFORE the backend that can send it; agents self-update at every
    /// start, so a released agent is what every new registration runs.
    /// </summary>
    public enum ValidatorType
    {
        Unknown = 0,
        AutopilotV1 = 1,           // AutopilotDeviceValidator (windowsAutopilotDeviceIdentities)
        CorporateIdentifier = 2,   // CorporateIdentifierValidator (importedDeviceIdentities)
        DeviceAssociation = 3,     // DeviceAssociationValidator (device preparation tenantAssociatedDevices)
        Bootstrap = 4,             // Bootstrap token auth (pre-MDM OOBE)
        CloudPc = 5,               // CloudPcDeviceValidator (virtualEndpoint/cloudPCs, cert-CN bound) — W365
        IntuneEnrollment = 6       // IntuneDeviceBindingValidator (managedDevices, cert-CN bound) — no pre-registration
    }

    /// <summary>
    /// Response from session registration. Also the body of the 403 (session owner mismatch)
    /// and 409/410 refusals — the agent reads <see cref="ErrorCode"/> from it, so the error
    /// envelope is NOT used on this route.
    /// </summary>
    public class RegisterSessionResponse : IApiResponse
    {
        public string SessionId { get; set; } = default!;
        public bool Success { get; set; }
        public string Message { get; set; } = default!;
        public DateTime RegisteredAt { get; set; }

        /// <summary>
        /// Non-null when the session was already marked as terminal by an admin before agent restart.
        /// Values: "Succeeded", "Failed". Agent should run cleanup instead of starting monitoring.
        /// </summary>
        public string? AdminAction { get; set; }

        /// <summary>
        /// Which validator accepted this device. The agent only logs it and forwards it on the
        /// SessionStarted signal; its enrollment flow comes from its own registry detection.
        /// </summary>
        public ValidatorType ValidatedBy { get; set; } = ValidatorType.Unknown;

        /// <summary>
        /// Machine-readable reason on a failure response (see <see cref="Constants.AgentErrorCodes"/>).
        /// Null on success and on failures that carry no agent-actionable code.
        /// </summary>
        public string? ErrorCode { get; set; }
    }

    /// <summary>
    /// Request to ingest events (batched)
    /// </summary>
    /// <summary>
    /// Body of POST sessions/{sessionId}/actions. The stored <see cref="ServerAction"/> is built
    /// server-side: QueuedAt is stamped, RuleId stays null (reserved for the rule engine).
    /// </summary>
    public class QueueSessionActionRequest : IApiRequest
    {
        /// <summary>One of <see cref="ServerActionTypes"/>.</summary>
        public string Type { get; set; } = string.Empty;
        /// <summary>Optional operator note; defaults to "Manual action queued by {user}".</summary>
        public string? Reason { get; set; }
        /// <summary>Action-specific parameters, see <see cref="ServerAction.Params"/>.</summary>
        public Dictionary<string, string>? Params { get; set; }
    }

    public class IngestEventsRequest
    {
        public string SessionId { get; set; } = default!;
        public string TenantId { get; set; } = default!;
        public List<EnrollmentEvent> Events { get; set; }
        public bool IsCompressed { get; set; }

        /// <summary>
        /// Device-clock send time of the carrying upload request (X-Send-Time-Utc header),
        /// parsed by the ingest function. One value per request; stamped onto every event
        /// in <c>EventIngestProcessor.StampServerFields</c>. Null when the agent pre-dates
        /// the header or sent an unparseable value.
        /// </summary>
        public DateTime? SentAt { get; set; }

        public IngestEventsRequest()
        {
            Events = new List<EnrollmentEvent>();
        }
    }

    /// <summary>
    /// 2xx body of <c>agent/telemetry</c>. The agent reads only the control signals
    /// (<see cref="DeviceBlocked"/>, <see cref="UnblockAt"/>, <see cref="DeviceKillSignal"/>,
    /// <see cref="AdminAction"/>, <see cref="Actions"/>) from it; a 200 with
    /// <c>DeviceBlocked = true</c> deliberately carries <c>Success = false</c>.
    /// </summary>
    public class IngestEventsResponse : IApiResponse
    {
        public bool Success { get; set; }
        public int EventsReceived { get; set; }
        public int EventsProcessed { get; set; }
        public string Message { get; set; } = default!;
        public DateTime ProcessedAt { get; set; }

        /// <summary>
        /// Whether the request was rejected due to rate limiting
        /// </summary>
        public bool RateLimitExceeded { get; set; }

        /// <summary>
        /// Rate limit details (only populated if RateLimitExceeded is true)
        /// </summary>
        public RateLimitInfo? RateLimitInfo { get; set; }

        /// <summary>
        /// Whether the device has been temporarily blocked by an admin
        /// </summary>
        public bool DeviceBlocked { get; set; }

        /// <summary>
        /// When the block expires (only populated if DeviceBlocked is true)
        /// </summary>
        public DateTime? UnblockAt { get; set; }

        /// <summary>
        /// Whether the device has been issued a remote kill signal (graceful self-destruct).
        /// The agent should execute its self-destruct routine and exit.
        /// </summary>
        public bool DeviceKillSignal { get; set; }

        /// <summary>
        /// Non-null when an admin has externally changed the session status.
        /// Values: "Succeeded", "Failed". Agent should treat as terminal signal and run cleanup.
        /// </summary>
        public string? AdminAction { get; set; }

        /// <summary>
        /// Generic server→agent action channel. Null/empty when no actions are pending.
        /// Delivered at-least-once; agents must handle actions idempotently.
        /// Unknown action types should be logged and skipped (forward-compatibility).
        /// </summary>
        public List<ServerAction>? Actions { get; set; }
    }

    /// <summary>
    /// 422 body of <c>agent/telemetry</c> when one or more items of a batch cannot be routed
    /// (unknown <see cref="TelemetryItemDto.Kind"/>) or parsed (unusable payload). This is the
    /// backend end of the agent's poison protocol: <see cref="Poison"/> plus a non-empty
    /// <see cref="RejectedRowKeys"/> authorise the agent to drop exactly those items and
    /// re-upload the rest of the batch; NOTHING of the batch was stored. Without this body the
    /// agent retains the batch forever (a bare 4xx never infers poison) — and before it existed
    /// the ingest answered 200 and the items were lost when the agent cleared its spool.
    /// </summary>
    public class TelemetryItemsRejectedResponse : IApiErrorResponse
    {
        public string Error { get; set; } = default!;
        public string Code { get; set; } = Constants.ApiErrorCodes.TelemetryItemsRejected;
        public string CorrelationId { get; set; } = string.Empty;
        /// <summary>Always true — the flag the agent's poison parser requires.</summary>
        public bool Poison { get; set; } = true;
        /// <summary>RowKeys of the rejected items, batch order; the agent drops exactly these.</summary>
        public List<string> RejectedRowKeys { get; set; } = new List<string>();
        /// <summary>Compact per-cause summary for the agent's poison report, e.g. <c>unknown_kind=1;unparseable=2</c>.</summary>
        public string Reason { get; set; } = default!;
        /// <summary>Items in the batch.</summary>
        public int Received { get; set; }
        /// <summary>Items named in <see cref="RejectedRowKeys"/>.</summary>
        public int Rejected { get; set; }
    }

    /// <summary>
    /// Rate limit information for UI display
    /// </summary>
    public class RateLimitInfo
    {
        /// <summary>
        /// Number of requests in current window
        /// </summary>
        public int RequestsInWindow { get; set; }

        /// <summary>
        /// Maximum allowed requests
        /// </summary>
        public int MaxRequests { get; set; }

        /// <summary>
        /// Window duration in seconds
        /// </summary>
        public int WindowDurationSeconds { get; set; }

        /// <summary>
        /// Seconds to wait before retrying
        /// </summary>
        public int RetryAfterSeconds { get; set; }
    }

    /// <summary>
    /// Request to get a short-lived SAS URL for diagnostics package upload.
    /// Called by the agent just before upload — the URL is never cached in config.
    /// </summary>
    public class GetDiagnosticsUploadUrlRequest : IApiRequest
    {
        public string TenantId { get; set; } = default!;
        public string SessionId { get; set; } = default!;
        public string FileName { get; set; } = default!;
    }

    /// <summary>
    /// Response containing a short-lived SAS URL for diagnostics package upload. Also the body
    /// of the route's 4xx/5xx refusals (<c>Success = false</c> + <see cref="Message"/>), which
    /// the agent reads as-is.
    /// </summary>
    public class GetDiagnosticsUploadUrlResponse : IApiResponse
    {
        public bool Success { get; set; }
        public string? UploadUrl { get; set; }
        public DateTime ExpiresAt { get; set; }
        public string? Message { get; set; }

        /// <summary>
        /// Canonical blob path the agent MUST persist as
        /// <c>SessionSummary.DiagnosticsBlobName</c> after a successful upload. Encodes
        /// the destination-specific path layout so the download path can find the blob
        /// later without having to reconstruct it:
        /// <list type="bullet">
        ///   <item><c>CustomerSas</c>: equal to the request filename (e.g.
        ///         <c>AgentDiagnostics-...zip</c>).</item>
        ///   <item><c>Hosted</c>: tenant-prefixed (e.g.
        ///         <c>{tenantId}/AgentDiagnostics-...zip</c>).</item>
        /// </list>
        /// Null for older backends that predate this field — the agent then falls back
        /// to the request filename for back-compat.
        /// </summary>
        public string? BlobName { get; set; }

        /// <summary>
        /// Which destination minted the SAS in <see cref="UploadUrl"/>:
        /// <c>"CustomerSas"</c> or <c>"Hosted"</c>. Surfaced so the agent's ingest path
        /// can attach it to the next telemetry batch (the download path needs the
        /// per-session destination, NOT the current tenant setting — those can diverge
        /// if the admin switches modes after some sessions have already uploaded).
        /// </summary>
        public string? Destination { get; set; }
    }

    /// <summary>
    /// Session summary for UI display
    /// </summary>
    public class SessionSummary
    {
        public string SessionId { get; set; } = default!;
        public string TenantId { get; set; } = default!;
        public string SerialNumber { get; set; } = default!;
        public string DeviceName { get; set; } = default!;
        public string Manufacturer { get; set; } = default!;
        public string Model { get; set; } = default!;
        public DateTime StartedAt { get; set; }
        public DateTime? CompletedAt { get; set; }

        // Serialize as integer (0-7) not string for frontend compatibility
        public int CurrentPhase { get; set; }
        public string CurrentPhaseDetail { get; set; } = default!;
        public SessionStatus Status { get; set; }
        public string FailureReason { get; set; } = default!;

        /// <summary>
        /// Origin of a Failed status — persisted ONLY on a Failed write (a non-Failed verdict
        /// discards it; see <see cref="VerdictPath"/> for the status-independent attribution). Values:
        ///   - "" / null: agent-reported (default; terminal enrollment_failed event)
        ///   - "rule:&lt;RuleId&gt;": session failed because an analyze rule with MarkSessionAsFailed fired
        ///   - "manual": operator flipped the session via the portal
        ///   - "max_lifetime_watchdog": the agent's max-lifetime shutdown verdict was Failed
        /// Consumers use this to render rule-based failures distinctly (badge + link to rule).
        /// </summary>
        public string FailureSource { get; set; } = string.Empty;

        /// <summary>
        /// Machine-readable origin of the CURRENT <see cref="Status"/> — which code path wrote it
        /// (<see cref="VerdictPaths"/> vocabulary, e.g. <c>agent:complete</c>, <c>sweep:r5_incomplete</c>,
        /// <c>manual:failed</c>). Stamped on every status write regardless of status, so the verdict
        /// calibration aggregate can count each path. Null on rows written before instrumentation
        /// (read-side derivation covers those).
        /// </summary>
        public string? VerdictPath { get; set; }

        /// <summary>
        /// The verdict this session carried BEFORE the current status overrode it — set only when a
        /// write replaces a prior Succeeded/Failed/Incomplete/AwaitingUser (admin mark, late agent
        /// completion upgrading a sweep verdict, retro-reclassification). Together with
        /// <see cref="PriorVerdictPath"/> this is the correction stream: "path X was overridden".
        /// Null when the status never overrode a verdict.
        /// </summary>
        public string? PriorStatus { get; set; }

        /// <summary>The <see cref="VerdictPath"/> of the overridden prior verdict; see <see cref="PriorStatus"/>.</summary>
        public string? PriorVerdictPath { get; set; }

        /// <summary>
        /// Non-empty only when the BACKEND (not the agent) declared this session Succeeded:
        /// either the maintenance timeout sweep reconciled it (e.g. "user completed setup —
        /// desktop + Windows Hello observed") or a late completion report upgraded a prior
        /// Failed/Incomplete/AwaitingUser verdict. Carries the human-readable justification so
        /// operators can always tell a backend-declared success from an agent-reported one.
        /// Admin-marked successes are attributed via <see cref="AdminMarkedAction"/> instead
        /// and leave this empty.
        /// </summary>
        public string ReconcileReason { get; set; } = string.Empty;

        /// <summary>
        /// True only on a Succeeded session that completed while an ESP-failure advisory was
        /// still unresolved: the ESP demonstrably gave up on at least one blocking item
        /// (typically the 30-min timeout wall) and the user most likely pressed
        /// "Continue anyway" — the device reached a working desktop, but not everything the
        /// ESP tracked finished inside its window. Rendered as the amber "completed with
        /// issues" badge. False/absent = clean success.
        /// </summary>
        public bool EspSoftFailure { get; set; }

        /// <summary>
        /// How a soft-failure completion was detected. Values:
        ///   - "continue_anyway_observation": Device-phase ESP failure, tenant opted into the
        ///     Continue-Anyway observation window, real-user desktop arrived inside it
        ///   - "continue_anyway_post_accountsetup": classic advisory defang (AccountSetup had
        ///     already been entered when the ESP failure fired)
        /// Empty on clean successes.
        /// </summary>
        public string CompletionSource { get; set; } = string.Empty;

        /// <summary>
        /// Non-null only when an administrator explicitly flipped the session via the portal
        /// (MarkSessionSucceeded / MarkSessionFailed). Values: <c>null</c> (default, agent-driven),
        /// <c>"Succeeded"</c>, <c>"Failed"</c>.
        /// <para>
        /// This is the authoritative source for the backend's <c>AdminAction</c> response field
        /// sent to agents. Previously the backend inferred admin-override from "status is terminal
        /// + current event is not a completion marker", which fired falsely on every post-completion
        /// event the agent sent (agent_shutting_down, diagnostics_uploaded, enrollment_summary_shown).
        /// The dedicated field eliminates that false-positive.
        /// </para>
        /// </summary>
        public string? AdminMarkedAction { get; set; }

        /// <summary>
        /// Which backend device-validation path accepted this device at session registration —
        /// <see cref="ValidatorType"/> name as string: "AutopilotV1" (Autopilot S/N lookup),
        /// "CorporateIdentifier", "DeviceAssociation" (device preparation), "CloudPc",
        /// "IntuneEnrollment" (enrolled Intune device, no pre-registration) or "Bootstrap"
        /// (pre-MDM token). Latest non-Unknown validation wins (a Bootstrap
        /// session re-registering under cert auth upgrades to the cert-path validator).
        /// Empty for sessions that predate this field or tenants with device validation off.
        /// </summary>
        public string ValidatedBy { get; set; } = string.Empty;

        /// <summary>
        /// Host name of the backend address the device registered this session through, as the
        /// backend saw it on the request (never taken from the agent's body). The latest
        /// registration wins: an agent that restarts and reaches the backend through another
        /// address moves the value. Absent for sessions that predate the field — the key is
        /// omitted when null.
        /// </summary>
        public string? DeviceEndpoint { get; set; }

        /// <summary>
        /// Why the device registered this session through its fallback backend address instead
        /// of the preferred one, in the agent's word for it ("dns", "timeout", "tls", ...; the
        /// set is open). It belongs to the registration that set <see cref="DeviceEndpoint"/>
        /// and moves with it: a later registration through the preferred address removes it.
        /// Absent when the device used its preferred address or its agent names no reason — the
        /// key is omitted when null.
        /// </summary>
        public string? EndpointFallbackReason { get; set; }

        /// <summary>
        /// Group tag of the device's Windows Autopilot registration in Intune, as the Autopilot
        /// device validation read it from Microsoft Graph at session registration. Absent when that
        /// validation did not admit the device, the tag is empty, or the session predates the
        /// field — the key is omitted when null.
        /// </summary>
        public string? AutopilotGroupTag { get; set; }

        /// <summary>Purchase order identifier of the Autopilot registration — same source and absence rules as <see cref="AutopilotGroupTag"/>.</summary>
        public string? AutopilotPurchaseOrderId { get; set; }

        /// <summary>Device name set on the Autopilot registration in Intune — same source and absence rules as <see cref="AutopilotGroupTag"/>.</summary>
        public string? AutopilotDisplayName { get; set; }

        /// <summary>Object id of the Autopilot registration in Intune — same source and absence rules as <see cref="AutopilotGroupTag"/>.</summary>
        public string? AutopilotDeviceId { get; set; }

        /// <summary>
        /// Whether a user is assigned to the Autopilot registration — only yes or no, never the
        /// user's name. Null when the registration was not read (same rules as <see cref="AutopilotGroupTag"/>).
        /// </summary>
        public bool? AutopilotUserAssigned { get; set; }

        public int EventCount { get; set; }
        public int? DurationSeconds { get; set; }

        /// <summary>
        /// Session-wide average HTTP round-trip latency (ms) of the agent's calls to the
        /// backend API, as measured on the device (includes network RTT + TLS + server
        /// processing). Projected at ingest from the cumulative counters of the latest
        /// <c>agent_metrics_snapshot</c> (<c>net_total_latency_ms / net_total_requests</c>).
        /// Null for V1 sessions and sessions from agents that predate the field.
        /// Aggregate across sessions weighted by <see cref="ApiRequestCount"/> — e.g. per
        /// GeoCountry to compare regional backend reachability.
        /// </summary>
        public double? AvgApiLatencyMs { get; set; }

        /// <summary>
        /// Number of HTTP requests behind <see cref="AvgApiLatencyMs"/> (the cumulative
        /// <c>net_total_requests</c> at the latest snapshot). Needed as the weight when
        /// averaging latency across sessions. Null whenever <see cref="AvgApiLatencyMs"/> is.
        /// </summary>
        public int? ApiRequestCount { get; set; }

        /// <summary>
        /// Active network connection type during enrollment: "WiFi" or "Ethernet".
        /// Projected at ingest from the latest <c>network_interface_info</c> event
        /// (last emission wins — a device that switches media mid-enrollment reports
        /// the most recent state). Null for sessions that predate the projection.
        /// </summary>
        public string? ConnectionType { get; set; }

        /// <summary>
        /// Enrollment type: "v1" (Autopilot Classic/ESP) or "v2" (Windows Device Preparation).
        /// Defaults to "v1" for sessions that predate this field.
        /// </summary>
        public string EnrollmentType { get; set; } = "v1";

        /// <summary>
        /// Blob name of the uploaded diagnostics archive (null if not uploaded).
        /// Used to construct a download URL.
        /// <para>
        /// Path semantics depend on <see cref="DiagnosticsBlobDestination"/>:
        /// <list type="bullet">
        ///   <item><c>CustomerSas</c>: blob name only (e.g. <c>AgentDiagnostics-...zip</c>);
        ///         download builds the URL from the tenant's container SAS.</item>
        ///   <item><c>Hosted</c>: full path including the <c>{tenantId}/</c> prefix
        ///         (e.g. <c>{tenantId}/AgentDiagnostics-...zip</c>); download streams
        ///         directly via the backend connection string.</item>
        /// </list>
        /// </para>
        /// </summary>
        public string DiagnosticsBlobName { get; set; } = default!;

        /// <summary>
        /// Where the diagnostics archive for THIS session was uploaded.
        /// Frozen at upload time so the download path can route correctly even if the
        /// tenant later switches <see cref="TenantConfiguration.DiagnosticsUploadDestination"/>.
        /// <list type="bullet">
        ///   <item><c>"CustomerSas"</c> — blob lives in the customer's storage; download uses
        ///         the tenant's SAS URL (current behaviour).</item>
        ///   <item><c>"Hosted"</c> — blob lives in the backend's storage under
        ///         <c>{tenantId}/</c>; download streams via the Functions connection string.</item>
        ///   <item><c>null</c> (legacy rows that predate this field) — treated as
        ///         <c>"CustomerSas"</c> by the download path for back-compat.</item>
        /// </list>
        /// </summary>
        public string? DiagnosticsBlobDestination { get; set; }

        /// <summary>
        /// Timestamp of the most recently received event for this session.
        /// Updated on every event batch ingestion. Used by maintenance to detect
        /// sessions that are still actively sending data beyond the configured window.
        /// Null for sessions that predate this field.
        /// </summary>
        public DateTime? LastEventAt { get; set; }

        /// <summary>
        /// SERVER-side time of the most recent event ingest for this session.
        /// <para>
        /// <see cref="LastEventAt"/> lives in the DEVICE clock frame (it is the maximum
        /// agent-supplied event timestamp). Comparing it against a server-derived cutoff mixes
        /// two clock frames: a device whose clock runs slow — or one whose IME-derived events
        /// carry a timezone skew — is judged silent far too early or not at all (measured in the
        /// field: skews from -17 h to +1 h, see tasks/todo.md). This field is stamped from the
        /// server clock on every ingest, so silence detection can compare like with like.
        /// </para>
        /// Null for sessions that predate this field — callers MUST fall back to
        /// <see cref="LastEventAt"/> so rollout has no blind window.
        /// </summary>
        public DateTime? LastIngestAt { get; set; }

        /// <summary>
        /// Whether this session used WhiteGlove (Pre-Provisioning).
        /// Set when a whiteglove_complete event is processed.
        /// </summary>
        public bool IsPreProvisioned { get; set; }

        /// <summary>
        /// Timestamp when the WhiteGlove session resumed for user enrollment (Part 2).
        /// Set when the agent sends a whiteglove_resumed event or re-registers from Pending state.
        /// Used to compute the user enrollment duration (Duration 2) for Teams notifications.
        /// </summary>
        public DateTime? ResumedAt { get; set; }

        /// <summary>
        /// The session start on the SERVER clock. <see cref="StartedAt"/> and the other event
        /// times are device times; a device clock can be off by hours or change during the
        /// session. Every upload carries the device send time next to the server receive time,
        /// and this is the start minus the device clock offset they measure. While the session
        /// runs it follows the uploads; when the session completes it is computed over all of
        /// its events. Null for agents without the send time, and while running also for a
        /// session not followed from its first upload.
        /// </summary>
        public DateTime? StartedAtServer { get; set; }

        /// <summary>
        /// The WhiteGlove Part 2 start (the counterpart of <see cref="ResumedAt"/>) on the server
        /// clock. Null for sessions without a Part 2 and for agents without the send time, and
        /// while running also for a session not followed from its first upload.
        /// </summary>
        public DateTime? ResumedAtServer { get; set; }

        /// <summary>
        /// The session end on the server clock: the activity event <see cref="CompletedAt"/>
        /// points at, minus the device clock offset. Set when the session completes; null while
        /// it runs and for agents without the send time.
        /// </summary>
        public DateTime? CompletedAtServer { get; set; }

        /// <summary>
        /// Timestamp when the session was marked as Stalled.
        /// Set when the agent sends a session_stalled event (after 60 min without progress)
        /// or when the backend's hourly session sweep detects agent silence.
        /// Cleared (null) when the session heals back to InProgress via a new real event.
        /// </summary>
        public DateTime? StalledAt { get; set; }

        /// <summary>
        /// Whether the Autopilot profile indicates Hybrid Azure AD Join.
        /// Derived from CloudAssignedDomainJoinMethod == 1 in the Autopilot profile.
        /// </summary>
        public bool IsHybridJoin { get; set; }

        /// <summary>
        /// Whether the Autopilot profile carries the self-deploying/kiosk OOBE marker
        /// (CloudAssignedOobeConfig bits 0x20|0x40). Sent by the agent at registration;
        /// sticky-true across re-registrations.
        /// </summary>
        public bool IsSelfDeployingProfile { get; set; }

        /// <summary>
        /// Whether the agent identified the device as a Windows 365 Cloud PC (Windows365
        /// registry key + CloudManagedDesktopExtension service, marker AND). Sent by the
        /// agent at registration; sticky-true across re-registrations. Agent-reported
        /// context — independent of ValidatedBy == CloudPc, which is the server-derived
        /// cert-CN-bound Graph verification.
        /// </summary>
        public bool IsCloudPc { get; set; }

        // Device detail fields — stored in the Sessions table but omitted from earlier versions
        public string OsName { get; set; } = default!;
        public string OsBuild { get; set; } = default!;
        public string OsDisplayVersion { get; set; } = default!;
        public string OsEdition { get; set; } = default!;
        public string OsLanguage { get; set; } = default!;
        public bool IsUserDriven { get; set; }
        public string AgentVersion { get; set; } = default!;
        public string ImeAgentVersion { get; set; } = default!;

        // Geographic location fields — populated from device_location event geo data
        public string GeoCountry { get; set; } = string.Empty;
        public string GeoRegion { get; set; } = string.Empty;
        public string GeoCity { get; set; } = string.Empty;
        public string GeoLoc { get; set; } = string.Empty;

        /// <summary>
        /// Network the device reached the geo provider through, from the same device_location
        /// event: AS number ("AS8075") and operator name ("Microsoft Corporation"). Empty for
        /// agents that predate it and for country-only locations.
        /// </summary>
        public string GeoAsn { get; set; } = string.Empty;
        public string GeoAsOrg { get; set; } = string.Empty;

        // Script execution counts — incremented during ingest
        public int PlatformScriptCount { get; set; }
        public int RemediationScriptCount { get; set; }

        /// <summary>
        /// Number of system reboots observed during the enrollment. Counts the agent's
        /// <c>system_reboot_detected</c> events (V2 only — one per reboot, detected via the
        /// System event-log boot time on the next agent start). Maintained incrementally per
        /// ingest batch for a live value, then overwritten with an authoritative distinct count
        /// from the Events table when the session reaches a terminal status (self-corrects any
        /// at-least-once batch double-count). 0 for V1 sessions and sessions that predate this field.
        /// </summary>
        public int RebootCount { get; set; }

        /// <summary>
        /// True once maintenance has emitted an ExcessiveSessionEvents ops alert for this session.
        /// Prevents duplicate alerts on subsequent maintenance runs for the same runaway session.
        /// </summary>
        public bool ExcessiveEventsAlerted { get; set; }

        /// <summary>
        /// When the platform blocked this session's device (server clock). Null when the session
        /// was never blocked. The Block* fields are a record written when the block is placed,
        /// not the live block state: the agent stays paused until <see cref="BlockedUntil"/> even
        /// when the block is lifted earlier.
        /// </summary>
        public DateTime? BlockedAt { get; set; }

        /// <summary>The block action (<see cref="DeviceBlockActions"/>): Block pauses uploads, Kill ends monitoring.</summary>
        public string? BlockAction { get; set; }

        /// <summary>
        /// When the block ends. A Block covers only this session (a new enrollment lifts it); a Kill
        /// covers the whole device until then, new enrollments included.
        /// </summary>
        public DateTime? BlockedUntil { get; set; }

        /// <summary>Why the session was blocked (<see cref="SessionBlockCauses"/>).</summary>
        public string? BlockCause { get; set; }

        /// <summary>The session's event count when the event limit blocked it. Null for other causes.</summary>
        public int? BlockEventCount { get; set; }

        /// <summary>The event limit the session exceeded. Null for other causes.</summary>
        public int? BlockEventThreshold { get; set; }

        /// <summary>
        /// JSON-serialized <see cref="System.Collections.Generic.List{T}"/> of <see cref="ServerAction"/>
        /// pending delivery to the agent. Empty string when no actions are queued.
        /// The Ingest function reads this alongside the session's status fields (no extra I/O),
        /// attaches the actions to the response, and clears the column via a merge.
        /// </summary>
        public string PendingActionsJson { get; set; } = string.Empty;

        /// <summary>
        /// When the first pending action was queued. Used for TTL and staleness detection —
        /// maintenance can purge actions older than a threshold to prevent zombie signals
        /// on long-dead sessions.
        /// </summary>
        public DateTime? PendingActionsQueuedAt { get; set; }

        /// <summary>
        /// Compact JSON snapshot of "last known session state" written by the maintenance
        /// 5h-timeout sweep when a session graduates to terminal Failed (Hybrid User-Driven
        /// completion-gap fix, 2026-05-01). Captures the canonical lifecycle anchors —
        /// last ESP phase, desktop arrival, Hello policy, AAD-join state, missing signals —
        /// so operators don't have to scroll through hundreds of events to reconstruct
        /// where a stuck session was when the watchdog fired. Empty / null on
        /// healthy-completion paths and on sessions that predate the field. Built by
        /// <see cref="AutopilotMonitor.Functions.Services.FailureSnapshotBuilder"/>.
        /// </summary>
        public string FailureSnapshotJson { get; set; } = string.Empty;

        /// <summary>
        /// Cascade-delete state-machine value (Plan §1 P7 / PR3). One of
        /// <see cref="AutopilotMonitor.Shared.Models.Deletion.SessionDeletionState"/> constants.
        /// Empty / null means no cascade in flight (legacy rows; treated as <c>None</c>).
        /// Written to the primary Sessions table only — the deletion CAS path does not sync
        /// SessionsIndex, so this is NOT part of the index mirror today and is read on the
        /// truth-served detail/guard paths. Mirroring it into SessionsIndex (so list/search can flag
        /// locked sessions) is a deferred follow-up.
        /// </summary>
        public string DeletionState { get; set; } = string.Empty;

        /// <summary>
        /// ULID of the in-flight cascade manifest when <see cref="DeletionState"/> is non-None.
        /// Used by the producer to detect concurrent re-enqueues (same ManifestId → resume,
        /// different ManifestId → 409 Conflict). Null otherwise.
        /// </summary>
        public string? PendingDeletionManifestId { get; set; }
    }

    /// <summary>
    /// Lightweight result for the global quick-search typeahead.
    /// </summary>
    public class QuickSearchResult
    {
        public string SessionId { get; set; } = string.Empty;
        public string SerialNumber { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public SessionStatus Status { get; set; }
        public DateTime StartedAt { get; set; }
        /// <summary>Which field matched the query: "sessionId", "serialNumber", or "deviceName".</summary>
        public string MatchedField { get; set; } = string.Empty;
    }

    /// <summary>
    /// Status of an enrollment session
    /// </summary>
    public enum SessionStatus
    {
        InProgress,
        Pending,      // WhiteGlove pre-provisioning complete, awaiting user enrollment
        Stalled,      // Agent reported no progress for >60 min, or backend sweep detected >2h silence. Non-terminal, can heal back to InProgress.
        Succeeded,
        Failed,
        Unknown,
        // Appended 2026-07-08 (tasks/enrollment-status-reclassification.md). New members
        // MUST stay appended so existing persisted ordinals never shift.
        AwaitingUser, // Device Setup (ESP DeviceSetup) fully succeeded but the user/Account-Setup
                      // phase has not completed and the agent went silent within the grace window.
                      // NON-TERMINAL: reconciles to Succeeded on a late completion, or graduates to
                      // Incomplete once SessionGraceHours elapses. NOT a failure.
        Incomplete    // Terminal, NON-FAILURE. The session never produced a terminal completion or
                      // failure signal and the grace window expired (or it went silent before Device
                      // Setup completed with no explicit failure). Excluded from the failure-rate
                      // denominator; surfaced to operators as "Incomplete".
    }

    /// <summary>
    /// Aggregated session counters for the dashboard stats cards.
    /// Computed server-side over a windowed scan of the SessionsIndex so the
    /// numbers don't drift with whatever the client happens to have paginated
    /// into memory.
    /// </summary>
    public class SessionStats
    {
        /// <summary>Window the windowed counters were computed over (matches request).</summary>
        public int Days { get; set; }

        /// <summary>InProgress sessions inside the window. Used for the "Active Sessions" card.</summary>
        public int ActiveCount { get; set; }

        /// <summary>Total sessions started inside the window.</summary>
        public int TotalLastNDays { get; set; }

        public int SucceededLastNDays { get; set; }
        public int FailedLastNDays { get; set; }

        /// <summary>
        /// Terminal, non-failure sessions in the window (tasks/enrollment-status-reclassification.md):
        /// the sweep saw no completion or explicit failure. Reported as the third headline bucket and
        /// deliberately excluded from <see cref="SuccessRatePct"/> (which is over Succeeded + Failed only).
        /// </summary>
        public int IncompleteLastNDays { get; set; }

        /// <summary>Pre-provisioned sessions in the window that wait for their user.</summary>
        public int PendingLastNDays { get; set; }
        public int StalledLastNDays { get; set; }
        public int AwaitingUserLastNDays { get; set; }

        /// <summary>
        /// Sessions without a known status. <see cref="ActiveCount"/> and the status counts add up to
        /// <see cref="TotalLastNDays"/>.
        /// </summary>
        public int OtherLastNDays { get; set; }

        /// <summary>
        /// Succeeded / (Succeeded + Failed) * 100, rounded. Zero when no terminal
        /// sessions are in the window (the card renders "0%" rather than NaN).
        /// </summary>
        public int SuccessRatePct { get; set; }

        /// <summary>Average duration of Succeeded sessions in the window, in minutes (rounded).
        /// Kept for API compatibility; the dashboard card leads with the median, which
        /// multi-hour outliers cannot drag around.</summary>
        public int AvgDurationMinutes { get; set; }

        /// <summary>Median duration in minutes over the same Succeeded population.</summary>
        public int MedianDurationMinutes { get; set; }

        /// <summary>90th-percentile duration in minutes over the same population — the tail signal.</summary>
        public int P90DurationMinutes { get; set; }

        /// <summary>Sessions whose StartedAt is on or after UTC midnight of the current day.</summary>
        public int TotalToday { get; set; }
        public int FailedToday { get; set; }

        /// <summary>UTC timestamp of when the snapshot was produced (server clock).</summary>
        public DateTime ComputedAt { get; set; }
    }

    /// <summary>
    /// A tracked IME version sighting. Permanent archive that survives data retention.
    /// </summary>
    [WireContract]
    public class ImeVersionHistoryEntry
    {
        public string Version { get; set; } = default!;
        public DateTime FirstSeenAt { get; set; }
        public string FirstSeenSessionId { get; set; } = string.Empty;
        public string FirstSeenTenantId { get; set; } = string.Empty;
        public DateTime LastSeenAt { get; set; }
        public int SessionCount { get; set; }

        /// <summary>
        /// UTC time of the first sighting from a tenant OTHER than <see cref="FirstSeenTenantId"/>;
        /// null while only the first-seen tenant has reported the version. A version is shown
        /// to ordinary tenant members only once it is corroborated this way or its installer
        /// was archived with a matching ProductVersion — a single tenant's devices (the least
        /// trusted principal) cannot publish a version to every other tenant on their own.
        /// </summary>
        public DateTime? CorroboratedAt { get; set; }

        /// <summary>
        /// Outcome of the automatic installer archiving (<c>ImeMsiArchiver</c>):
        /// <c>Archived</c>, <c>Queued</c> (re-queued by a later sighting) or a <c>Failed:*</c>
        /// status; null for versions sighted before the feature existed or while the first
        /// archive job is still queued. Like the FirstSeen* identifiers, the archive fields
        /// are only serialized for Global Admin callers.
        /// </summary>
        public string? MsiArchiveStatus { get; set; }

        /// <summary>UTC time of the last archive-status change (queue/attempt); drives the re-queue backoff.</summary>
        public DateTime? MsiArchiveUpdatedAt { get; set; }

        /// <summary>Blob path inside the <c>ime-archive</c> container, e.g. <c>1.104.102.0/IntuneWindowsAgent.msi</c>.</summary>
        public string? MsiArchiveBlobPath { get; set; }

        /// <summary>SHA-256 of the archived installer (hex, lowercase).</summary>
        public string? MsiSha256 { get; set; }

        /// <summary>Size of the archived installer in bytes.</summary>
        public long? MsiBytes { get; set; }

        /// <summary>Copy without the first-seen session identity; every other field is kept as is.</summary>
        public ImeVersionHistoryEntry WithoutFirstSeenIdentity()
        {
            var copy = (ImeVersionHistoryEntry)MemberwiseClone();
            copy.FirstSeenSessionId = string.Empty;
            copy.FirstSeenTenantId = string.Empty;
            return copy;
        }

        /// <summary>The URL the installer was downloaded from (CSP-reported or one of the distribution hosts).</summary>
        public string? MsiSourceUrl { get; set; }
    }

    /// <summary>
    /// Redacted IME version row served to non-global callers of <c>GET metrics/ime-versions</c>:
    /// the platform-wide rollout facts without the first-seen tenant/session identifiers or
    /// the archive columns (see <c>GetImeVersionHistoryFunction.BuildResponsePayload</c>).
    /// </summary>
    [WireContract]
    public class ImeVersionHistoryLeanEntry
    {
        public string Version { get; set; } = default!;
        public DateTime FirstSeenAt { get; set; }
        public DateTime LastSeenAt { get; set; }
        public int SessionCount { get; set; }
    }

    /// <summary>
    /// Result of recording one IME version sighting (<c>RecordImeVersionAsync</c>): whether
    /// the version is new to the fleet, plus the archive columns the ingest path needs to
    /// decide on a re-queue of the installer archive job without a second table read.
    /// </summary>
    public sealed class ImeVersionSighting
    {
        /// <summary>True when this sighting inserted the version (first fleet-wide sighting).</summary>
        public bool IsNew { get; set; }

        /// <summary>
        /// True when the reported string failed the version guard and nothing was written:
        /// no row, and the caller must emit no ops event and queue no archive job for it.
        /// </summary>
        public bool Rejected { get; set; }

        /// <summary>Current <c>MsiArchiveStatus</c> of the row (null when new or never archived).</summary>
        public string? MsiArchiveStatus { get; set; }

        /// <summary>Current <c>MsiArchiveUpdatedAt</c> of the row (null when new or never touched).</summary>
        public DateTime? MsiArchiveUpdatedAt { get; set; }
    }

    // -------------------------------------------------------------------------------------
    // Typed wire DTOs for the Sessions function folder (anonymous-object → typed migration).
    // Envelope classes implement IApiResponse; nested item classes stay flat and carry no
    // marker interface. Property declaration order IS the JSON key order.
    // -------------------------------------------------------------------------------------

    /// <summary>
    /// Paged session listing envelope shared by GetSessions and GetAllSessions (identical wire shape).
    /// </summary>
    // Declaration order == wire order.
    public class SessionListResponse : IApiResponse
    {
        public bool Success { get; set; }
        public int Count { get; set; }
        public IReadOnlyList<SessionSummary> Sessions { get; set; } = default!;
        /// <summary>Absent when there is no further page.</summary>
        public string? NextLink { get; set; }
    }

    /// <summary>
    /// SearchSessions and SearchSessionsByEvent envelope. <see cref="Sessions"/> carries full
    /// <see cref="SessionSummary"/> items, or dictionary projections of them when the caller passed
    /// a <c>fields=</c> subset.
    /// </summary>
    // Declaration order == wire order.
    public class SearchSessionsResponse : IApiResponse
    {
        public bool Success { get; set; }
        public int Count { get; set; }
        [ProjectedItems(typeof(SessionSummary))]
        public IReadOnlyList<object> Sessions { get; set; } = default!;
        /// <summary>Absent when there is no further page.</summary>
        public string? NextLink { get; set; }
        /// <summary>
        /// True when the server ended this page early because its scan budget was spent before
        /// <c>pageSize</c> matches were found. Nothing is lost: every match up to the cursor is on
        /// this page and <see cref="NextLink"/> resumes exactly where the scan stopped. Absent on a
        /// page that filled or drained normally.
        /// </summary>
        public bool? Partial { get; set; }
    }

    /// <summary>
    /// SearchSessionsByCve envelope. Each <see cref="Sessions"/> item is a session row plus the key
    /// <c>cve</c> (a <see cref="Vulnerability.CveSessionExposure"/>: this CVE on that session as the
    /// CVE index recorded it): the full <see cref="SessionSummary"/> with <c>cve</c> appended, or a
    /// dictionary projection when the caller passed a <c>fields=</c> subset, which carries
    /// <c>cve</c> only when the subset names it.
    /// </summary>
    // Declaration order == wire order.
    public class CveSessionListResponse : IApiResponse
    {
        public bool Success { get; set; }
        public int Count { get; set; }
        [ProjectedItems(typeof(SessionSummary))]
        public IReadOnlyList<object> Sessions { get; set; } = default!;
        /// <summary>Absent when there is no further page.</summary>
        public string? NextLink { get; set; }
        /// <summary>
        /// True when the server ended this page early because its scan budget was spent before
        /// <c>pageSize</c> matches were found. Nothing is lost: every match up to the cursor is on
        /// this page and <see cref="NextLink"/> resumes exactly where the scan stopped. Absent on a
        /// page that filled or drained normally.
        /// </summary>
        public bool? Partial { get; set; }
    }

    /// <summary>Dashboard stats envelope shared by GetSessionStats and GetAllSessionStats.</summary>
    // Declaration order == wire order.
    public class SessionStatsResponse : IApiResponse
    {
        public bool Success { get; set; }
        public SessionStats Stats { get; set; } = default!;
    }

    /// <summary>Single-session detail envelope (GetSession).</summary>
    // Declaration order == wire order.
    public class GetSessionResponse : IApiResponse
    {
        public bool Success { get; set; }
        public SessionSummary Session { get; set; } = default!;
        /// <summary>
        /// Platform-role callers only: true when the session's tenant withdrew detection-improvement analysis,
        /// so this read serves that tenant's support case only. Absent for every other caller and tenant.
        /// </summary>
        public bool? TenantDetectionImprovementOptOut { get; set; }
        /// <summary>
        /// The session's peer benchmark group (<see cref="PeerBenchmarkGroups"/>), for the comparison hint on
        /// the session page. Absent for a virtual machine and when the caller does not see the peer benchmark.
        /// </summary>
        public string? PeerBenchmarkGroup { get; set; }
    }

    /// <summary>
    /// Session events envelope (GetSessionEvents, paginated and unpaginated paths).
    /// <see cref="Events"/> carries full <see cref="EnrollmentEvent"/> items, or dictionary
    /// projections of them when the caller passed a <c>fields=</c> subset.
    /// </summary>
    // Declaration order == wire order.
    public class GetSessionEventsResponse : IApiResponse
    {
        public bool Success { get; set; }
        public string SessionId { get; set; } = default!;
        public int Count { get; set; }
        [ProjectedItems(typeof(EnrollmentEvent))]
        public IReadOnlyList<object> Events { get; set; } = default!;
        /// <summary>Absent on the unpaginated path and when there is no further page.</summary>
        public string? NextLink { get; set; }
        /// <summary>
        /// True when the server ended this filtered page early because its scan budget was spent before
        /// <c>pageSize</c> matching events were found. Nothing is lost: every match up to the cursor is on
        /// this page and <see cref="NextLink"/> resumes exactly where the scan stopped. Absent on a
        /// page that filled or drained normally, and on unfiltered pages.
        /// </summary>
        public bool? Partial { get; set; }
    }

    /// <summary>Cross-tenant listing of sessions in a cascade-deletion state (GetSessionDeletionsList).</summary>
    // Declaration order == wire order.
    public class GetSessionDeletionsListResponse : IApiResponse
    {
        public bool Success { get; set; }
        public string State { get; set; } = default!;
        /// <summary>Echo of the request filter; absent unless the caller passed it.</summary>
        public int? StrandedSinceMinutes { get; set; }
        public int Count { get; set; }
        public IReadOnlyList<SessionDeletionListItem> Sessions { get; set; } = default!;
    }

    /// <summary>One session row in a cascade-deletion state (GetSessionDeletionsList).</summary>
    // Declaration order == wire order.
    public class SessionDeletionListItem
    {
        public string TenantId { get; set; } = default!;
        public string SessionId { get; set; } = default!;
        public string DeletionState { get; set; } = default!;
        public string ManifestId { get; set; } = default!;
        /// <summary>Row timestamp, pre-formatted round-trip ("o").</summary>
        public string Timestamp { get; set; } = default!;
        public int AgeMinutes { get; set; }
    }

    /// <summary>Per-tenant deletion-manifest tree envelope (GetTenantDeletionManifests).</summary>
    // Declaration order == wire order.
    public class GetTenantDeletionManifestsResponse : IApiResponse
    {
        public bool Success { get; set; }
        public string TenantId { get; set; } = default!;
        /// <summary>Echo of the optional sessionId filter; absent when not passed.</summary>
        public string? SessionFilter { get; set; }
        public int SessionCount { get; set; }
        public int ManifestCount { get; set; }
        public IReadOnlyList<TenantDeletionManifestSessionNode> Sessions { get; set; } = default!;
    }

    /// <summary>One session grouping in the deletion-manifest tree (GetTenantDeletionManifests).</summary>
    // Declaration order == wire order.
    public class TenantDeletionManifestSessionNode
    {
        public string SessionId { get; set; } = default!;
        public int ManifestCount { get; set; }
        /// <summary>Newest manifest timestamp under this session, pre-formatted round-trip ("o").</summary>
        public string LatestManifestUtc { get; set; } = default!;
        public IReadOnlyList<TenantDeletionManifestItem> Manifests { get; set; } = default!;
    }

    /// <summary>One manifest blob under a session (GetTenantDeletionManifests).</summary>
    // Declaration order == wire order.
    public class TenantDeletionManifestItem
    {
        public string ManifestId { get; set; } = default!;
        public long SizeBytes { get; set; }
        /// <summary>Blob last-modified, pre-formatted round-trip ("o").</summary>
        public string LastModifiedUtc { get; set; } = default!;
    }

    /// <summary>Tenants that have at least one deletion-manifest blob (GetTenantsWithDeletionManifests).</summary>
    // Declaration order == wire order.
    public class GetTenantsWithDeletionManifestsResponse : IApiResponse
    {
        public bool Success { get; set; }
        public int Count { get; set; }
        public IReadOnlyList<string> TenantIds { get; set; } = default!;
    }

    /// <summary>Typeahead quick-search envelope (QuickSearchSessions).</summary>
    // Declaration order == wire order.
    public class QuickSearchSessionsResponse : IApiResponse
    {
        public bool Success { get; set; }
        public int Count { get; set; }
        public IReadOnlyList<QuickSearchResult> Results { get; set; } = default!;
    }

    /// <summary>Dry-run cascade-delete preview envelope (GetSessionDeletePreview, mode=summary).</summary>
    // Declaration order == wire order.
    public class GetSessionDeletePreviewResponse : IApiResponse
    {
        public bool Success { get; set; }
        /// <summary>Always <c>"summary"</c> — full/download modes bypass the JSON envelope.</summary>
        public string Mode { get; set; } = default!;
        /// <summary>Operator hint when a cascade is already in flight; absent otherwise.</summary>
        public string? InFlightHint { get; set; }
        public Dictionary<string, int> PreflightCounts { get; set; } = default!;
        /// <summary>Up to five sample row keys per table/step.</summary>
        public Dictionary<string, List<DeletionRowKeySample>> SampleKeys { get; set; } = default!;
        public long EstimatedRowCount { get; set; }
        /// <summary>-1 when the size estimation itself failed.</summary>
        public long EstimatedSnapshotBytes { get; set; }
        public long BuilderDurationMs { get; set; }
        public string SchemaHash { get; set; } = default!;
        public string ManifestId { get; set; } = default!;
    }

    /// <summary>One sampled table row key (delete preview / stored manifest summary).</summary>
    // Declaration order == wire order.
    public class DeletionRowKeySample
    {
        public string Pk { get; set; } = default!;
        public string Rk { get; set; } = default!;
    }

    /// <summary>Stored cascade-delete snapshot summary envelope (GetSessionDeletionManifest, mode=summary).</summary>
    // Declaration order == wire order.
    public class GetSessionDeletionManifestResponse : IApiResponse
    {
        public bool Success { get; set; }
        /// <summary>Always <c>"summary"</c> — full/download modes bypass the JSON envelope.</summary>
        public string Mode { get; set; } = default!;
        /// <summary>Always <c>"stored"</c> (vs the delete-preview's freshly built manifest).</summary>
        public string Source { get; set; } = default!;
        public string ManifestId { get; set; } = default!;
        public string SchemaHash { get; set; } = default!;
        public string SnapshotSha256 { get; set; } = default!;
        public long EstimatedRowCount { get; set; }
        public long EstimatedSnapshotBytes { get; set; }
        public Dictionary<string, int> PreflightCounts { get; set; } = default!;
        /// <summary>Up to five sample row keys per table/step.</summary>
        public Dictionary<string, List<DeletionRowKeySample>> SampleKeys { get; set; } = default!;
        /// <summary>Absent while no progress blob exists yet (Preparing phase) or it could not be read.</summary>
        public SessionDeletionProgressWire? Progress { get; set; }
    }

    /// <summary>Worker progress projection nested in <see cref="GetSessionDeletionManifestResponse"/>.</summary>
    // Declaration order == wire order.
    public class SessionDeletionProgressWire
    {
        public string SnapshotSha256 { get; set; } = default!;
        public HashSet<int> CompletedStepOrders { get; set; } = default!;
        public bool VerificationDone { get; set; }
        public bool TombstoneStarted { get; set; }
        public DateTime? CompletedAt { get; set; }
        public int AggregateDecrementsApplied { get; set; }
        public int RestoreReIncrementsApplied { get; set; }
        public string? LastFailureType { get; set; }
        public string? LastFailureMessage { get; set; }
        /// <summary>The verifier's OBSERVED residual count, capped at the sample size (lower bound at the cap).</summary>
        public int? LastObservedResidualCount { get; set; }
        public string? LastResidualSampleJson { get; set; }
    }

    /// <summary>Server-action queue acknowledgement (QueueSessionAction, 202 Accepted).</summary>
    // Declaration order == wire order.
    public class QueueSessionActionResponse : IApiResponse
    {
        public bool Success { get; set; }
        public string Message { get; set; } = default!;
        /// <summary>Server-stamped enqueue time (UTC).</summary>
        public DateTime QueuedAt { get; set; }
    }
}
