using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Vulnerability;
using AutopilotMonitor.Shared.Pagination;

namespace AutopilotMonitor.Shared.DataAccess
{
    /// <summary>
    /// Repository for session and event data.
    /// Covers: Sessions, SessionsIndex, Events tables.
    /// </summary>
    public interface ISessionRepository
    {
        // --- Session CRUD ---
        /// <param name="serverFacts">What the backend established about the device (validator, Autopilot registration) — never taken from the agent's body.</param>
        /// <param name="ownerToStamp">SESSION-OWNER-BINDING: owner to bind the row to; null preserves the existing binding.</param>
        Task<bool> StoreSessionAsync(SessionRegistration registration, SessionServerFacts serverFacts, SessionOwner? ownerToStamp = null);
        /// <summary>SESSION-OWNER-BINDING: Merge-stamps the owner onto an existing row (ingest claim / rebind). Throws on storage failure.</summary>
        Task UpdateSessionOwnerAsync(string tenantId, string sessionId, SessionOwner owner);
        Task<SessionSummary?> GetSessionAsync(string tenantId, string sessionId);
        /// <summary>
        /// The ingest slice of the session row (<see cref="SessionIngestSnapshot"/>), read projected
        /// to its columns; null when the row is missing or unreadable. The signal-only upload reads
        /// its control signals (AdminMarkedAction, pending ServerActions) through this instead of a
        /// full <see cref="GetSessionAsync"/>.
        /// </summary>
        Task<SessionIngestSnapshot?> GetSessionIngestSnapshotAsync(string tenantId, string sessionId);
        /// <summary>
        /// Resolves the tenantId owning <paramref name="sessionId"/> — point-read on the
        /// SessionTenantLookup table with a legacy SessionsIndex-scan fallback that self-heals
        /// the lookup row. Null when the session is unknown. Used for global-scope cross-tenant
        /// session access when tenantId is not supplied (see RequestContextExtensions.ResolveSessionScopeAsync).
        /// </summary>
        Task<string?> ResolveSessionTenantIdAsync(string sessionId);
        /// <summary>
        /// Returns all sessions for <paramref name="tenantId"/> newest-first.
        /// Optional <paramref name="days"/> scopes to the last N days. No row cap —
        /// drains the underlying paged scan; for large tenants prefer
        /// <see cref="GetSessionsPageAsync"/>.
        /// </summary>
        Task<List<SessionSummary>> GetSessionsAsync(string tenantId, int? days = null);

        /// <summary>
        /// Cross-tenant variant of <see cref="GetSessionsAsync"/> (Global Admin).
        /// <paramref name="tenantIdFilter"/> optionally restricts to a single tenant.
        /// <paramref name="allowedTenantIds"/> (when non-null) bounds the cross-tenant fan-out to that
        /// subset — used by delegated ("MSP") callers so the aggregate covers only their managed tenants.
        /// </summary>
        Task<List<SessionSummary>> GetAllSessionsAsync(
            string? tenantIdFilter = null, int? days = null, IReadOnlyCollection<string>? allowedTenantIds = null);

        /// <summary>
        /// Reads a single page of sessions for <paramref name="tenantId"/>, newest-first
        /// (SessionsIndex inverted-tick RowKey order). The opaque <c>NextRawToken</c>
        /// on the returned <see cref="RawPage{T}"/> is the Azure-Tables continuation
        /// the function layer wraps with the wire envelope. Optional <paramref name="days"/>
        /// scopes to the last N days via RowKey range; <c>null</c> means all time.
        /// </summary>
        Task<RawPage<SessionSummary>> GetSessionsPageAsync(
            string tenantId, int? days, int pageSize, string? continuation);

        /// <summary>
        /// True when <paramref name="tenantId"/> holds at least one session (SessionsIndex, with the
        /// same primary-table fallback as <see cref="GetSessionsPageAsync"/>). Strict: storage failures
        /// PROPAGATE — the page read answers an empty list on failure, which would read as "no sessions".
        /// </summary>
        Task<bool> HasAnySessionStrictAsync(string tenantId);

        /// <summary>
        /// Cross-tenant variant of <see cref="GetSessionsPageAsync"/> (Global Admin).
        /// <paramref name="tenantIdFilter"/> optionally restricts to a single tenant.
        /// <paramref name="allowedTenantIds"/> (when non-null) bounds the cross-tenant fan-out to that
        /// subset — used by delegated ("MSP") callers so the aggregate covers only their managed tenants.
        /// </summary>
        /// <param name="select">Optional column projection for the SessionsIndex scan. <c>null</c>
        /// returns the full mirror row (every existing caller). Aggregation paths pass a narrow
        /// set so a 2000-session window doesn't materialize the ~40-column row per session.</param>
        /// <param name="hiddenTenantIds">Tenants the cross-tenant fan-out leaves out, so a page still holds
        /// <paramref name="pageSize"/> sessions (detection-improvement opt-out on a platform-scope read).</param>
        Task<RawPage<SessionSummary>> GetAllSessionsPageAsync(
            string? tenantIdFilter, int? days, int pageSize, string? continuation,
            IReadOnlyCollection<string>? allowedTenantIds = null,
            IEnumerable<string>? select = null,
            IReadOnlyCollection<string>? hiddenTenantIds = null,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Server-side aggregation for the dashboard stats cards (per-tenant scope).
        /// Drains the SessionsIndex for the last <paramref name="days"/> days and computes
        /// counts in a single pass — the client never derives these from a paginated list.
        /// </summary>
        Task<SessionStats> GetSessionStatsAsync(string tenantId, int days);

        /// <summary>
        /// Cross-tenant variant of <see cref="GetSessionStatsAsync"/> (Global Admin).
        /// <paramref name="tenantIdFilter"/> optionally restricts to a single tenant
        /// (routes through the per-tenant index for cheaper scan).
        /// <paramref name="allowedTenantIds"/> (when non-null) bounds the aggregate to that subset
        /// — used by delegated ("MSP") callers so the cards cover only their managed tenants.
        /// </summary>
        Task<SessionStats> GetAllSessionStatsAsync(
            string? tenantIdFilter, int days, IReadOnlyCollection<string>? allowedTenantIds = null);

        // --- Session Updates ---
        /// <summary>
        /// Single status-write seam. <paramref name="verdictPath"/> is REQUIRED: every writer names
        /// the code path that produced the status (<see cref="VerdictPaths"/>), stamped for all
        /// statuses so the verdict calibration aggregate can count each path. Overriding a prior
        /// verdict preserves it in PriorStatus/PriorVerdictPath.
        /// </summary>
        Task<bool> UpdateSessionStatusAsync(
            string tenantId, string sessionId, SessionStatus status, string verdictPath,
            EnrollmentPhase? currentPhase = null, string? failureReason = null,
            DateTime? completedAt = null, DateTime? earliestEventTimestamp = null,
            DateTime? latestEventTimestamp = null, bool? isPreProvisioned = null,
            bool? isUserDriven = null, DateTime? resumedAt = null,
            DateTime? stalledAt = null, bool clearStalledAt = false, bool clearFailureReason = false,
            string? failureSource = null, string? adminMarkedAction = null,
            string? failureSnapshotJson = null, bool allowTerminalReclassification = false,
            bool espSoftFailure = false, string? completionSource = null);
        /// <summary>
        /// Increments per-session counters via read-modify-write. The read is projected to the
        /// ingest slice of the row and its post-merge values come back as a
        /// <see cref="SessionIngestSnapshot"/> (the RMW read with the applied increments) so
        /// hot-path callers can skip a follow-up read; null when the row is missing or the update
        /// could not be applied (caller falls back to its own <see cref="GetSessionAsync"/>).
        /// <paramref name="upload"/> (the batch's stored events) feeds the session's server-time
        /// tracker in the same write (StartedAtServer / ResumedAtServer while the session runs).
        /// </summary>
        Task<SessionIngestSnapshot?> IncrementSessionEventCountAsync(
            string tenantId, string sessionId, int increment,
            DateTime? earliestEventTimestamp = null, DateTime? latestEventTimestamp = null,
            EnrollmentPhase? currentPhase = null,
            int platformScriptIncrement = 0, int remediationScriptIncrement = 0,
            int rebootIncrement = 0, IReadOnlyList<EnrollmentEvent>? upload = null);
        /// <summary>
        /// Reconciles the stored EventCount and RebootCount with the authoritative row counts
        /// from the Events table (rows dedupe on deterministic RowKeys; the read-modify-write
        /// increments do not). Call as the last counter write on terminal ingest batches.
        /// Once the session has its CompletedAt, the same scan sets the server-clock twins
        /// (StartedAtServer / ResumedAtServer / CompletedAtServer) from the full event stream.
        /// Returns the per-source timestamp-delta samples collected during the same partition
        /// scan (input to the CMTrace time-skew tripwire), or null when the scan failed.
        /// </summary>
        Task<SessionSkewScan?> ReconcileSessionCountersAsync(string tenantId, string sessionId);

        /// <summary>
        /// Bounded histogram of the sourceOffsetOrigin provenance values over a session's
        /// IME-derived events ("bias" / "line-anchored" / "reader-zone-fallback"). Read only
        /// on the CMTrace skew tripwire's suspicion path; fail-soft (empty map on error).
        /// </summary>
        Task<Dictionary<string, int>> GetImeOffsetOriginHistogramAsync(string tenantId, string sessionId, int maxRows = 500);
        Task UpdateSessionDiagnosticsBlobAsync(
            string tenantId, string sessionId, string blobName, string? destination = null);
        Task SetSessionPreProvisionedAsync(string tenantId, string sessionId, bool isPreProvisioned,
            SessionStatus? status = null, bool? isUserDriven = null, string? verdictPath = null);
        Task UpdateSessionGeoAsync(string tenantId, string sessionId,
            string? country, string? region, string? city, string? loc, string? asn, string? asOrg);
        /// <summary>
        /// Stamps the session's IME agent version. Returns true when the session's stored
        /// version actually changed (first report, or a different version) — the signal that
        /// makes this session count as ONE sighting in the global version history. False when
        /// the session already carries this version (re-sent event) or the row is absent
        /// (tombstoned / never registered); a storage failure other than 404 counts as changed
        /// so a transient error never drops a genuine sighting.
        /// </summary>
        Task<bool> UpdateSessionImeAgentVersionAsync(string tenantId, string sessionId, string version);
        /// <summary>
        /// Persists the session-wide average agent→backend HTTP latency derived from the
        /// cumulative counters of the latest <c>agent_metrics_snapshot</c>. Last-write-wins
        /// (cumulative counters make replays idempotent); fail-soft like the other
        /// supplementary-field updaters.
        /// </summary>
        Task UpdateSessionNetworkLatencyAsync(string tenantId, string sessionId,
            double avgLatencyMs, int requestCount);
        /// <summary>
        /// Persists the active network connection type ("WiFi" or "Ethernet") from the
        /// latest <c>network_interface_info</c> event. Last-write-wins; fail-soft like
        /// the other supplementary-field updaters.
        /// </summary>
        Task UpdateSessionConnectionTypeAsync(string tenantId, string sessionId,
            string connectionType);

        // --- Server→Agent Actions ---
        /// <summary>
        /// Queues a <see cref="ServerAction"/> for delivery on the next ingest call.
        /// Dedup-by-Type: queueing the same action type twice replaces the existing entry
        /// while preserving the earliest QueuedAt for TTL purposes.
        /// </summary>
        Task<bool> QueueServerActionAsync(string tenantId, string sessionId, ServerAction action);

        /// <summary>
        /// Reads the pending-action queue and atomically clears it for delivery on the ingest response.
        /// At-least-once delivery semantics: concurrent callers may both observe the same actions.
        /// </summary>
        Task<List<ServerAction>> FetchAndClearPendingActionsAsync(string tenantId, string sessionId);

        // --- Excessive-Event Detection ---
        /// <summary>
        /// Returns sessions in <paramref name="tenantId"/> that store more than <paramref name="threshold"/>
        /// events, signals or decision transitions. Used by maintenance to find runaway candidates; the
        /// stored counters can overcount, so the caller recounts the events before acting on them.
        /// </summary>
        Task<List<RunawaySessionCandidate>> GetRunawaySessionCandidatesAsync(string tenantId, int threshold);

        /// <summary>
        /// Marks the session as already-alerted so maintenance only emits one ops event per runaway session.
        /// </summary>
        Task MarkExcessiveEventsAlertedAsync(string tenantId, string sessionId);

        /// <summary>
        /// Writes the block record onto the session (Sessions + SessionsIndex). A later record replaces
        /// an earlier one. Returns false when the write failed; failures are logged, never thrown.
        /// </summary>
        Task<bool> RecordSessionBlockAsync(string tenantId, string sessionId, SessionBlockRecord record);

        /// <summary>
        /// Open (non-terminal: Pending / InProgress / Stalled / AwaitingUser) sessions of the same
        /// physical device, identified by SerialNumber within the tenant partition. Narrow
        /// projection — used by the registration supersede pass to resolve orphaned predecessor
        /// sessions when a device re-registers under a new session id
        /// (misclassification audit 2026-07-16: WhiteGlove Part 2 under a fresh id left the
        /// Part-1 row Pending forever).
        /// </summary>
        Task<List<SessionSummary>> GetOpenSessionsForDeviceAsync(string tenantId, string serialNumber);

        /// <summary>
        /// Certificate identities (Sessions.OwnerDeviceId, lower-case Intune device id GUIDs) the
        /// device with this serial has registered sessions under, newest session first, distinct,
        /// capped at <paramref name="max"/>. Serial matched case-insensitively (as stored + upper
        /// variant). Feeds the block alias rows so a block placed by serial also matches the
        /// device's certificate identity. Fail-soft: empty list on storage errors.
        /// </summary>
        Task<IReadOnlyList<string>> GetOwnerDeviceIdsForSerialAsync(string tenantId, string serialNumber, int max = 5);

        /// <summary>
        /// Newest session (by StartedAt) whose serial equals <paramref name="serialNumber"/>
        /// (as stored, or its upper-case form). Server-side filtered SessionsIndex partition query
        /// — no page horizon, unlike the newest-N listing. Null when none. Fail-soft.
        /// </summary>
        Task<string?> FindNewestSessionIdBySerialAsync(string tenantId, string serialNumber);

        /// <summary>Same as <see cref="FindNewestSessionIdBySerialAsync"/> keyed on DeviceName.</summary>
        Task<string?> FindNewestSessionIdByDeviceNameAsync(string tenantId, string deviceName);

        /// <summary>
        /// Per serial, the latest <c>LastIngestAt</c> (server time) of its certificate-authenticated
        /// sessions started on or after <paramref name="startedSince"/>, keyed by the serial trimmed
        /// and lower-cased. Bootstrap-validated sessions prove no client certificate and do not
        /// count. Serial matched as stored or upper-cased. Fail-soft: null when a query failed.
        /// </summary>
        Task<IReadOnlyDictionary<string, DateTime>?> GetLastCertificateIngestBySerialAsync(
            string tenantId, IReadOnlyCollection<string> serialNumbers, DateTime startedSince);

        // --- IME Version History ---

        /// <summary>
        /// Records one sighting: inserts the version (IsNew) or bumps LastSeenAt/SessionCount.
        /// Also returns the row's archive status/timestamp so the caller can decide on an
        /// installer-archive re-queue without a second read. Fail-soft on the merge path.
        /// </summary>
        Task<ImeVersionSighting> RecordImeVersionAsync(string version, string tenantId, string sessionId);
        Task<List<ImeVersionHistoryEntry>> GetImeVersionHistoryAsync();

        /// <summary>
        /// Merges the installer-archiving outcome (<c>ImeMsiArchiver</c>) into the version's
        /// <c>ImeVersionHistory</c> row and stamps <c>MsiArchiveUpdatedAt</c>. Fail-soft:
        /// storage errors are logged, never thrown. Blob path / hash / size / URL are only
        /// written on success (null leaves them absent).
        /// </summary>
        Task UpdateImeVersionArchiveInfoAsync(
            string version, string status, string? blobPath, string? sha256, long? sizeBytes, string? sourceUrl);

        // --- Events ---
        Task<bool> StoreEventAsync(EnrollmentEvent evt);
        Task<List<EnrollmentEvent>> StoreEventsBatchAsync(List<EnrollmentEvent> events);
        Task<List<EnrollmentEvent>> GetSessionEventsAsync(string tenantId, string sessionId, int maxResults = 1000);
        /// <summary>
        /// Strict variant of <see cref="GetSessionEventsAsync"/>: storage failures PROPAGATE
        /// instead of degrading to an empty list. Queue-worker paths (rule analysis,
        /// vulnerability correlation) require this so a transient read failure is retried via
        /// visibility timeout instead of silently producing an empty analysis.
        /// </summary>
        Task<List<EnrollmentEvent>> GetSessionEventsStrictAsync(string tenantId, string sessionId, int maxResults = 1000);
        Task<List<EnrollmentEvent>> GetSessionEventsByTypeAsync(string tenantId, string sessionId, string eventType, int maxResults = 200);
        /// <summary>
        /// Multi-type sibling of <see cref="GetSessionEventsByTypeAsync"/>: one server-side OData
        /// query matching ANY of <paramref name="eventTypes"/>, with an optional column
        /// <paramref name="select"/> projection. Built for the metrics aggregation paths that only
        /// need a handful of periodic event types out of a session's full partition.
        /// <paramref name="maxResults"/> is enforced as a hard cap (the query stops draining pages
        /// once reached), unlike the single-type variant where it only sizes the storage page.
        /// </summary>
        Task<List<EnrollmentEvent>> GetSessionEventsByTypesAsync(
            string tenantId, string sessionId, IReadOnlyCollection<string> eventTypes,
            IEnumerable<string>? select = null, int maxResults = 2000);

        /// <summary>
        /// Reads a single page of session events. The returned <see cref="RawPage{T}"/>
        /// carries the underlying store's opaque continuation token for the next page,
        /// or <c>null</c> when the page just read was the last. Items in each page are
        /// sorted by <c>Sequence</c> ascending; cross-page ordering follows the table's
        /// RowKey iteration (Timestamp+Sequence) and may diverge from strict Sequence
        /// order across clock-jump windows — consumers stitching multiple pages should
        /// re-sort by <c>Sequence</c> after merging.
        /// </summary>
        Task<RawPage<EnrollmentEvent>> GetSessionEventsPageAsync(
            string tenantId, string sessionId, int pageSize, string? continuation);

        /// <summary>
        /// One page of the session events that <paramref name="keep"/> accepts, filled to
        /// <paramref name="pageSize"/> from as many store pages as it takes within a per-call budget
        /// (<see cref="RawPage{T}.Partial"/> when the budget ended it first). Items in each page are
        /// sorted by <c>Sequence</c> like <see cref="GetSessionEventsPageAsync"/>; the continuation is a
        /// scan cursor, not a store token.
        /// </summary>
        Task<RawPage<EnrollmentEvent>> GetSessionEventsScanPageAsync(
            string tenantId, string sessionId, Func<EnrollmentEvent, bool> keep, int pageSize, string? continuation);

        // --- Raw (literal-row) reads ---
        // These power the deliberately-unenriched /api/raw/* tools: they return the stored
        // Azure-Table columns verbatim (as plain dictionaries — no DTO mapping, no error-code
        // enrichment) so the "raw" tools honour their name. The enriched equivalents are
        // SearchSessionsPageAsync / GetSessionEvents*Async above.

        /// <summary>
        /// Literal-row sibling of <see cref="SearchSessionsPageAsync"/>: same filter + pagination
        /// semantics, but yields the raw <c>SessionsIndex</c> rows (every stored column, PascalCase,
        /// incl. PartitionKey/RowKey/Timestamp) instead of curated <see cref="SessionSummary"/> DTOs.
        /// </summary>
        /// <param name="hiddenTenantIds">Tenants whose rows the search skips while it fills the page
        /// (detection-improvement opt-out on a platform-scope read); empty skips none.</param>
        Task<RawPage<IReadOnlyDictionary<string, object?>>> SearchSessionsRawPageAsync(
            string? tenantId, SessionSearchFilter filter, int pageSize, string? continuation,
            IReadOnlyCollection<string> hiddenTenantIds);

        /// <summary>
        /// Literal-row sibling of <see cref="GetSessionEventsPageAsync"/>: yields the raw
        /// <c>Events</c> rows for a session (DataJson as the stored string, Severity/Phase as the
        /// stored ints) instead of mapped <see cref="EnrollmentEvent"/> objects. Items are ordered
        /// by Sequence ascending.
        /// </summary>
        Task<RawPage<IReadOnlyDictionary<string, object?>>> GetSessionEventsRawPageAsync(
            string tenantId, string sessionId, int pageSize, string? continuation);

        /// <summary>
        /// Literal-row sibling of <see cref="GetSessionEventsByTypeAsync"/>: yields raw
        /// <c>Events</c> rows of one event type for a session, ordered by Sequence ascending.
        /// </summary>
        Task<List<IReadOnlyDictionary<string, object?>>> GetSessionEventsRawByTypeAsync(
            string tenantId, string sessionId, string eventType, int maxResults = 200,
            DateTime? occurredAfterUtc = null, DateTime? occurredBeforeUtc = null);

        /// <summary>
        /// One page of the <c>EventTypeIndex</c> walk as (tenantId, sessionId) pairs — the
        /// candidate sessions for a cross-session event query, newest session first: in one tenant
        /// (<paramref name="tenantId"/> set) from its partition, without one merged over the
        /// enrolled tenants. <paramref name="writtenAfterUtc"/> adds a server-side
        /// <c>Timestamp ge</c> clause on the index row's write time — a cheap superset
        /// pre-filter (the caller keeps the exact event-time filter).
        /// </summary>
        Task<RawPage<EventTypeIndexEntry>> GetEventTypeIndexPageAsync(
            string? tenantId, string eventType, string? source, string? severity,
            DateTime? writtenAfterUtc, int pageSize, string? continuation);

        // --- Search ---
        /// <param name="hiddenTenantIds">Tenants whose rows the scan skips (detection-improvement opt-out on a
        /// platform-scope search); null or empty skips none.</param>
        Task<List<QuickSearchResult>> QuickSearchSessionsAsync(
            string? tenantId, string query, int limit = 10, IReadOnlyCollection<string>? hiddenTenantIds = null);

        /// <summary>
        /// Session search behind the <c>/api/search/sessions</c> + <c>/api/global/search/sessions</c>
        /// endpoints, paged by <paramref name="pageSize"/> + <paramref name="continuation"/>. Newest session
        /// first, across the tenants too when <paramref name="tenantId"/> is null; a search by device properties
        /// or free text over all tenants comes tenant by tenant.
        /// </summary>
        /// <param name="hiddenTenantIds">Tenants whose rows the search skips while it fills the page
        /// (detection-improvement opt-out on a platform-scope read); empty skips none.</param>
        Task<RawPage<SessionSummary>> SearchSessionsPageAsync(
            string? tenantId, SessionSearchFilter filter, int pageSize, string? continuation,
            IReadOnlyCollection<string> hiddenTenantIds);
        /// <summary>
        /// Sessions that hold an event type, from the <c>EventTypeIndex</c>: each page holds
        /// <paramref name="pageSize"/> sessions unless the per-call budget ends it first
        /// (<see cref="RawPage{T}.Partial"/>), and the continuation drains the rest. Newest session first,
        /// across the tenants too when <paramref name="tenantId"/> is null.
        /// </summary>
        /// <param name="startedAfter">Earliest start of a session, included; null = no bound.</param>
        /// <param name="startedBefore">Latest start of a session, included; null = no bound.</param>
        /// <param name="hiddenTenantIds">Tenants whose rows the walk skips while it fills the page
        /// (detection-improvement opt-out on a platform-scope read); empty skips none.</param>
        Task<RawPage<SessionSummary>> SearchSessionsByEventPageAsync(
            string? tenantId, string eventType, DateTime? startedAfter, DateTime? startedBefore,
            int pageSize, string? continuation,
            IReadOnlyCollection<string> hiddenTenantIds);
        /// <summary>
        /// Sessions whose inventory reported a CVE, each with the CVE's exposure on it as the
        /// CveIndex recorded it. Each page holds <paramref name="pageSize"/> sessions unless the
        /// per-call budget ends it first (<see cref="RawPage{T}.Partial"/>); the continuation drains
        /// every device affected by the CVE. <paramref name="startedAfter"/> and
        /// <paramref name="startedBefore"/> bound the session's start, both included.
        /// </summary>
        /// <param name="hiddenTenantIds">Tenants whose rows the walk skips while it fills the page
        /// (detection-improvement opt-out on a platform-scope read); empty skips none.</param>
        Task<RawPage<CveSessionHit>> SearchSessionsByCvePageAsync(
            string? tenantId, string cveId, double? minCvssScore, string? overallRisk,
            DateTime? startedAfter, DateTime? startedBefore,
            int pageSize, string? continuation, IReadOnlyCollection<string> hiddenTenantIds);

        /// <summary>
        /// Scans the CveIndex for fleet-wide vulnerability aggregation. Tenant-scoped
        /// (<paramref name="tenantId"/> set) targets the tenant's partition prefix
        /// (cheap); cross-tenant (null) is a bounded full scan. Returns up to
        /// <paramref name="maxRows"/> projected rows plus a flag indicating the cap
        /// was hit, so callers can surface partial-result truncation honestly.
        /// </summary>
        Task<(IReadOnlyList<CveExposureEntry> Rows, bool Truncated)> ScanCveIndexAsync(
            string? tenantId, int maxRows, DateTime? detectedSinceUtc = null, CancellationToken ct = default);

        // --- Agent Indexes ---
        Task UpsertEventTypeIndexBatchAsync(string tenantId, string sessionId, IEnumerable<EnrollmentEvent> events);
        Task UpsertDeviceSnapshotAsync(string tenantId, string sessionId, IEnumerable<EnrollmentEvent> events);
        /// <summary>
        /// The distinct tenant domains of the Autopilot profiles in a tenant's DeviceSnapshot records (one partition
        /// read, projected to the profile column), reading at most <paramref name="maxRecords"/> records.
        /// <c>Capped</c> is true when records were left unread. Not fail-soft.
        /// </summary>
        Task<(IReadOnlyList<string> Domains, int RecordsRead, bool Capped)> GetAutopilotProfileTenantDomainsAsync(
            string tenantId, int maxRecords, CancellationToken ct = default);
        /// <summary>
        /// Brings a session's CveIndex rows in line with its report's findings; the findings of the
        /// report it replaces tell which rows exist. Never throws.
        /// </summary>
        Task ReplaceCveIndexEntriesAsync(
            string tenantId, string sessionId,
            List<Dictionary<string, object>>? findings,
            List<Dictionary<string, object>>? previousFindings);
    }
}
