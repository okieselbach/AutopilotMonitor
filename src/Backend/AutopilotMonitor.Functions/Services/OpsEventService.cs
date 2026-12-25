using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services
{
    /// <summary>
    /// Service for recording operational events into the OpsEvents table.
    /// Provides typed helper methods for each event category so callers
    /// don't need to construct OpsEventEntry manually.
    /// All writes are fire-and-forget safe — failures are logged but never thrown.
    /// </summary>
    public class OpsEventService
    {
        private readonly IOpsEventRepository _repository;
        private readonly ILogger<OpsEventService> _logger;
        private readonly OpsAlertDispatchService _alertDispatch;

        public OpsEventService(IOpsEventRepository repository, ILogger<OpsEventService> logger,
            OpsAlertDispatchService alertDispatch)
        {
            _repository = repository;
            _logger = logger;
            _alertDispatch = alertDispatch;
        }

        // ── Consent ────────────────────────────────────────────────────────────

        public Task RecordConsentFlowStartedAsync(string tenantId, string userId, string redirectUri)
            => WriteAsync(OpsEventCategory.Consent, OpsEventTypes.ConsentFlowStarted, OpsEventSeverity.Info,
                $"Admin consent flow started by {userId}",
                tenantId, userId, new { redirectUri });

        public Task RecordConsentFlowSuccessAsync(string tenantId, string userId, string trigger)
            => WriteAsync(OpsEventCategory.Consent, OpsEventTypes.ConsentFlowSuccess, OpsEventSeverity.Info,
                $"Admin consent confirmed for {trigger} by {userId}",
                tenantId, userId, new { trigger });

        public Task RecordConsentFlowFailedAsync(string tenantId, string userId, string error, string errorDescription)
            => WriteAsync(OpsEventCategory.Consent, OpsEventTypes.ConsentFlowFailed, OpsEventSeverity.Error,
                $"Admin consent failed: {error}",
                tenantId, userId, new { error, errorDescription });

        public Task RecordConsentRedirectUriMismatchAsync(string tenantId, string userId, string redirectUri, string redirectPath)
            => WriteAsync(OpsEventCategory.Consent, OpsEventTypes.ConsentRedirectUriMismatch, OpsEventSeverity.Critical,
                $"Redirect URI path '{redirectPath}' not in registered paths — consent will fail with AADSTS50011",
                tenantId, userId, new { redirectUri, redirectPath });

        public Task RecordAppHomingFlippedAsync(string tenantId, string userId, string oldApp, string newApp, string reason, bool forced)
            => WriteAsync(OpsEventCategory.Consent, OpsEventTypes.AppHomingFlipped, OpsEventSeverity.Info,
                $"App-reg homing flipped {oldApp} -> {newApp} by {userId} ({reason}{(forced ? ", FORCED" : "")})",
                tenantId, userId, new { oldApp, newApp, reason, forced });

        public Task RecordAppHomingFlippedWithEntraRolesAsync(string tenantId, string userId, string oldApp, string newApp)
            => WriteAsync(OpsEventCategory.Consent, OpsEventTypes.AppHomingFlippedWithEntraRoles, OpsEventSeverity.Warning,
                $"App-reg homing flipped {oldApp} -> {newApp} for a tenant with Entra app roles — re-assign roles on the new enterprise app",
                tenantId, userId, new { oldApp, newApp });

        /// <summary>Entra still refuses the tenant's app token 15 minutes after the first refusal: its agents get no validation.</summary>
        public Task RecordGraphAccessRejectedAsync(string tenantId, string? errorCode, int statusCode)
            => WriteAsync(OpsEventCategory.Consent, OpsEventTypes.GraphAccessRejected, OpsEventSeverity.Error,
                $"Microsoft Entra keeps rejecting the app token of this tenant ({errorCode ?? $"status {statusCode}"}): agents get no validation, the portal shows a notice",
                tenantId, "System.GraphAccess", new { errorCode, statusCode });

        public Task RecordGraphAccessRecoveredAsync(string tenantId, string? errorCode)
            => WriteAsync(OpsEventCategory.Consent, OpsEventTypes.GraphAccessRecovered, OpsEventSeverity.Info,
                $"Microsoft Entra issues the app token of this tenant again (was {errorCode ?? "no code"})",
                tenantId, "System.GraphAccess", new { errorCode });

        /// <summary>The app-homing flip ended a confirmed rejection: it belonged to the app the tenant left.</summary>
        public Task RecordGraphAccessClosedByAppHomingFlipAsync(string tenantId, string? errorCode)
            => WriteAsync(OpsEventCategory.Consent, OpsEventTypes.GraphAccessRecovered, OpsEventSeverity.Info,
                $"The app-homing flip ended the rejected Graph access of this tenant (was {errorCode ?? "no code"}); the new app's next token decides again",
                tenantId, "System.GraphAccess", new { errorCode, closedBy = "app-homing-flip" });

        /// <summary>A switched-on validation still lacks its optional Graph permission: devices it alone could admit are not monitored.</summary>
        public Task RecordAddOnPermissionMissingAsync(string tenantId, string feature, string permission, DateTime since, bool blocksAll)
            => WriteAsync(OpsEventCategory.Consent, OpsEventTypes.AddOnPermissionMissing, OpsEventSeverity.Warning,
                blocksAll
                    ? $"{feature} is the only device validation and still lacks {permission}: no device is validated, the portal shows a notice"
                    : $"{feature} is switched on but still lacks {permission}: devices only it could admit are not monitored, the portal shows a notice",
                tenantId, "System.GraphAccess", new { feature, permission, since, blocksAll });

        /// <summary><paramref name="resolution"/>: granted, switched_off or app_homing_flip.</summary>
        public Task RecordAddOnPermissionResolvedAsync(string tenantId, string feature, string resolution)
            => WriteAsync(OpsEventCategory.Consent, OpsEventTypes.AddOnPermissionResolved, OpsEventSeverity.Info,
                $"{feature} no longer lacks its optional Graph permission ({resolution})",
                tenantId, "System.GraphAccess", new { feature, resolution });

        /// <summary>Entra refuses our own client secret: device validation fails for every tenant on that app.</summary>
        public Task RecordGraphAppCredentialRejectedAsync(string tenantId, string? errorCode, int statusCode)
            => WriteAsync(OpsEventCategory.Consent, OpsEventTypes.GraphAppCredentialRejected, OpsEventSeverity.Critical,
                $"Microsoft Entra rejects our app credentials ({errorCode ?? $"status {statusCode}"}): device validation fails for every tenant on that app",
                tenantId, "System.GraphAccess", new { errorCode, statusCode });

        // ── Maintenance ────────────────────────────────────────────────────────

        /// <summary>
        /// Emitted after the maintenance-run lease was acquired, so a lease-skip never masquerades as an active run — the
        /// portal treats "latest Started newer than latest Completed/Failed" as run-active. <paramref name="requested"/>
        /// is what the run was asked for: task names, "all" or "due" (the timer).
        /// </summary>
        public Task RecordMaintenanceStartedAsync(string triggeredBy, string runId, IReadOnlyList<string> requested)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.MaintenanceStarted, OpsEventSeverity.Info,
                $"Maintenance run started (triggered by {triggeredBy})",
                null, triggeredBy, new { triggeredBy, runId, requested = MaintenanceRequested(requested), requestedCount = requested.Count });

        /// <summary>Another run (timer, a requested run or a second host instance) held the maintenance-run lease.</summary>
        public Task RecordMaintenanceSkippedLockedAsync(string triggeredBy, string runId, IReadOnlyList<string> requested)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.MaintenanceSkippedLocked, OpsEventSeverity.Info,
                $"Maintenance run skipped — another run holds the lease (triggered by {triggeredBy})",
                null, triggeredBy, new { reason = "lease held by another run", triggeredBy, runId, requested = MaintenanceRequested(requested), requestedCount = requested.Count });

        /// <summary>
        /// The run's report (D-460): step times and memory, and every task that did not succeed. Its severity is the
        /// report's: Warning when a task failed or ended partial, Error once one failed three runs in a row. A requested
        /// run answers 202 before it starts, so this event is where the requester reads what it did.
        /// </summary>
        public Task RecordMaintenanceCompletedAsync(Maintenance.MaintenanceRunReport report)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.MaintenanceCompleted, report.Severity,
                report.Headline(), null, report.TriggeredBy, report.ToDetails());

        /// <summary>A fault outside the run's tasks (the lease, the state, the runner itself); the tasks report on Completed.</summary>
        public Task RecordMaintenanceFailedAsync(string error, string triggeredBy, string runId)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.MaintenanceFailed, OpsEventSeverity.Error,
                $"Maintenance failed: {error}",
                null, triggeredBy, new { error, runId });

        /// <summary>
        /// Early-warning signal: a maintenance run finished but took longer than its soft threshold (a timer run 10 min,
        /// a requested run 30 min). Runs stop starting tasks after their 45-minute budget, inside the host's 60-minute
        /// function timeout, which would abort a run without any event at all.
        /// </summary>
        public Task RecordMaintenanceLongRunningAsync(int durationMs, int thresholdMinutes, string triggeredBy, string runId)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.MaintenanceLongRunning, OpsEventSeverity.Warning,
                $"Maintenance took {durationMs}ms (> {thresholdMinutes}min soft threshold; host aborts at 60min) — triggered by {triggeredBy}",
                null, triggeredBy, new { durationMs, thresholdMinutes, runId });

        private static IReadOnlyList<string> MaintenanceRequested(IReadOnlyList<string> requested)
            => requested.Take(Maintenance.MaintenanceRunReport.MaxRequestedListed).ToList();

        /// <summary>
        /// Heartbeat of the hourly <c>SessionSweep</c> timer, the cadence of the stalled-session sweep (a
        /// maintenance run does it only on request: <c>stalledSessions</c>, D-460). Emitted every tick,
        /// counts included, so a dead timer is detectable.
        /// </summary>
        public Task RecordSessionSweepCompletedAsync(int stalledMarked, int timedOut, int durationMs)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.SessionSweepCompleted, OpsEventSeverity.Info,
                $"Hourly session sweep completed in {durationMs}ms — {stalledMarked} marked Stalled, {timedOut} terminalized",
                null, "System.SessionSweep", new { stalledMarked, timedOut, durationMs });

        public Task RecordSessionSweepFailedAsync(string error)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.SessionSweepFailed, OpsEventSeverity.Error,
                $"Hourly session sweep failed: {error}",
                null, "System.SessionSweep", new { error });

        public Task RecordOpsEventCleanupAsync(int deletedCount, int retentionDays)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.OpsEventCleanup, OpsEventSeverity.Info,
                $"Cleaned up {deletedCount} ops events older than {retentionDays} days",
                null, "System.Maintenance", new { deletedCount, retentionDays });

        // ── Orphan session sweep (OrphanSessionSweeper) ─────────────────────────

        /// <summary>
        /// Heartbeat of every sweep run: scan sizes, candidates, what was cleaned, skipped and
        /// left for the next run, the per-table totals and — when it ran — the reconciliation.
        /// </summary>
        public Task RecordOrphanSweepCompletedAsync(Maintenance.OrphanSweepRunResult result, string triggeredBy)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.OrphanSweepCompleted, OpsEventSeverity.Info,
                $"Orphan session sweep completed in {result.DurationMs}ms — handles={result.HandlesScanned} sessions={result.SessionKeys} "
                + $"candidates={result.Candidates} cleaned={result.Cleaned.Count} remaining={result.Remaining} failed={result.FailedSessions}",
                null, Maintenance.OrphanSessionSweeper.Actor,
                new
                {
                    triggeredBy,
                    durationMs = result.DurationMs,
                    handlesScanned = result.HandlesScanned,
                    sessionKeys = result.SessionKeys,
                    candidates = result.Candidates,
                    cleaned = result.Cleaned.Count,
                    remaining = result.Remaining,
                    failedSessions = result.FailedSessions,
                    skippedRowReturned = result.SkippedRowReturned,
                    skippedHandleGone = result.SkippedHandleGone,
                    skippedHandleChanged = result.SkippedHandleChanged,
                    afterCascade = result.AfterCascade,
                    inventoryDecrementsFailed = result.InventoryDecrementsFailed,
                    budgetExhausted = result.BudgetExhausted,
                    totalsByTable = result.TotalsByTable,
                    reconcile = result.Reconcile == null ? null : new
                    {
                        indexSessions = result.Reconcile.IndexSessions,
                        residueSessions = result.Reconcile.ResidueSessions,
                        duplicateIndexRows = result.Reconcile.DuplicateIndexRows,
                        newDuplicateIndexRows = result.Reconcile.NewDuplicateIndexRows,
                        mergedIndexRows = result.Reconcile.MergedIndexRows,
                        durationMs = result.Reconcile.DurationMs,
                    },
                });

        public Task RecordOrphanSweepFailedAsync(string error, string triggeredBy)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.OrphanSweepFailed, OpsEventSeverity.Error,
                $"Orphan session sweep failed: {error}",
                null, Maintenance.OrphanSessionSweeper.Actor, new { error, triggeredBy });

        public Task RecordOrphanSweepSkippedLockedAsync(string triggeredBy)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.OrphanSweepSkippedLocked, OpsEventSeverity.Warning,
                $"Orphan session sweep skipped — another run holds the lease (triggered by {triggeredBy})",
                null, Maintenance.OrphanSessionSweeper.Actor, new { reason = "lease held by another run", triggeredBy });

        /// <summary>
        /// Weekly reconciliation of EventTypeIndex. Warning on residue, with a capped sample: rows of a
        /// session that has neither a Sessions row nor a handle, which the sweep cannot reach on its own.
        /// Warning also on duplicate index rows of sessions started since the previous one: they are merged,
        /// but the writers should not leave any. Info otherwise, also while older duplicates are being merged.
        /// </summary>
        public Task RecordOrphanReconcileCompletedAsync(Maintenance.OrphanReconcileResult result)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.OrphanReconcileCompleted,
                result.ResidueSessions == 0 && result.NewDuplicateIndexRows == 0 ? OpsEventSeverity.Info : OpsEventSeverity.Warning,
                (result.ResidueSessions == 0
                    ? $"Orphan reconciliation: no residue across {result.IndexSessions} indexed sessions"
                    : $"Orphan reconciliation: {result.ResidueSessions} indexed sessions without a Sessions row or a handle")
                + (result.DuplicateIndexRows == 0
                    ? string.Empty
                    : $"; {result.DuplicateIndexRows} duplicate index rows, {result.NewDuplicateIndexRows} of them new, {result.MergedIndexRows} merged")
                + $" ({result.DurationMs}ms)",
                null, Maintenance.OrphanSessionSweeper.Actor,
                new
                {
                    indexSessions = result.IndexSessions,
                    residueSessions = result.ResidueSessions,
                    sample = result.Sample.Select(k => new { tenantId = k.TenantId, sessionId = k.SessionId }).ToList(),
                    sampleTruncated = result.ResidueSessions > result.Sample.Count,
                    duplicateIndexRows = result.DuplicateIndexRows,
                    newDuplicateIndexRows = result.NewDuplicateIndexRows,
                    mergedIndexRows = result.MergedIndexRows,
                    mergeBudgetExhausted = result.MergeBudgetExhausted,
                    durationMs = result.DurationMs,
                });

        /// <summary>
        /// Rows of sessions without a Sessions row were removed (Warning: after the ingest refusal
        /// every real hit is a writer outside the registration path or a restore residue; legacy
        /// handles are expected while the backlog drains). <c>totalEventsDeleted</c> keeps its old
        /// meaning (Events rows) next to the per-table totals. The per-session list is capped to
        /// keep the row inside the Table Storage property limits; the counts are never clipped.
        /// </summary>
        public Task RecordOrphanEventsCleanedAsync(Maintenance.OrphanSweepRunResult result)
        {
            const int maxDetailRows = 50;

            var detail = result.Cleaned
                .OrderByDescending(c => c.TotalRows)
                .Take(maxDetailRows)
                .Select(c => new
                {
                    tenantId = c.TenantId,
                    sessionId = c.SessionId,
                    rows = c.TotalRows,
                    inventoryKeys = c.InventoryKeysDecremented,
                    legacy = c.Legacy,
                    afterCascade = c.AfterCascade,
                    handleKept = c.HandleKept,
                })
                .ToList();
            result.TotalsByTable.TryGetValue(Shared.Constants.TableNames.Events, out var eventsDeleted);
            var legacy = result.Cleaned.Count(c => c.Legacy);

            return WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.OrphanEventsCleaned, OpsEventSeverity.Warning,
                $"Cleaned {result.TotalsByTable.Values.Sum()} rows of {result.Cleaned.Count} orphan sessions ({legacy} legacy handles)",
                null, Maintenance.OrphanSessionSweeper.Actor,
                new
                {
                    orphanSessions = result.Cleaned.Count,
                    totalEventsDeleted = eventsDeleted,
                    legacySessions = legacy,
                    remaining = result.Remaining,
                    totalsByTable = result.TotalsByTable,
                    orphans = detail,
                    detailsTruncated = result.Cleaned.Count > maxDetailRows,
                });
        }

        /// <summary>
        /// One vulnerability-correlation run could not write every SoftwareInventory counter, or
        /// its per-session contributions side-row (<paramref name="sideRowFailed"/>: then no
        /// counter was touched). One event per run, never per key. The counters stay off by these
        /// amounts (accepted drift, Plan §17), so a repeating event points at a systematic cause.
        /// <paramref name="error"/> is the exception type plus a short reason — never a response body.
        /// </summary>
        public Task RecordSoftwareInventoryCounterWriteFailedAsync(
            string tenantId, string sessionId, int failedIncrements, int failedDecrements, bool sideRowFailed,
            string error, IReadOnlyList<string> sampleKeys)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.SoftwareInventoryCounterWriteFailed, OpsEventSeverity.Warning,
                sideRowFailed
                    ? $"Software inventory contributions not written for session {sessionId}: {error}"
                    : $"{failedIncrements + failedDecrements} software inventory counter writes failed for session {sessionId}: {error}",
                tenantId, "System.VulnerabilityCorrelation",
                new { sessionId, failedIncrements, failedDecrements, sideRowFailed, error, sampleKeys });

        /// <summary>
        /// The nightly vulnerability data sync finished with parts that fell short. One event per
        /// run; <paramref name="parts"/> names them in plain words, <paramref name="details"/>
        /// carries the counts and error texts of the run.
        /// </summary>
        public virtual Task RecordVulnerabilityDataSyncDegradedAsync(IReadOnlyList<string> parts, object details)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.VulnerabilityDataSyncDegraded, OpsEventSeverity.Warning,
                $"Vulnerability data sync degraded: {string.Join("; ", parts)}",
                null, "System.VulnerabilityDataSync", details);

        private const string CpeMappingsUnreadable = "CPE mappings could not be";
        private const string CpeMappingListRefused = "CPE mapping list refused";

        /// <summary>
        /// The software-to-CPE mappings could not be read. Without an earlier copy every scan on
        /// this instance waits, which is the Error; with one the scans go on over older mappings.
        /// Every instance runs into the same outage and there are dozens of them, so today's
        /// events are read first: one per UTC day and severity, unless two instances read at the
        /// same moment. The mapping store adds its own hourly pause per instance.
        /// </summary>
        public virtual async Task RecordCpeMappingUnavailableAsync(string error, bool servingEarlierCopy)
        {
            var severity = servingEarlierCopy ? OpsEventSeverity.Warning : OpsEventSeverity.Error;
            if (await RecordedTodayAsync(OpsEventTypes.CpeMappingUnavailable, severity, CpeMappingsUnreadable).ConfigureAwait(false))
                return;

            await WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.CpeMappingUnavailable, severity,
                servingEarlierCopy
                    ? $"{CpeMappingsUnreadable} reloaded; an earlier copy keeps serving"
                    : $"{CpeMappingsUnreadable} loaded; vulnerability scans are postponed",
                null, "System.VulnerabilityCorrelation", new { error, servingEarlierCopy }).ConfigureAwait(false);
        }

        /// <summary>
        /// An import fetched a mapping list the check refused; the mappings in service were kept.
        /// It shares its type with an unreadable mapping table, because either way the mappings are
        /// not what the rules repository says they should be. Error, once per UTC day and list.
        /// </summary>
        public virtual async Task RecordCpeMappingListRefusedAsync(string list, IReadOnlyList<string> problems)
        {
            if (problems.Count == 0) return;
            var refused = $"{CpeMappingListRefused} ({list})";
            if (await RecordedTodayAsync(OpsEventTypes.CpeMappingUnavailable, OpsEventSeverity.Error, refused).ConfigureAwait(false))
                return;

            await WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.CpeMappingUnavailable, OpsEventSeverity.Error,
                $"{refused}, the mappings in service were kept: {problems[0]}",
                null, "System.VulnerabilityCorrelation", new { list, problems = problems.Take(20).ToList() }).ConfigureAwait(false);
        }

        /// <summary>
        /// True when a Maintenance event of this type, at least this severity and this message
        /// start was recorded today (UTC). A failed read counts as "not recorded": one event too
        /// many is the smaller harm.
        /// </summary>
        private async Task<bool> RecordedTodayAsync(string eventType, string severity, string messageStart)
        {
            try
            {
                var today = DateTime.UtcNow.Date;
                var events = await _repository.GetOpsEventsAsync(OpsEventCategory.Maintenance, today, today.AddDays(1)).ConfigureAwait(false);
                return events.Any(e =>
                    string.Equals(e.EventType, eventType, StringComparison.Ordinal)
                    && OpsEventSeverity.Rank(e.Severity) >= OpsEventSeverity.Rank(severity)
                    && (e.Message ?? string.Empty).StartsWith(messageStart, StringComparison.Ordinal));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Today's {EventType} events could not be read", eventType);
                return false;
            }
        }

        /// <summary>
        /// The nightly run created automatic CPE mappings. One event per run; the message names up
        /// to ten as "program -> vendor:product", the details all of them. A program gets such a
        /// mapping only when its name is an NVD product name, so the names are public ones.
        /// </summary>
        public virtual Task RecordCpeAutoMappingsCreatedAsync(IReadOnlyList<string> created)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.CpeAutoMappingsCreated, OpsEventSeverity.Info,
                $"{created.Count} automatic CPE mapping(s) created: {string.Join("; ", created.Take(10))}"
                    + (created.Count > 10 ? "; ..." : string.Empty),
                null, "System.VulnerabilityDataSync", new { created });

        /// <summary>
        /// A check of the tenants against Microsoft Entra (D-453): what it found, and which tenants it
        /// newly marked as unknown to Entra or found again. <paramref name="trigger"/> names the path
        /// ("Check Now", "2-hourly fill"); the message carries the counts, the details the tenants.
        /// </summary>
        public virtual Task RecordEntraTenantCheckCompletedAsync(EntraTenantCheckResult result, string trigger, string triggeredBy)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.EntraTenantCheckCompleted, OpsEventSeverity.Info,
                $"Entra tenant check ({trigger}): {result.Checked} checked, {result.Found} found, "
                    + $"{result.NotFound} not found ({result.NewlyNotFound} new), {result.FoundAgain} found again, "
                    + $"{result.Failed} without answer" + (result.Unchecked > 0 ? $", {result.Unchecked} not reached" : string.Empty),
                null, triggeredBy,
                new
                {
                    trigger,
                    @checked = result.Checked,
                    found = result.Found,
                    notFound = result.NotFound,
                    newlyNotFound = result.NewlyNotFound,
                    foundAgain = result.FoundAgain,
                    failed = result.Failed,
                    @unchecked = result.Unchecked,
                    durationMs = result.DurationMs,
                    newlyNotFoundTenants = result.NewlyNotFoundTenants.Select(t => new { tenantId = t.TenantId, domain = t.Domain }),
                    foundAgainTenants = result.FoundAgainTenants.Select(t => new { tenantId = t.TenantId, domain = t.Domain }),
                });

        /// <summary>
        /// A computation of the peer benchmark finished: the organizations it covered, how many of their
        /// groups it compared, the tenants it left out or removed, and the finished months it wrote.
        /// </summary>
        public virtual Task RecordPeerBenchmarkCompletedAsync(PeerBenchmarkRunSummary summary, string triggeredBy)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.PeerBenchmarkCompleted, OpsEventSeverity.Info,
                $"Peer benchmark computed: {summary.Organizations} organizations, {summary.Compared} groups compared, "
                    + $"{summary.NotCompared} not compared, {summary.Excluded} excluded, {summary.ViewOnly} view only, {summary.Removed} removed"
                    + (summary.MonthsFinalized > 0 ? $", {summary.MonthsFinalized} months finalized" : string.Empty)
                    + (summary.MonthsOpen > 0 ? $", {summary.MonthsOpen} months open" : string.Empty)
                    + (summary.Failed > 0 ? $", {summary.Failed} failed" : string.Empty),
                null, triggeredBy,
                new
                {
                    organizations = summary.Organizations,
                    groups = summary.Groups,
                    compared = summary.Compared,
                    notCompared = summary.NotCompared,
                    excluded = summary.Excluded,
                    viewOnly = summary.ViewOnly,
                    removed = summary.Removed,
                    failed = summary.Failed,
                    monthsFinalized = summary.MonthsFinalized,
                    monthsOpen = summary.MonthsOpen,
                    monthRows = summary.MonthRows,
                    historyRemoved = summary.HistoryRemoved,
                    durationMs = summary.DurationMs,
                });

        // ── Cascade-Delete Maintenance (Plan §5 PR6 / §16 R14) ─────────────────
        // Event types dispatched by SessionDeletionMaintenanceFunction: Started, LongRunning,
        // LongRunningSevere, BudgetExceeded, SkippedLocked, Failed, Completed, FanoutSkipped
        // (+ StrandedQueued / Poisoned from the GCs and the cascade worker). Each is also
        // listed in OpsAlertRulesSection.tsx OPS_EVENT_TYPES (memory feedback_ops_event_types_dual_register).

        /// <summary>
        /// Run started (timer tick or manual trigger). Emitted after the maintenance lease was
        /// acquired, so a lease-skip never masquerades as an active run — the Session Cleanup
        /// UI banner treats "latest Started newer than latest Completed/Failed" as run-active.
        /// </summary>
        public Task RecordSessionDeletionMaintenanceStartedAsync(string triggeredBy)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.SessionDeletionMaintenanceStarted, OpsEventSeverity.Info,
                $"SessionDeletionMaintenance run started (triggered by {triggeredBy})",
                null, "System.Maintenance", new { triggeredBy });

        /// <summary>
        /// The retention fanout stopped cleanly at the run-budget deadline. Not an error: the
        /// remaining backlog is picked up by the next run (12h cadence) or a manual trigger.
        /// Paired with a Completed event whose details carry <c>abortedByBudget=true</c>.
        /// </summary>
        public Task RecordSessionDeletionMaintenanceBudgetExceededAsync(int budgetMinutes, int tenantsProcessed, int sessionsEnqueued)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.SessionDeletionMaintenanceBudgetExceeded, OpsEventSeverity.Warning,
                $"SessionDeletionMaintenance stopped at the {budgetMinutes}min run budget — tenants={tenantsProcessed} enqueued={sessionsEnqueued}; remaining backlog resumes on the next run",
                null, "System.Maintenance", new { budgetMinutes, tenantsProcessed, sessionsEnqueued });

        /// <summary>
        /// A run (timer or manual) was skipped because another run holds the session-deletion
        /// maintenance lease. Mirrors <c>RecordCriticalTableBackupSkippedLockedAsync</c>.
        /// </summary>
        public Task RecordSessionDeletionMaintenanceSkippedLockedAsync(string triggeredBy)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.SessionDeletionMaintenanceSkippedLocked, OpsEventSeverity.Info,
                $"SessionDeletionMaintenance skipped — another run holds the maintenance lease (triggeredBy={triggeredBy})",
                null, "System.Maintenance", new { reason = "lease held by another run", triggeredBy });

        /// <summary>Watchdog: maintenance run still in flight 30 minutes after start. Warning-level early signal.</summary>
        public Task RecordSessionDeletionMaintenanceLongRunningAsync(int elapsedMinutes, int tenantsProcessed, int sessionsEnqueued)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.SessionDeletionMaintenanceLongRunning, OpsEventSeverity.Warning,
                $"SessionDeletionMaintenance still running after {elapsedMinutes}min (tenants={tenantsProcessed}, enqueued={sessionsEnqueued})",
                null, "System.Maintenance", new { elapsedMinutes, tenantsProcessed, sessionsEnqueued });

        /// <summary>Watchdog: maintenance run still in flight 60 minutes after start. Error-level escalation in case the operator missed the 30min warning.</summary>
        public Task RecordSessionDeletionMaintenanceLongRunningSevereAsync(int elapsedMinutes, int tenantsProcessed, int sessionsEnqueued)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.SessionDeletionMaintenanceLongRunningSevere, OpsEventSeverity.Error,
                $"SessionDeletionMaintenance has been running for {elapsedMinutes}min — Azure Functions host will abort at 60min (tenants={tenantsProcessed}, enqueued={sessionsEnqueued})",
                null, "System.Maintenance", new { elapsedMinutes, tenantsProcessed, sessionsEnqueued });

        /// <summary>Unhandled exception path. Re-thrown after this audit so the Azure Functions runtime records the failure.</summary>
        public Task RecordSessionDeletionMaintenanceFailedAsync(string exceptionType, string message, string stackPreview)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.SessionDeletionMaintenanceFailed, OpsEventSeverity.Error,
                $"SessionDeletionMaintenance failed: {exceptionType}: {message}",
                null, "System.Maintenance", new { exceptionType, message, stackPreview });

        /// <summary>Stale Queued state detected (no worker pickup) — operator must inspect the manifest + progress blobs. No auto-clear.</summary>
        public Task RecordSessionDeletionStrandedQueuedAsync(string tenantId, string sessionId, DateTime queuedSince, string manifestId)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.SessionDeletionStrandedQueued, OpsEventSeverity.Warning,
                $"Session {sessionId} stuck in DeletionState=Queued since {queuedSince:o} (manifestId={manifestId})",
                tenantId, "System.Maintenance", new { tenantId, sessionId, queuedSince = queuedSince.ToString("o"), manifestId });

        /// <summary>
        /// Cascade max-dequeue exhaustion (PR-B follow-up): the worker has moved the envelope to
        /// the poison queue and CAS-transitioned the Sessions row to <see cref="SessionDeletionState.Poisoned"/>.
        /// Replaces the prior <c>deletion_poisoned</c> tenant audit — tenant admins see only the
        /// lifecycle endpoints (<c>deletion_started</c>, <c>deletion_completed</c>, <c>deletion_restored</c>),
        /// while operators get this OpsEvent for the Session Cleanup admin page + alert routing.
        /// <para>
        /// Codex follow-ups F4 + F2: <paramref name="failureType"/> / <paramref name="failureMessage"/>
        /// / <paramref name="observedResidualCount"/> / <paramref name="residualSamplePreviewJson"/>
        /// are populated from <see cref="DeletionProgress"/> fields the handler writes before
        /// throwing. Worker reads the progress blob in its poison path and passes whatever is
        /// present (all are nullable so a worker that pre-dates the progress-schema bump still
        /// emits a useful event, just without root-cause data).
        /// </para>
        /// <para>
        /// <paramref name="observedResidualCount"/> is the verifier's <b>observed</b> count, not
        /// the true total: <c>CascadeVerificationService</c> caps at
        /// <see cref="DeletionProgressConstants.VerificationResidualSampleSize"/> rows per table
        /// and short-circuits after the first failing table. Operators reading this number should
        /// treat it as a lower bound, especially when it equals the cap.
        /// </para>
        /// <para>
        /// <paramref name="residualSamplePreviewJson"/> is a small (≤
        /// <see cref="DeletionProgressConstants.OpsEventResidualSamplePreviewSize"/>) preview that
        /// fits under the OpsEvents table's 4096-char Details truncation. The full progress-blob
        /// sample (up to <see cref="DeletionProgressConstants.VerificationResidualSampleSize"/>
        /// entries) is available via the Session Cleanup admin page's stored-manifest modal.
        /// </para>
        /// </summary>
        public Task RecordSessionDeletionPoisonedAsync(
            string tenantId, string sessionId, string manifestId, string reason, string messageId, int dequeueCount,
            string? failureType = null, string? failureMessage = null,
            int? observedResidualCount = null, string? residualSamplePreviewJson = null)
        {
            var cause = !string.IsNullOrEmpty(failureType)
                ? $" — cause: {failureType}{(string.IsNullOrEmpty(failureMessage) ? "" : $" ({failureMessage})")}"
                : string.Empty;
            return WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.SessionDeletionPoisoned, OpsEventSeverity.Error,
                $"Session {sessionId} cascade poisoned after {dequeueCount} attempts (manifestId={manifestId}){cause}",
                tenantId, "System.Maintenance",
                new
                {
                    tenantId, sessionId, manifestId, reason, messageId, dequeueCount,
                    failureType, failureMessage, observedResidualCount,
                    residualSamplePreviewJson,
                });
        }

        /// <summary>
        /// The deletion snapshot of a session could not be produced, so the session still exists. The
        /// next retention run that may try again is named in the event; from the third failed attempt
        /// on the event is an Error, because the session then outlives its retention by days.
        /// </summary>
        public Task RecordSessionDeletionSnapshotFailedAsync(
            string tenantId, string sessionId, string manifestId, string failure, int failureCount)
        {
            var retentionRetryAt = SessionDeletionBackoff.Retention.RetryAt(failureCount, DateTime.UtcNow);
            return WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.SessionDeletionSnapshotFailed,
                failureCount >= 3 ? OpsEventSeverity.Error : OpsEventSeverity.Warning,
                $"Session {sessionId} was not deleted: its snapshot failed (attempt {failureCount}, {failure}). Retention tries again from {retentionRetryAt:yyyy-MM-dd HH:mm} UTC",
                tenantId, "System.Maintenance",
                new { tenantId, sessionId, manifestId, failure, failureCount, retentionRetryAt });
        }

        /// <summary>
        /// Successful end of a <see cref="Functions.Maintenance.SessionDeletionMaintenanceFunction"/>
        /// run — records the per-block totals so dashboards can fold the cadence into the timeline.
        /// PR6 follow-up F3: replaces the prior <c>LogAuditEntryAsync(null!, ...)</c> call, which
        /// silently failed because the AuditLogs schema requires a non-null PartitionKey (tenantId).
        /// </summary>
        /// <summary>
        /// Run summary of the retention maintenance. Warning instead of Info when
        /// <paramref name="tenantsFailed"/> &gt; 0: those tenants were skipped (nothing deleted), so
        /// their retention did not run this time. Likewise with <paramref name="sessionsFailed"/> &gt; 0:
        /// those sessions could not be queued for deletion.
        /// </summary>
        public Task RecordSessionDeletionMaintenanceCompletedAsync(
            bool killSwitchActive, int tenantsProcessed, int tenantsFailed, int sessionsEnqueued,
            int sessionsSkipped, int sessionsFailed, int rateLimitedTenants, int blobsTtlGced, int preparingRowsCleared,
            int strandedQueuedDetected, int durationMs, bool abortedByKillSwitch, bool abortedByBudget,
            int tenantRowsPruned)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.SessionDeletionMaintenanceCompleted,
                tenantsFailed > 0 || sessionsFailed > 0 ? OpsEventSeverity.Warning : OpsEventSeverity.Info,
                $"SessionDeletionMaintenance completed in {durationMs}ms — tenants={tenantsProcessed} failed={tenantsFailed} enqueued={sessionsEnqueued} skipped={sessionsSkipped} sessionsFailed={sessionsFailed} tenantRowsPruned={tenantRowsPruned} blobsTtlGced={blobsTtlGced} preparingCleared={preparingRowsCleared} stranded={strandedQueuedDetected} killSwitch={killSwitchActive} abortedByBudget={abortedByBudget}",
                null, "System.Maintenance", new {
                    killSwitchActive, tenantsProcessed, tenantsFailed, sessionsEnqueued,
                    sessionsSkipped, sessionsFailed, rateLimitedTenants, blobsTtlGced, preparingRowsCleared,
                    strandedQueuedDetected, durationMs, abortedByKillSwitch, abortedByBudget,
                    tenantRowsPruned,
                });

        /// <summary>
        /// Records that the retention fanout half of a <see cref="Functions.Maintenance.SessionDeletionMaintenanceFunction"/>
        /// run was skipped because the global kill-switch was active at entry. The three GCs
        /// (manifest TTL sweep, stale-Preparing, stranded-Queued) still ran — see the totals on
        /// the paired <see cref="RecordSessionDeletionMaintenanceCompletedAsync"/> event.
        /// </summary>
        public Task RecordSessionDeletionMaintenanceFanoutSkippedAsync(
            int blobsTtlGced, int preparingRowsCleared, int strandedQueuedDetected)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.SessionDeletionMaintenanceFanoutSkipped, OpsEventSeverity.Info,
                $"SessionDeletionMaintenance fanout skipped (kill-switch active) — GCs ran: blobsTtlGced={blobsTtlGced} preparingCleared={preparingRowsCleared} stranded={strandedQueuedDetected}",
                null, "System.Maintenance", new { reason = "SessionDeletionKillSwitch", blobsTtlGced, preparingRowsCleared, strandedQueuedDetected });

        // ── Security ───────────────────────────────────────────────────────────

        public Task RecordDeviceBlockedAsync(string tenantId, string serialNumber, string reason, string blockedBy)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.DeviceBlocked, OpsEventSeverity.Warning,
                $"Device {serialNumber} blocked: {reason}",
                tenantId, blockedBy, new { serialNumber, reason });

        // ExcessiveDataBlocked was removed 2026-07-22 together with the time-window detector that
        // raised it — it blocked on session span alone and fired on ordinary overnight enrollments.
        // Automatic blocks now come only from the event-count path below.

        public Task RecordVersionBlockedAsync(string pattern, string blockedBy)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.VersionBlocked, OpsEventSeverity.Warning,
                $"Agent version pattern '{pattern}' blocked",
                null, blockedBy, new { pattern });

        /// <summary>
        /// A device/bootstrap-authenticated registration named a sessionId whose SessionTenantLookup
        /// row belongs to ANOTHER tenant (first-writer-wins claim in <c>StoreSessionAsync</c>).
        /// Session ids are random GUIDs — this is a forged registration or an agent bug, never a
        /// legitimate collision. The registration was refused with 409. Recorded against the
        /// requesting tenant; the owning tenant is only in the details.
        /// </summary>
        public Task RecordSessionTenantConflictAsync(
            string requestedTenantId, string sessionId, string owningTenantId, string? certificateThumbprint, string? agentVersion, string endpoint)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.SessionTenantConflict, OpsEventSeverity.Warning,
                $"Registration refused on {endpoint}: session {sessionId} is owned by another tenant (409)",
                requestedTenantId, "System.SessionTenantLookup",
                new { sessionId, owningTenantId, certificateThumbprint, agentVersion, endpoint });

        /// <summary>
        /// SESSION-OWNER-BINDING: a validated agent request named a session bound to a different
        /// device identity (see <c>SessionOwnershipPolicy</c>) and its session write was refused.
        /// Throttled by <c>SessionOwnerBindingObserver</c> to one event per session+outcome per hour
        /// and Function instance. <c>serialMatch=true</c> on <c>MismatchCert</c> is the
        /// re-enroll-without-wipe shape, on which the agent rotates to a new session;
        /// <c>serialMatch=false</c> is a foreign device naming somebody else's session.
        /// </summary>
        public Task RecordSessionOwnerMismatchAsync(
            string tenantId, string sessionId, string outcome, string callerKind, string ownerKind,
            bool serialMatch, string? agentVersion, string endpoint)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.SessionOwnerMismatch, OpsEventSeverity.Warning,
                $"Session owner mismatch ({outcome}) on {endpoint}: {callerKind} caller vs {ownerKind}-owned session {sessionId} (serialMatch={serialMatch.ToString().ToLowerInvariant()}, refused)",
                tenantId, "System.SessionOwnerBinding",
                new { sessionId, outcome, callerKind, ownerKind, serialMatch, agentVersion, endpoint, enforced = true });

        /// <summary>
        /// Assume-breach signal for the Global-Admin-only surface: an authenticated caller was refused
        /// (403) on a <c>GlobalAdminOnly</c> route. Fired from the policy middleware's deny path via
        /// <see cref="PrivilegedDenialReporter"/> (throttled 1h per caller+path, per instance). The MCP
        /// routes a non-GA attempt at a GA-only tool through the same path (access-probe route), so
        /// one event type covers both the direct-HTTP probe and the tool-catalog probe.
        /// Critical unless the caller is a Global Reader (a known operator, not an intruder) — the
        /// severity split lets one rule alert on Critical while Reader slips stay on the page.
        /// Recorded against the caller's HOME tenant (JWT tid); the identity is in the details.
        /// </summary>
        public Task RecordPrivilegedRouteDeniedAsync(PrivilegedDenial d)
        {
            var isReader = d.CallerRole == Constants.GlobalRoles.GlobalReader;
            var severity = isReader ? OpsEventSeverity.Warning : OpsEventSeverity.Critical;
            var via = d.ClientSource ?? "direct";
            var tool = string.IsNullOrEmpty(d.McpToolName) ? string.Empty : $", tool {d.McpToolName}";
            return WriteAsync(OpsEventCategory.Security, OpsEventTypes.PrivilegedRouteDenied, severity,
                $"Privileged route denied: {d.Method} {d.Path} for {d.Upn ?? "(no upn)"} (role={d.CallerRole}, via {via}{tool})",
                d.TenantId, d.Upn ?? "System.PolicyEnforcement",
                new
                {
                    method = d.Method, path = d.Path, statusCode = d.StatusCode, reason = d.Reason, policy = d.Policy,
                    upn = d.Upn, oid = d.ObjectId, tid = d.TenantId, callerRole = d.CallerRole,
                    clientSource = d.ClientSource, mcpToolName = d.McpToolName, correlationId = d.CorrelationId,
                });
        }

        /// <summary>
        /// An application principal opened its first MCP session (no sign-in history for its key yet).
        /// Recorded against the application's HOME tenant (JWT tid) once; afterwards its calls show up in the
        /// per-user usage view like anyone else's.
        /// </summary>
        public Task RecordMcpServicePrincipalFirstSeenAsync(string tenantId, string principalKey, string applicationId, string objectId, string accessGrant)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.McpServicePrincipalFirstSeen, OpsEventSeverity.Info,
                $"Service principal {applicationId} opened its first MCP session (grant: {accessGrant})",
                tenantId, principalKey,
                new { applicationId, oid = objectId, tid = tenantId, accessGrant });

        /// <summary>
        /// Every report-upload slot of this instance was taken and a caller got 429
        /// (<c>ReportUploadGate</c>). Raised for the first refusal of a window only; the gate keeps the
        /// rest in the Warning trace. Recorded against the refused caller's tenant.
        /// </summary>
        public Task RecordReportUploadLimitReachedAsync(string route, int limit, TimeSpan window, string? tenantId, string? upn)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.ReportUploadLimitReached, OpsEventSeverity.Warning,
                $"Report upload limit reached: {limit} uploads in progress on this instance, a caller on {route} got 429; further refusals in the next {window.TotalMinutes:0} min stay in the Warning trace",
                tenantId, upn ?? "System.ReportUploadGate",
                new { route, limit, windowMinutes = (int)window.TotalMinutes, upn });

        /// <summary>
        /// Every slot of a rule-work gate of this instance was taken and a caller got 429
        /// (<c>RuleWorkGate</c>: dry-run, re-analysis or pattern test, D-410). Raised for the first
        /// refusal of a window only; the gate keeps the rest in the Warning trace. Recorded against
        /// the refused caller's tenant.
        /// </summary>
        public Task RecordRuleEvaluationLimitReachedAsync(string gate, int limit, TimeSpan window, string? tenantId, string? upn)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.RuleEvaluationLimitReached, OpsEventSeverity.Warning,
                $"Rule work limit reached: the {gate} gate has {limit} evaluations running on this instance and a caller got 429; further refusals in the next {window.TotalMinutes:0} min stay in the Warning trace",
                tenantId, upn ?? "System.RuleWorkGate",
                new { gate, limit, windowMinutes = (int)window.TotalMinutes, upn });

        /// <summary>
        /// A portal user asked for more e-mail updates confirmation mails than the limit allows and got
        /// 429. The caller raises it for the first refusal per instance and hour only. Recorded against
        /// the person's home tenant; the address never leaves the subscription row.
        /// </summary>
        public virtual Task RecordEmailUpdatesConfirmationLimitedAsync(string tenantId, string upn, int limit, int windowHours)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.EmailUpdatesConfirmationLimited, OpsEventSeverity.Warning,
                $"E-mail updates: {upn} asked for more than {limit} confirmation mails in {windowHours} hours and got 429; further refusals in the next hour stay in the Warning trace",
                tenantId, upn,
                new { limit, windowHours, upn });

        /// <summary>
        /// An account's role rows followed its UPN change (D-456), or would have in a dry run.
        /// <paramref name="summary"/> lists the rows per table, the target rows that won and the rows
        /// that vanished during the move. <paramref name="nothingFollowed"/> says why every row stayed
        /// under the previous UPN, when none moved. Recorded against the account's home tenant.
        /// </summary>
        public Task RecordPrincipalRenamedAsync(string tenantId, string objectId, string previousUpn, string upn,
            bool dryRun, bool warning, object summary, string? nothingFollowed = null)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.PrincipalRenamed,
                warning ? OpsEventSeverity.Warning : OpsEventSeverity.Info,
                dryRun
                    ? $"UPN change detected (dry run, nothing moved): {previousUpn} -> {upn}"
                    : nothingFollowed != null
                        ? $"UPN change detected, nothing followed: {nothingFollowed} ({upn})"
                        : $"UPN change followed: {previousUpn} -> {upn}",
                tenantId, upn,
                new { tid = tenantId, oid = objectId, previousUpn, upn, dryRun, summary });

        /// <summary>
        /// A UPN change was not followed (D-456): the new UPN belongs to another identity, Microsoft
        /// Entra assigns the previous or the new name to another tenant, the new UPN's unpinned binding
        /// would get its first pin from an account its token does not show to be a member of the tenant,
        /// a binding changed during the move, or a row could not be re-created after its old copy was
        /// deleted (<paramref name="details"/> then carries the row for a manual restore).
        /// </summary>
        public Task RecordPrincipalRenameRefusedAsync(string tenantId, string objectId, string previousUpn, string upn,
            string reason, object? details)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.PrincipalRenameRefused, OpsEventSeverity.Critical,
                $"UPN change not followed ({reason}): {previousUpn} -> {upn}",
                tenantId, upn,
                new { tid = tenantId, oid = objectId, previousUpn, upn, reason, details });

        /// <summary>
        /// A Global Admin granted, changed or removed a platform role on Global Users (D-461). Warning, every time: the
        /// only trail of platform role changes, which never reach a customer's audit log. Recorded against the person's
        /// home tenant (the tenant of the identity binding), the acting Global Admin as user. The message names that
        /// tenant: the role resolves for an account of it and of no other, whatever the name suggests.
        /// </summary>
        public virtual Task RecordPlatformRoleChangedAsync(PlatformRoleChange change, string by)
        {
            var bound = change.HomeTenantId == null ? "without an identity binding" : $"bound to tenant {change.HomeTenantId}";
            return WriteAsync(OpsEventCategory.Security, OpsEventTypes.PlatformRoleChanged, OpsEventSeverity.Warning,
                change switch
                {
                    { PreviousRole: null } => $"Platform role granted: {change.Upn} is now {change.Role}, {bound} (by {by})",
                    { Role: null } => $"Platform role removed: {change.Upn} was {change.PreviousRole}, {bound} (by {by})",
                    _ => $"Platform role changed: {change.Upn} {change.PreviousRole} -> {change.Role}, {bound} (by {by})",
                },
                change.HomeTenantId, by,
                new { upn = change.Upn, previousRole = change.PreviousRole, role = change.Role, by, homeTenantId = change.HomeTenantId });
        }

        /// <summary>
        /// A member entry is pinned to another account than the one signing in under its UPN (D-456).
        /// <paramref name="enforced"/> false = shadow mode: the entry still counted.
        /// </summary>
        public Task RecordMemberEntryBoundToOtherAccountAsync(string tenantId, string upn, bool enforced)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.MemberEntryBoundToOtherAccount, OpsEventSeverity.Warning,
                enforced
                    ? $"Member entry {upn} belongs to a previous account with this name; it confers nothing on the account now signing in"
                    : $"Member entry {upn} belongs to a previous account with this name (shadow mode: it still counted)",
                tenantId, upn,
                new { tid = tenantId, upn, enforced });

        /// <summary>
        /// The reporter's per-instance budget is spent: one Critical marker (same event type, so the same
        /// alert rule pushes it) that says further denials this window are trace-only. A storm is a
        /// stronger signal than any single denial — either someone is sweeping the GA surface with a
        /// valid token, or an operator script is misconfigured; both deserve the one push, neither
        /// deserves fifty.
        /// </summary>
        public Task RecordPrivilegedRouteDenialStormAsync(PrivilegedDenial last, int cap, TimeSpan window)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.PrivilegedRouteDenied, OpsEventSeverity.Critical,
                $"Privileged-route denial storm: {cap} events in {window.TotalMinutes:0} min on this instance; further denials stay in the Warning trace until the window resets (last: {last.Method} {last.Path} by {last.Upn ?? "(no upn)"})",
                last.TenantId, last.Upn ?? "System.PolicyEnforcement",
                new
                {
                    storm = true, cap, windowMinutes = (int)window.TotalMinutes,
                    lastMethod = last.Method, lastPath = last.Path, lastUpn = last.Upn, lastOid = last.ObjectId, lastTid = last.TenantId,
                    lastClientSource = last.ClientSource, lastMcpToolName = last.McpToolName,
                });

        /// <summary>
        /// Fired by <see cref="KillSwitchEvaluator"/> when a Kill signal was actually SERVED to
        /// an agent (as opposed to DeviceBlocked/VersionBlocked, which fire when the admin
        /// creates the rule). This is the delivery confirmation operators wire alert rules
        /// on — throttled at the evaluator (24h per tenant+serial+pattern) because a kill-blind
        /// old agent keeps hitting the endpoint every few seconds. Details carry
        /// <c>serialNumber</c> so the Ops Events detail modal's Block/Kill shortcuts deep-link.
        /// </summary>
        public Task RecordKillSignalDeliveredAsync(
            string tenantId, string? serialNumber, string? agentVersion, string? matchedPattern,
            string trigger, string channel)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.KillSignalDelivered, OpsEventSeverity.Warning,
                trigger == "version"
                    ? $"Kill signal delivered via {channel} to agent {agentVersion ?? "?"} on device {serialNumber ?? "?"} (pattern: {matchedPattern})"
                    : $"Kill signal delivered via {channel} to device {serialNumber ?? "?"}",
                tenantId, "System.KillSwitch",
                new { serialNumber, agentVersion, matchedPattern, trigger, channel });

        public Task RecordEmbeddedCertExpiringSoonAsync(string role, string subject, string thumbprint, DateTime notAfterUtc, int daysUntilExpiry)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.EmbeddedCertExpiringSoon, OpsEventSeverity.Warning,
                $"Newest embedded Intune {role.ToLowerInvariant()} '{subject}' expires in {daysUntilExpiry}d ({notAfterUtc:u}) - source a successor PEM and embed it before {notAfterUtc:yyyy-MM-dd}",
                null, "System.Maintenance",
                new { role, subject, thumbprint, notAfterUtc = notAfterUtc.ToString("u"), daysUntilExpiry });

        public Task RecordEmbeddedCertExpiringUrgentAsync(string role, string subject, string thumbprint, DateTime notAfterUtc, int daysUntilExpiry)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.EmbeddedCertExpiringUrgent, OpsEventSeverity.Error,
                $"URGENT: newest embedded Intune {role.ToLowerInvariant()} '{subject}' expires in {daysUntilExpiry}d ({notAfterUtc:u}) and no successor is in the bundle - agent mTLS will break without rotation",
                null, "System.Maintenance",
                new { role, subject, thumbprint, notAfterUtc = notAfterUtc.ToString("u"), daysUntilExpiry });

        public Task RecordEmbeddedCertExpiredAsync(string role, string subject, string thumbprint, DateTime notAfterUtc, int daysUntilExpiry)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.EmbeddedCertExpired, OpsEventSeverity.Critical,
                daysUntilExpiry < 0
                    ? $"CRITICAL: newest embedded Intune {role.ToLowerInvariant()} '{subject}' EXPIRED {-daysUntilExpiry}d ago ({notAfterUtc:u}) and no successor is embedded - agent mTLS validation broken"
                    : $"CRITICAL: newest embedded Intune {role.ToLowerInvariant()} '{subject}' expires in {daysUntilExpiry}d ({notAfterUtc:u}) and no successor is embedded",
                null, "System.Maintenance",
                new { role, subject, thumbprint, notAfterUtc = notAfterUtc.ToString("u"), daysUntilExpiry });

        public Task RecordEmbeddedCertBundleEmptyAsync()
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.EmbeddedCertBundleEmpty, OpsEventSeverity.Critical,
                "No embedded Intune root certificates loaded - agent mTLS validator is failing closed for ALL clients",
                null, "System.Maintenance", new { });

        public Task RecordSignalRConnectionsHighAsync(int observed, int limit, int percent, string resourceId)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.SignalRConnectionsHigh, OpsEventSeverity.Warning,
                $"SignalR concurrent connections at {percent}% of plan limit ({observed}/{limit}) - watch for 429s; consider adding units before saturation",
                null, "System.Monitoring",
                new { metric = "ConnectionCount", aggregation = "Maximum", windowMinutes = 60, observed, limit, percent, resourceId });

        public Task RecordSignalRConnectionsCriticalAsync(int observed, int limit, int percent, string resourceId)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.SignalRConnectionsCritical, OpsEventSeverity.Error,
                $"CRITICAL: SignalR concurrent connections at {percent}% of plan limit ({observed}/{limit}) - new client connections will be 429'd at 100%; add units now",
                null, "System.Monitoring",
                new { metric = "ConnectionCount", aggregation = "Maximum", windowMinutes = 60, observed, limit, percent, resourceId });

        public Task RecordSignalRMessagesHighAsync(long observed, long limit, int percent, string resourceId)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.SignalRMessagesHigh, OpsEventSeverity.Warning,
                $"SignalR daily message count at {percent}% of included plan quota ({observed}/{limit}) - resets at 00:00 UTC; overage is billed per extra million messages",
                null, "System.Monitoring",
                new { metric = "MessageCount", aggregation = "Total", windowDay = "UTC", observed, limit, percent, resourceId });

        public Task RecordSignalRMessagesCriticalAsync(long observed, long limit, int percent, string resourceId)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.SignalRMessagesCritical, OpsEventSeverity.Error,
                $"CRITICAL: SignalR daily message count at {percent}% of included plan quota ({observed}/{limit}) - overage beyond 100% is billed per extra million messages; review traffic or add units",
                null, "System.Monitoring",
                new { metric = "MessageCount", aggregation = "Total", windowDay = "UTC", observed, limit, percent, resourceId });

        public Task RecordPoisonQueueBacklogHighAsync(string queueName, long count, int threshold)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.PoisonQueueBacklogHigh, OpsEventSeverity.Warning,
                $"Poison queue '{queueName}' backlog at {count} message(s) (threshold: {threshold}) — async worker handler failing repeatedly; inspect dead-letter contents",
                null, "System.Maintenance",
                new { queueName, count, threshold });

        public Task RecordPoisonQueueBacklogCriticalAsync(string queueName, long count, int threshold)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.PoisonQueueBacklogCritical, OpsEventSeverity.Error,
                $"CRITICAL: poison queue '{queueName}' backlog at {count} messages (threshold: {threshold}) — sustained handler failure, downstream work is silently dropping",
                null, "System.Maintenance",
                new { queueName, count, threshold });

        // ── Critical-Table Backup ─────────────────────────────────────────────

        /// <summary>
        /// Backup run finished with all tables successfully captured. Info-level — visible in the timeline, not alertable by default.
        /// <paramref name="prunedBackups"/>/<paramref name="pruneError"/> carry the timer's retention pass (null when the run did not prune).
        /// </summary>
        public Task RecordCriticalTableBackupCompletedAsync(string backupId, int tableCount, int durationMs, string container, string manifestBlobName, string triggeredBy, int? prunedBackups, string? pruneError)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.CriticalTableBackupCompleted, OpsEventSeverity.Info,
                $"Critical-table backup {backupId} completed: {tableCount} tables, {durationMs}ms (triggeredBy={triggeredBy}){DescribePrune(prunedBackups, pruneError)}",
                null, "System.Maintenance",
                new { backupId, tableCount, durationMs, container, manifestBlobName, triggeredBy, prunedBackups, pruneError });

        /// <summary>Backup run wrote a manifest but at least one table Failed or Skipped. Warning-level — operator should inspect manifest perTableFailures.</summary>
        public Task RecordCriticalTableBackupPartialAsync(string backupId, int totalTables, int failedOrSkipped, int durationMs, string container, string manifestBlobName, string triggeredBy, int? prunedBackups, string? pruneError)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.CriticalTableBackupPartial, OpsEventSeverity.Warning,
                $"Critical-table backup {backupId} PARTIAL: {failedOrSkipped}/{totalTables} tables failed or skipped, manifest written ({durationMs}ms, triggeredBy={triggeredBy}){DescribePrune(prunedBackups, pruneError)}",
                null, "System.Maintenance",
                new { backupId, totalTables, failedOrSkipped, durationMs, container, manifestBlobName, triggeredBy, prunedBackups, pruneError });

        private static string DescribePrune(int? prunedBackups, string? pruneError)
            => pruneError != null ? $"; retention pass FAILED: {pruneError}"
             : prunedBackups is { } n ? $"; {n} expired backup(s) deleted"
             : string.Empty;

        /// <summary>Backup run never produced a valid manifest (fatal exception, storage outage). Error-level. Queue-path emits this AFTER 5x retry + poison-move; timer emits immediately.</summary>
        public Task RecordCriticalTableBackupFailedAsync(string? backupId, string errorMessage, string triggeredBy)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.CriticalTableBackupFailed, OpsEventSeverity.Error,
                $"Critical-table backup FAILED (backupId={backupId ?? "n/a"}, triggeredBy={triggeredBy}): {errorMessage}",
                null, "System.Maintenance",
                new { backupId, errorMessage, triggeredBy });

        /// <summary>Backup or restore was skipped because the maintenance lease was already held by another job. Info-level — not a failure.</summary>
        public Task RecordCriticalTableBackupSkippedLockedAsync(string reason, string triggeredBy)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.CriticalTableBackupSkippedLocked, OpsEventSeverity.Info,
                $"Critical-table backup skipped — {reason} (triggeredBy={triggeredBy})",
                null, "System.Maintenance",
                new { reason, triggeredBy });

        /// <summary>
        /// A GA operator restored a single row from a backup (plan §PR2). Warning-level
        /// because the restore overwrote (or created) live data via ETag-CAS — operators
        /// frequently want an alert for this event so a parallel admin sees the
        /// audit trail in near-real-time. Payload carries the canonical
        /// <c>{ container, blobName }</c> only — no SAS URL, per plan §Medium #6.
        /// </summary>
        public Task RecordBackupRowRestoredAsync(
            string backupId, string tableName, string partitionKey, string rowKey, string actor, string outcome)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.BackupRowRestored, OpsEventSeverity.Warning,
                $"Critical-table row restored: {tableName} (pk='{partitionKey}', rk='{rowKey}') from backup {backupId} by {actor} → {outcome}",
                null, actor,
                new
                {
                    backupId,
                    tableName,
                    partitionKey,
                    rowKey,
                    outcome,
                    container = AutopilotMonitor.Shared.Constants.BlobContainers.CriticalTableBackups,
                    blobName = $"{backupId}/{tableName}.ndjson",
                });

        // ── Tenant ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Fired when a departing admin submits free-form feedback in the offboarding
        /// drain-barrier banner. Information-tier — not actionable in itself, but the kind
        /// of signal product wants to be notified about so feedback gets read promptly.
        /// </summary>
        public Task RecordOffboardingFeedbackReceivedAsync(
            string tenantId, string submittedBy, string? domainName, string historyRowKey, string feedbackId)
        {
            var tenantLabel = TenantLabel(tenantId, domainName);

            var details = new Dictionary<string, object?>
            {
                ["domainName"] = domainName,
                ["historyRowKey"] = historyRowKey,
                ["feedbackId"] = feedbackId,
                ["portalPath"] = Constants.PortalUserFeedbackEntryPath(feedbackId),
            };

            return WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.OffboardingFeedbackReceived, OpsEventSeverity.Info,
                $"Offboarding feedback received from {tenantLabel}",
                tenantId, submittedBy, details);
        }

        /// <summary>
        /// Fired when a member of a tenant sends feedback from the portal's help menu. Info. Message and
        /// details carry neither the text nor the sender, so an alert channel receives no personal data;
        /// the text is read in the portal (User Feedback). The UPN is only the row's UserId, which the
        /// dispatch never forwards.
        /// </summary>
        public Task RecordFeedbackReceivedAsync(
            string tenantId, string submittedBy, string? domainName, string feedbackId, int length, bool hasContactEmail)
        {
            var tenantLabel = TenantLabel(tenantId, domainName);

            var details = new Dictionary<string, object?>
            {
                ["domainName"] = domainName,
                ["feedbackId"] = feedbackId,
                ["length"] = length,
                ["hasContactEmail"] = hasContactEmail,
                ["portalPath"] = Constants.PortalUserFeedbackEntryPath(feedbackId),
            };

            return WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.FeedbackReceived, OpsEventSeverity.Info,
                $"Feedback received from {tenantLabel}",
                tenantId, submittedBy, details);
        }

        /// <summary>
        /// Fired when a member rates the portal in the feedback bubble — at most once per person, never
        /// for a dismissal. Info. Like <see cref="RecordFeedbackReceivedAsync"/>, message and details carry
        /// neither the comment nor the sender: only the entry's id, the stars and the comment length; the comment
        /// is read in the portal (User Feedback).
        /// </summary>
        public Task RecordFeedbackRatingReceivedAsync(
            string tenantId, string submittedBy, string? domainName, string feedbackId, int rating, int commentLength)
        {
            var details = new Dictionary<string, object?>
            {
                ["domainName"] = domainName,
                ["feedbackId"] = feedbackId,
                ["rating"] = rating,
                ["commentLength"] = commentLength,
                ["portalPath"] = Constants.PortalUserFeedbackEntryPath(feedbackId),
            };

            return WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.FeedbackRatingReceived, OpsEventSeverity.Info,
                $"Feedback rating {rating}/5 received from {TenantLabel(tenantId, domainName)}",
                tenantId, submittedBy, details);
        }

        public Task RecordTenantOffboardedAsync(string tenantId, string performedBy, Dictionary<string, int> deletedCounts, string? domainName = null)
        {
            var tenantLabel = TenantLabel(tenantId, domainName);

            // Wrap deletedCounts + domainName so the OpsEvents details panel still surfaces the
            // per-table counts AND the domain (needed because Table Storage is gone by emit time).
            var details = new Dictionary<string, object?>
            {
                ["domainName"] = domainName,
                ["deletedCounts"] = deletedCounts,
            };

            return WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.TenantOffboarded, OpsEventSeverity.Warning,
                $"Tenant {tenantLabel} offboarded — all data deleted",
                tenantId, performedBy, details);
        }

        /// <summary>
        /// Fired by the tenant-offboarding worker when the cascade fails closed (kill-switch
        /// active mid-enqueue, drain timeout, expectations blob corruption, ETag/CAS exhaustion,
        /// SafeWipe verify abort, …). Marker stays Failed until operator action; this event is
        /// the routable signal that something needs human attention. Plan Rev-4 Q2.
        /// </summary>
        public Task RecordTenantOffboardingFailedAsync(
            string tenantId, string performedBy, string failedPhase, string errorMessage,
            int retryCount, string? domainName = null)
        {
            var tenantLabel = TenantLabel(tenantId, domainName);

            return WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.TenantOffboardingFailed, OpsEventSeverity.Error,
                $"Tenant {tenantLabel} offboarding failed at phase '{failedPhase}': {errorMessage}",
                tenantId, performedBy,
                new { domainName, failedPhase, errorMessage, retryCount });
        }

        /// <summary>
        /// Fired by the tenant-auto-approve queue worker when a new signup was activated
        /// automatically (AutoApproveNewTenants enabled). Info-tier audit + routable
        /// signal so the operator sees which tenants entered without a manual approval click.
        /// Dual-registered in OpsAlertRulesSection.tsx OPS_EVENT_TYPES
        /// (memory feedback_ops_event_types_dual_register).
        /// </summary>
        public Task RecordTenantAutoApprovedAsync(string tenantId, string? domainName, string signupUpn)
        {
            var tenantLabel = TenantLabel(tenantId, domainName);
            return WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.TenantAutoApproved, OpsEventSeverity.Info,
                $"Tenant {tenantLabel} was auto-activated after signup (signup by {signupUpn})",
                tenantId, "System (auto-approve)", new { domainName, signupUpn });
        }

        // ── Activation welcome mail ──
        // The mail is a courtesy side effect that fails soft, which used to make every failure
        // mode invisible: the "no address" and "provider rejected" branches only wrote
        // LogInformation, and worker application logs never reach Application Insights below
        // Warning. Between 2026-08-21 and 2026-08-26 that hid a total stop of the welcome mail.
        // These three types are the visible record. All dual-registered in
        // OpsAlertRulesSection.tsx OPS_EVENT_TYPES (memory feedback_ops_event_types_dual_register).

        /// <summary>The provider accepted the activation welcome mail. Info-tier confirmation.</summary>
        public Task RecordWelcomeEmailSentAsync(string tenantId, string? domainName, string toEmail, string addressSource)
        {
            var tenantLabel = TenantLabel(tenantId, domainName);
            return WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.WelcomeEmailSent, OpsEventSeverity.Info,
                $"Welcome email sent to {toEmail} for tenant {tenantLabel} (address from {addressSource})",
                tenantId, "System.Activation", new { domainName, toEmail, addressSource });
        }

        /// <summary>
        /// The tenant was activated but no welcome mail went out, because no address could be
        /// resolved (neither the activation-page address nor the tenant contact address).
        /// Warning-tier: nothing is broken technically, but a customer was onboarded in silence.
        /// </summary>
        public Task RecordWelcomeEmailSkippedAsync(string tenantId, string? domainName, string reason)
        {
            var tenantLabel = TenantLabel(tenantId, domainName);
            return WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.WelcomeEmailSkipped, OpsEventSeverity.Warning,
                $"No welcome email for tenant {tenantLabel} — {reason}",
                tenantId, "System.Activation", new { domainName, reason });
        }

        /// <summary>
        /// An address was resolved and handed to the provider, which did not accept it (or the
        /// send threw). Error-tier: this one IS a defect — provider key, rejection or outage.
        /// </summary>
        public Task RecordWelcomeEmailFailedAsync(string tenantId, string? domainName, string toEmail, string reason)
        {
            var tenantLabel = TenantLabel(tenantId, domainName);
            return WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.WelcomeEmailFailed, OpsEventSeverity.Error,
                $"Welcome email to {toEmail} failed for tenant {tenantLabel} — {reason}",
                tenantId, "System.Activation", new { domainName, toEmail, reason });
        }

        // ── Offboarding farewell mail ──
        // Same shape as the welcome mail above, for the same reason: the send fails soft and its
        // success log is Information, so without these events a lost farewell mail (2026-09-22:
        // a tenant WITH a captured address, no trace either way) leaves no record at all.
        // Dispatched by TenantOffboardingHandler after History → Completed. All three
        // dual-registered in OpsAlertRulesSection.tsx OPS_EVENT_TYPES.

        /// <summary>The provider accepted the farewell mail. Info-tier confirmation.</summary>
        public Task RecordFarewellEmailSentAsync(string tenantId, string? domainName, string toEmail)
        {
            var tenantLabel = TenantLabel(tenantId, domainName);
            return WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.FarewellEmailSent, OpsEventSeverity.Info,
                $"Farewell email sent to {toEmail} for offboarded tenant {tenantLabel}",
                tenantId, "System.Offboarding", new { domainName, toEmail });
        }

        /// <summary>
        /// The offboarding completed but no farewell mail went out because no contact address
        /// was captured before the wipe. Warning-tier: nothing is broken, but a customer left
        /// without the "sorry to see you go" and its feedback channels.
        /// </summary>
        public Task RecordFarewellEmailSkippedAsync(string tenantId, string? domainName, string reason)
        {
            var tenantLabel = TenantLabel(tenantId, domainName);
            return WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.FarewellEmailSkipped, OpsEventSeverity.Warning,
                $"No farewell email for offboarded tenant {tenantLabel} — {reason}",
                tenantId, "System.Offboarding", new { domainName, reason });
        }

        /// <summary>
        /// An address was captured and the mail did not go out: provider refused, provider not
        /// configured, or the send threw. Error-tier — this one IS a defect.
        /// </summary>
        public Task RecordFarewellEmailFailedAsync(string tenantId, string? domainName, string toEmail, string reason)
        {
            var tenantLabel = TenantLabel(tenantId, domainName);
            return WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.FarewellEmailFailed, OpsEventSeverity.Error,
                $"Farewell email to {toEmail} failed for offboarded tenant {tenantLabel} — {reason}",
                tenantId, "System.Offboarding", new { domainName, toEmail, reason });
        }

        // ── Tenant trial lifecycle (informational — enforcement is read-time) ──
        // Both types are dual-registered in OpsAlertRulesSection.tsx OPS_EVENT_TYPES
        // (memory feedback_ops_event_types_dual_register). Dispatched by TrialExpirySweepFunction.

        /// <summary>
        /// A Pro trial was started — the conversion moment. Fired from BOTH plan write paths:
        /// the tenant-admin self-service POST and a GA grant/extension via PATCH plan
        /// (<paramref name="selfService"/> tells them apart). Info-tier, but the event a
        /// sales/support channel is typically bound to, so the payload carries who to contact
        /// (address + company name) rather than only the tenant GUID.
        /// </summary>
        public Task RecordTenantTrialStartedAsync(
            string tenantId, string? domainName, string? contactEmail, string? companyName,
            DateTime? trialStartedUtc, DateTime? trialExpiresUtc, string grantedBy, bool selfService)
        {
            var tenantLabel = TenantLabel(tenantId, domainName);
            var expiryNote = trialExpiresUtc is DateTime expiry
                ? $"until {expiry:yyyy-MM-dd HH:mm}Z"
                : "with no end date set";
            var origin = selfService ? "self-service" : "granted by an operator";
            return WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.TenantTrialStarted, OpsEventSeverity.Info,
                $"Pro trial started for tenant {tenantLabel} {expiryNote} ({origin}, by {grantedBy})",
                tenantId, grantedBy,
                new { domainName, contactEmail, companyName, trialStartedUtc, trialExpiresUtc, grantedBy, selfService });
        }

        /// <summary>Heads-up: a Pro trial ends within the next few days. Info-tier visibility signal.</summary>
        public Task RecordTenantTrialExpiringAsync(string tenantId, string? domainName, DateTime trialExpiresUtc, int daysLeft)
        {
            var tenantLabel = TenantLabel(tenantId, domainName);
            return WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.TenantTrialExpiring, OpsEventSeverity.Info,
                $"Pro trial for tenant {tenantLabel} expires in {daysLeft} day(s) ({trialExpiresUtc:yyyy-MM-dd HH:mm}Z)",
                tenantId, "System.TrialSweep", new { domainName, trialExpiresUtc, daysLeft });
        }

        /// <summary>
        /// A Pro trial expired within the last sweep window — the tenant silently degraded
        /// to Community at read time (retention cap, rate limits, MSP delegation, MCP plan).
        /// Warning-tier: a conversion moment an operator likely wants an alert for.
        /// </summary>
        public Task RecordTenantTrialExpiredAsync(string tenantId, string? domainName, DateTime trialExpiredUtc)
        {
            var tenantLabel = TenantLabel(tenantId, domainName);
            return WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.TenantTrialExpired, OpsEventSeverity.Warning,
                $"Pro trial for tenant {tenantLabel} expired ({trialExpiredUtc:yyyy-MM-dd HH:mm}Z) — tenant is now Community",
                tenantId, "System.TrialSweep", new { domainName, trialExpiredUtc });
        }

        // ── Plan downgrade / retention grace (informational — enforcement is read-time) ──
        // All three types are dual-registered in OpsAlertRulesSection.tsx OPS_EVENT_TYPES
        // (memory feedback_ops_event_types_dual_register). Downgraded is dispatched by
        // PlanManagementFunction, the grace events by TrialExpirySweepFunction.

        /// <summary>
        /// A GA plan mutation dropped the tenant's EFFECTIVE edition Pro → Community. The
        /// retention downgrade grace period starts now; data older than the Community cap is
        /// deleted only after it ends. Warning-tier: the business moment (e.g. non-payment)
        /// an operator wants a ping for.
        /// </summary>
        public Task RecordTenantPlanDowngradedAsync(
            string tenantId, string? domainName, string caller, DateTime? retentionGraceEndsUtc, int storedRetentionDays)
        {
            var tenantLabel = TenantLabel(tenantId, domainName);
            var graceNote = retentionGraceEndsUtc is DateTime graceEnd
                ? $"retention grace until {graceEnd:yyyy-MM-dd HH:mm}Z"
                : "no retention grace applicable";
            return WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.TenantPlanDowngraded, OpsEventSeverity.Warning,
                $"Tenant {tenantLabel} was downgraded Pro → Community by {caller} — {graceNote} (stored retention {storedRetentionDays}d)",
                tenantId, caller, new { domainName, retentionGraceEndsUtc, storedRetentionDays });
        }

        /// <summary>
        /// Heads-up: a downgraded tenant's retention grace ends within the next few days —
        /// after that, the sweep enforces the Community cap and deletes the older data.
        /// Emitted only for tenants that actually have data at risk (stored retention above
        /// the Community cap). Re-fired daily during the heads-up window (no dedup state).
        /// </summary>
        public Task RecordTenantRetentionGraceExpiringAsync(
            string tenantId, string? domainName, DateTime graceEndsUtc, int daysLeft, int storedRetentionDays)
        {
            var tenantLabel = TenantLabel(tenantId, domainName);
            return WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.TenantRetentionGraceExpiring, OpsEventSeverity.Warning,
                $"Retention grace for downgraded tenant {tenantLabel} ends in {daysLeft} day(s) ({graceEndsUtc:yyyy-MM-dd HH:mm}Z) — " +
                $"data older than the Community cap will then be deleted (stored retention {storedRetentionDays}d)",
                tenantId, "System.TrialSweep", new { domainName, graceEndsUtc, daysLeft, storedRetentionDays });
        }

        /// <summary>
        /// A downgraded tenant's retention grace ended within the last sweep window — from now
        /// on the retention sweep enforces the Community cap and starts deleting the older data.
        /// Last call for a GA intervention (re-upgrade / retention decision).
        /// </summary>
        public Task RecordTenantRetentionGraceEndedAsync(
            string tenantId, string? domainName, DateTime graceEndedUtc, int storedRetentionDays)
        {
            var tenantLabel = TenantLabel(tenantId, domainName);
            return WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.TenantRetentionGraceEnded, OpsEventSeverity.Warning,
                $"Retention grace for downgraded tenant {tenantLabel} ended ({graceEndedUtc:yyyy-MM-dd HH:mm}Z) — " +
                $"the Community retention cap is now enforced and older data will be deleted (stored retention {storedRetentionDays}d)",
                tenantId, "System.TrialSweep", new { domainName, graceEndedUtc, storedRetentionDays });
        }

        /// <summary>
        /// F3 regression radar (insights spec §F3): an analyze rule's 7-day hit rate rose ≥2×
        /// over its 28-day baseline with disjoint Wilson intervals. Fired ONCE per episode (the
        /// notification-tracker row is the dedup); the message carries the full numbers so the
        /// event is verifiable without a portal round-trip. Dimension wording is correlation
        /// only — never causal. Dual-registered in the web OPS_EVENT_TYPES catalog
        /// (memory: feedback_ops_event_types_dual_register).
        /// </summary>
        public Task RecordRuleFrequencyRegressionAsync(
            string tenantId, string ruleId, string ruleTitle,
            int windowFireCount, int windowSessionCount, double windowRatePct,
            int baselineFireCount, int baselineSessionCount, double baselineRatePct,
            double? lift, string? dimensionSummary)
            => WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.RuleFrequencyRegression, OpsEventSeverity.Warning,
                string.Create(CultureInfo.InvariantCulture,
                    $"Rule '{ruleTitle}' ({ruleId}) fired in {windowFireCount}/{windowSessionCount} sessions ({windowRatePct}%) over 7d " +
                    $"vs {baselineRatePct}% baseline ({baselineFireCount}/{baselineSessionCount} over 28d)") +
                LiftSuffix(lift, " — new signal (no baseline fires)") +
                (string.IsNullOrEmpty(dimensionSummary) ? string.Empty : $". {dimensionSummary}"),
                tenantId, "System.Maintenance",
                new
                {
                    ruleId,
                    windowFireCount,
                    windowSessionCount,
                    windowRatePct,
                    baselineFireCount,
                    baselineSessionCount,
                    baselineRatePct,
                    lift,
                });

        /// <summary>
        /// An analysis run stopped a rule (D-410): a regex hit its match timeout, the rule used up
        /// its share of the run, or the run used up its whole budget in this rule (<paramref name="endsRun"/>)
        /// and left <paramref name="skippedRules"/> later rules unevaluated. Warning for a tenant's
        /// custom rule, Error for a built-in or community rule. <c>RuleEvaluationStopReporter</c>
        /// throttles it; every stop is also in the Warning trace.
        /// </summary>
        public Task RecordRuleEvaluationStoppedAsync(
            string tenantId, string sessionId, string ruleId, string reason, bool isCatalogRule, bool endsRun, string runKind, int skippedRules)
            => WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.RuleEvaluationStopped,
                isCatalogRule ? OpsEventSeverity.Error : OpsEventSeverity.Warning,
                endsRun
                    ? $"The {runKind} analysis of session {sessionId} used up its time budget in rule {ruleId}; {skippedRules} later rule(s) were not evaluated and kept their previous results"
                    : reason == EvaluationStopReasons.RegexTimeout
                        ? $"Rule {ruleId} stopped in the {runKind} analysis of session {sessionId}: a regex hit its match timeout; the rule kept its previous result, the run went on"
                        : $"Rule {ruleId} stopped in the {runKind} analysis of session {sessionId}: it used up its share of the run's time; the rule kept its previous result, the run went on",
                tenantId, "System.RuleEngine",
                new { ruleId, reason, catalogRule = isCatalogRule, endsRun, sessionId, runKind, skippedRules });

        /// <summary>
        /// An MCP caller ran into a daily or monthly request quota of its home tenant (<paramref name="level"/>
        /// <c>user</c> = the account's own window, <c>tenant</c> = the organization's) and was answered 429.
        /// <c>McpQuotaEnforcementMiddleware</c> raises it for the first refusal per instance, account or
        /// organization, window and period; every refusal is also in the Warning trace.
        /// </summary>
        public Task RecordMcpQuotaExceededAsync(
            string tenantId, string principal, string level, string scope, string plan, long limit, long used, DateTime resetUtc)
            => WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.McpQuotaExceeded, OpsEventSeverity.Info,
                level == McpQuotaLevel.Tenant
                    ? $"MCP {scope} request quota of the organization reached ({used}/{limit}, plan '{plan}'); its members get 429 until {resetUtc:yyyy-MM-ddTHH:mm:ss}Z"
                    : $"MCP {scope} request quota of {principal} reached ({used}/{limit}, plan '{plan}'); 429 until {resetUtc:yyyy-MM-ddTHH:mm:ss}Z",
                tenantId, principal,
                new { level, scope, plan, limit, used, resetUtc = $"{resetUtc:yyyy-MM-ddTHH:mm:ss}Z" });

        /// <summary>
        /// App-version duration regression radar: an app's newest version installs with a median
        /// duration ≥2× (and ≥5 min absolute) over the previous version's median. Fired ONCE per
        /// (app, version) episode (the notification-tracker row is the dedup); the message
        /// carries the full numbers so the event is verifiable without a portal round-trip.
        /// Dual-registered in the web OPS_EVENT_TYPES catalog
        /// (memory: feedback_ops_event_types_dual_register).
        /// </summary>
        public Task RecordAppVersionDurationRegressionAsync(
            string tenantId, string appName, string source, string currentVersion, string previousVersion,
            int currentMedianSeconds, int previousMedianSeconds,
            int currentMeasuredCount, int previousMeasuredCount, double lift)
            => WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.AppVersionDurationRegression, OpsEventSeverity.Warning,
                string.Create(CultureInfo.InvariantCulture,
                    $"App '{appName}' median install duration rose from {Math.Round(previousMedianSeconds / 60.0, 1)} to " +
                    $"{Math.Round(currentMedianSeconds / 60.0, 1)} min after version {currentVersion} " +
                    $"({currentMeasuredCount} measured installs vs {previousMeasuredCount} on {previousVersion}) — lift {lift}x"),
                tenantId, "System.Maintenance",
                new
                {
                    appName,
                    source,
                    currentVersion,
                    previousVersion,
                    currentMedianSeconds,
                    previousMedianSeconds,
                    currentMeasuredCount,
                    previousMeasuredCount,
                    lift,
                });

        /// <summary>
        /// Verdict-calibration drift radar (internal/docs/backend/verdict-calibration.md): a verdict
        /// path's share of sessions doubled over its 28d baseline, the silence share
        /// (sweep+maxlife — agent went quiet, backend had to decide) doubled, or the pure
        /// fallthrough rule r6 decides ≥20 % of classifier verdicts. Operator-only diagnostic —
        /// there is deliberately NO tenant bell. Fired ONCE per (kind, path, status) episode
        /// (tracker-deduped). Dual-registered in the web OPS_EVENT_TYPES catalog
        /// (memory: feedback_ops_event_types_dual_register).
        /// </summary>
        public Task RecordVerdictCalibrationDriftAsync(
            string tenantId, string kind, string verdictPath, string status,
            int windowHitCount, int windowSessionCount, double windowRatePct,
            int baselineHitCount, int baselineSessionCount, double baselineRatePct,
            double? lift, string? dimensionSummary)
            => WriteAsync(OpsEventCategory.Maintenance, OpsEventTypes.VerdictCalibrationDrift, OpsEventSeverity.Warning,
                string.Create(CultureInfo.InvariantCulture,
                    $"Verdict calibration [{kind}] {verdictPath}/{status}: {windowHitCount}/{windowSessionCount} ({windowRatePct}%) over 7d " +
                    $"vs {baselineRatePct}% baseline ({baselineHitCount}/{baselineSessionCount} over 28d)") +
                LiftSuffix(lift, string.Empty) +
                (string.IsNullOrEmpty(dimensionSummary) ? string.Empty : $". {dimensionSummary}"),
                tenantId, "System.Maintenance",
                new
                {
                    kind,
                    verdictPath,
                    status,
                    windowHitCount,
                    windowSessionCount,
                    windowRatePct,
                    baselineHitCount,
                    baselineSessionCount,
                    baselineRatePct,
                    lift,
                });

        /// <summary>The regression messages' " — lift 2.6x" in invariant culture, or <paramref name="withoutLift"/>.</summary>
        private static string LiftSuffix(double? lift, string withoutLift)
            => lift.HasValue ? string.Create(CultureInfo.InvariantCulture, $" — lift {lift.Value}x") : withoutLift;

        /// <summary>
        /// A tenant admin turned on-demand diagnostics upload on or off — the capability behind
        /// the session-detail Collect Logs button (portal Settings, the Collect Logs quick-config
        /// dialog, MCP manage_tenant_config(action="update"), or a config revert). Fires only on the flip, not on
        /// every diagnostics edit (<see cref="DiagnosticsUploadConfigChange.Detect"/>).
        /// Info-tier. The Collect Logs quick-config dialog (source <c>portal-collect-logs</c>)
        /// gets its own type <c>CollectLogsQuickConfigEnabled</c> so a rule can push on exactly
        /// "someone clicked Collect Logs and switched on Hosted upload" without also firing on
        /// Settings-page edits; every other enable path is <c>DiagnosticsUploadEnabled</c>.
        /// Dual-register per memory feedback_ops_event_types_dual_register.
        /// </summary>
        public Task RecordDiagnosticsUploadConfigChangedAsync(
            string tenantId, string? domainName, DiagnosticsUploadConfigChange change, string changedBy, string source)
        {
            var tenantLabel = TenantLabel(tenantId, domainName);
            var quickConfig = string.Equals(source, Functions.Config.PatchTenantConfigurationFieldsFunction.CollectLogsSource, StringComparison.Ordinal);
            if (change.Enabled && quickConfig)
            {
                return WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.CollectLogsQuickConfigEnabled, OpsEventSeverity.Info,
                    $"Collect Logs: {changedBy} enabled diagnostics upload for tenant {tenantLabel} via the session quick-config dialog (destination {change.Destination ?? "?"}, mode {change.Mode})",
                    tenantId, changedBy, new { domainName, change.Destination, change.Mode, source });
            }

            return change.Enabled
                ? WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.DiagnosticsUploadEnabled, OpsEventSeverity.Info,
                    $"Diagnostics upload enabled for tenant {tenantLabel} (destination {change.Destination ?? "?"}, mode {change.Mode}) via {source} by {changedBy}",
                    tenantId, changedBy, new { domainName, change.Destination, change.Mode, source })
                : WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.DiagnosticsUploadDisabled, OpsEventSeverity.Info,
                    $"Diagnostics upload disabled for tenant {tenantLabel} (mode {change.Mode}) via {source} by {changedBy}",
                    tenantId, changedBy, new { domainName, change.Destination, change.Mode, source });
        }

        // ── Agent ──────────────────────────────────────────────────────────────

        /// <summary>
        /// A portal user queued a ServerAction for a live session (Collect Logs =
        /// <c>request_diagnostics</c>, quick-config = <c>rotate_config</c>, admin
        /// <c>terminate_session</c>). Rule-engine-queued actions do NOT pass through here —
        /// this is the "who uses the on-demand controls, and how often" signal.
        /// Dual-register per memory feedback_ops_event_types_dual_register.
        /// </summary>
        public Task RecordSessionActionQueuedAsync(string tenantId, string sessionId, string actionType, string? reason, string queuedBy)
            => WriteAsync(OpsEventCategory.Agent, OpsEventTypes.SessionActionQueued, OpsEventSeverity.Info,
                $"Server action '{actionType}' queued for session {sessionId} by {queuedBy}: {reason}",
                tenantId, queuedBy, new { sessionId, actionType, reason });

        public Task RecordSessionTimeoutsAsync(string tenantId, int sessionCount, int timeoutHours)
            => WriteAsync(OpsEventCategory.Agent, OpsEventTypes.SessionTimeouts, OpsEventSeverity.Info,
                $"{sessionCount} session(s) timed out after {timeoutHours}h",
                tenantId, "System.Maintenance", new { sessionCount, timeoutHours });

        /// <summary>
        /// An agent reported its absolute session-age emergency break (48h cap) over the
        /// emergency channel — it cleaned itself up and exited. This is the "are we silently
        /// losing agents?" signal; emitted by <see cref="Functions.Ingest.ReportAgentErrorFunction"/>
        /// once per break report (for a session with a row, guarded by the timeline-event
        /// idempotency check). Severity, <paramref name="sessionStatusAtBreak"/> and
        /// <paramref name="context"/> come from <c>ReportAgentErrorFunction.ClassifyEmergencyBreak</c>:
        /// Warning only when the session was still open (the break IS the verdict — alert-rule
        /// worthy) or its row could not be read. The 2026-09-03 audit found 224 of 269 breaks in
        /// three days were late cleanups on terminal sessions, the 2026-09-28 sweep that 115 of 160
        /// remaining Warnings named sessions that never registered; as Warnings both buried the real
        /// ones. <paramref name="sessionAgeHours"/> is the agent-measured age (null for agents that
        /// predate the field) — it separates a break just past the cap from a device that slept for
        /// weeks, which the backend cannot tell from its own rows. <paramref name="priorRegistrationFailure"/>
        /// is the agent's record of earlier starts that never registered (bounded by the caller;
        /// null when none or for older agents) — for a session without a row the only account of why.
        /// </summary>
        public Task RecordAgentEmergencyBreakAsync(
            string tenantId, string sessionId, string? agentVersion, string message,
            string severity, string sessionStatusAtBreak, bool lateCleanup, string context, double? sessionAgeHours,
            RegistrationFailureSummary? priorRegistrationFailure = null)
            => WriteAsync(OpsEventCategory.Agent, OpsEventTypes.AgentEmergencyBreak, severity,
                $"Agent emergency break on session {sessionId} (agent {agentVersion ?? "?"}, {context}): {message}",
                tenantId, "System.EmergencyChannel",
                new
                {
                    sessionId, agentVersion, sessionStatusAtBreak, lateCleanup, sessionAgeHours,
                    priorRegistrationFailure = DescribeRegistrationFailure(priorRegistrationFailure),
                });

        // camelCase like the rest of the details; the class itself would serialize in PascalCase.
        private static object? DescribeRegistrationFailure(RegistrationFailureSummary? failure) =>
            failure == null
                ? null
                : new
                {
                    failedRuns = failure.FailedRuns,
                    interceptedRuns = failure.InterceptedRuns,
                    firstFailedAtUtc = failure.FirstFailedAtUtc,
                    lastFailedAtUtc = failure.LastFailedAtUtc,
                    outcome = failure.Outcome,
                    lastError = failure.LastError,
                    networkLinkUpAtStart = failure.NetworkLinkUpAtStart,
                    networkLinkUpAtEnd = failure.NetworkLinkUpAtEnd,
                    attemptWindowSeconds = failure.AttemptWindowSeconds,
                    configFetchOutcome = failure.ConfigFetchOutcome,
                };

        /// <summary>
        /// An agent reported that its RUNNING exe's SHA-256 differs from the hash the backend
        /// advertises for its version — the binary in the field is not the published build
        /// (tamper, stale blob, or a build that never came from a committed tree). Session
        /// e9753578 (2026-08-20) carried exactly this report, but it landed only in App
        /// Insights and was invisible to every product surface while the field damage was
        /// mis-attributed to committed code for hours. Warning-tier so operators can wire an
        /// alert rule; the message carries both hashes verbatim.
        /// </summary>
        public Task RecordAgentBinaryIntegrityMismatchAsync(string tenantId, string? sessionId, string? agentVersion, string message)
            => WriteAsync(OpsEventCategory.Agent, OpsEventTypes.AgentBinaryIntegrityMismatch, OpsEventSeverity.Warning,
                $"Agent binary integrity mismatch on session {sessionId ?? "?"} (agent {agentVersion ?? "?"}): {message}",
                tenantId, "System.EmergencyChannel", new { sessionId, agentVersion });

        /// <summary>
        /// The CMTrace time-skew tripwire fired: a terminal session's IME-derived event
        /// timestamps diverge from its other events by a clean 15-minute-grid multiple —
        /// the signature of a timezone mis-conversion the per-line self-anchoring
        /// (internal/docs/agent/cmtrace-time-resolution.md) failed to catch. Goal state: this event
        /// NEVER fires; any occurrence is a real anchoring regression or a detector bug,
        /// both actionable. Emitted by <see cref="EventIngestProcessor"/> once per session
        /// (gated on the terminal status transition). The message carries the full numbers
        /// so the event is verifiable without a portal round-trip.
        /// Dual-register per memory feedback_ops_event_types_dual_register.
        /// </summary>
        public Task RecordCmTraceTimeSkewRegressionAsync(string tenantId, string sessionId, string? agentVersion, string message, object details)
            => WriteAsync(OpsEventCategory.Agent, OpsEventTypes.CmTraceTimeSkewRegression, OpsEventSeverity.Warning,
                $"CMTrace time-skew tripwire on session {sessionId} (agent {agentVersion ?? "?"}): {message}",
                tenantId, "System.Ingest", details);

        /// <summary>
        /// The telemetry ingest refused items of a batch with 422 poison (unknown Kind or an
        /// unparseable payload) and named them back to the agent. One event per refused batch;
        /// a burst across sessions of one agent version means the agent line and the deployed
        /// backend disagree on the wire shape. Dual-register per memory feedback_ops_event_types_dual_register.
        /// </summary>
        public Task RecordTelemetryItemsRejectedAsync(
            string tenantId, string sessionId, string? agentVersion,
            int received, int rejected, int unknownKind, int unparseable, long? firstRejectedItemId, string reason)
            => WriteAsync(OpsEventCategory.Agent, OpsEventTypes.TelemetryItemsRejected, OpsEventSeverity.Warning,
                $"Telemetry ingest refused {rejected} of {received} item(s) from session {sessionId} (agent {agentVersion ?? "?"}): {reason}",
                tenantId, "System.Ingest",
                new { sessionId, agentVersion, received, rejected, unknownKind, unparseable, firstRejectedItemId });

        /// <summary>
        /// One session stores far more rows than a normal one. <paramref name="signalCount"/> and
        /// <paramref name="transitionCount"/> are the ingest's counters, which count a replayed upload
        /// twice; <paramref name="eventCount"/> is recounted when it is what crossed the threshold.
        /// </summary>
        public Task RecordExcessiveSessionEventsAsync(
            string tenantId, string sessionId, int eventCount, int signalCount, int transitionCount, int threshold)
            => WriteAsync(OpsEventCategory.Agent, OpsEventTypes.ExcessiveSessionEvents, OpsEventSeverity.Warning,
                $"Session {sessionId} has {eventCount} events, {signalCount} signals and {transitionCount} decision transitions (threshold {threshold}) — unusually high volume",
                tenantId, "System.Maintenance", new { sessionId, eventCount, signalCount, transitionCount, threshold });

        /// <summary>The ingest refused rows of this session for the first time; see <see cref="SessionTelemetryLimiter"/>.</summary>
        public Task RecordSessionTelemetryCeilingReachedAsync(string tenantId, string sessionId, int maxRowsPerTable, long maxPayloadBytes)
            => WriteAsync(OpsEventCategory.Agent, OpsEventTypes.SessionTelemetryCeilingReached, OpsEventSeverity.Warning,
                $"Session {sessionId} reached the ceiling on stored telemetry ({maxRowsPerTable} rows per table, {maxPayloadBytes / (1024 * 1024)} MiB); further rows are not stored",
                tenantId, "System.Ingest", new { sessionId, maxRowsPerTable, maxPayloadBytes });

        /// <summary>
        /// Fired when maintenance auto-blocks or auto-kills a device after its session crossed
        /// <see cref="AutopilotMonitor.Shared.Models.AdminConfiguration.ExcessiveEventAutoActionThreshold"/>.
        /// Critical-severity so operators can wire an alert rule independent of the warn-tier
        /// <c>ExcessiveSessionEvents</c> rule. Details carry the resolved <c>serialNumber</c>
        /// so the Ops Events detail modal's Block/Kill shortcuts deep-link correctly.
        /// </summary>
        public Task RecordExcessiveSessionEventsAutoActionedAsync(
            string tenantId, string sessionId, string serialNumber, int eventCount, int threshold,
            string action, int durationHours)
            => WriteAsync(OpsEventCategory.Security, OpsEventTypes.ExcessiveSessionEventsAutoActioned, OpsEventSeverity.Critical,
                $"Auto-{action.ToLowerInvariant()} device {serialNumber} for session {sessionId} ({eventCount} events ≥ {threshold}, {durationHours}h)",
                tenantId, "System.Maintenance",
                new { sessionId, serialNumber, eventCount, threshold, action, durationHours });

        public Task RecordNewImeVersionDetectedAsync(string version, string tenantId, string sessionId)
            => WriteAsync(OpsEventCategory.Agent, OpsEventTypes.NewImeVersionDetected, OpsEventSeverity.Warning,
                $"New IME agent version detected: {version}",
                tenantId, "System.Ingest", new { version, sessionId });

        /// <summary>
        /// An IME log pattern that matches in ≥80 % of sessions on the baseline IME version has
        /// matched in NONE of ≥25 reporting sessions on <paramref name="version"/> — Microsoft
        /// probably changed the log wording. Once per version×pattern (ImePatternStats.DriftFlaggedAt).
        /// Dual-registered in the web OPS_EVENT_TYPES list (OpsAlertRulesSection.tsx).
        /// </summary>
        public Task RecordImePatternDriftSuspectedAsync(string version, string patternId, string baselineVersion, double baselineRate, int sessions)
            => WriteAsync(OpsEventCategory.Agent, OpsEventTypes.ImePatternDriftSuspected, OpsEventSeverity.Warning,
                $"IME pattern {patternId} never matched in {sessions} sessions on IME {version} (baseline {baselineVersion}: {baselineRate:P0} of sessions) — log wording may have changed",
                null, "System.Ingest", new { version, patternId, baselineVersion, baselineRate, sessions });

        public Task RecordBlobStorageMissingAsync(string missingItem, int statusCode)
            => WriteAsync(OpsEventCategory.Agent, OpsEventTypes.BlobStorageMissing, OpsEventSeverity.Critical,
                $"Agent blob storage check failed: {missingItem} is missing or unreachable (HTTP {statusCode})",
                null, "System.Maintenance", new { missingItem, statusCode });

        public Task RecordBlobStorageUnreachableAsync(string error)
            => WriteAsync(OpsEventCategory.Agent, OpsEventTypes.BlobStorageUnreachable, OpsEventSeverity.Critical,
                $"Agent blob storage unreachable: {error}",
                null, "System.Maintenance", new { error });

        // ── SLA ────────────────────────────────────────────────────────────────

        public Task RecordSlaBreachNotificationAsync(string tenantId, string breachType,
            double currentRate, double targetRate, int totalSessions, int failedSessions)
        {
            // Duration breaches carry the P95 in minutes, every other type a percentage — same units the
            // customer-facing alert (NotificationAlertBuilder.BuildSlaBreachAlert) prints.
            var unit = breachType == Shared.Models.SlaBreachType.Duration ? " min" : "%";
            return WriteAsync(OpsEventCategory.Sla, OpsEventTypes.SlaBreachNotification, OpsEventSeverity.Warning,
                $"SLA breach notification sent for tenant {tenantId}: {breachType} {currentRate:F1}{unit} (target {targetRate:F1}{unit})",
                tenantId, "System.SlaEvaluation",
                new { breachType, currentRate, targetRate, totalSessions, failedSessions });
        }

        public Task RecordSlaConsecutiveFailuresAsync(string tenantId, int count, string? lastDevice, string? lastReason)
            => WriteAsync(OpsEventCategory.Sla, OpsEventTypes.SlaConsecutiveFailures, OpsEventSeverity.Error,
                $"Consecutive failure alert for tenant {tenantId}: {count} failures in a row",
                tenantId, "System.SlaEvaluation",
                new { count, lastDevice, lastReason });

        public Task RecordSlaEvaluationCompletedAsync(int tenantsEvaluated, int breachesDetected, int notificationsSent, int durationMs)
            => WriteAsync(OpsEventCategory.Sla, OpsEventTypes.SlaEvaluationCompleted, OpsEventSeverity.Info,
                $"SLA evaluation: {tenantsEvaluated} tenants checked, {breachesDetected} breaches, {notificationsSent} notifications sent",
                null, "System.SlaEvaluation",
                new { tenantsEvaluated, breachesDetected, notificationsSent, durationMs });

        // ── Platform (Azure Monitor) ───────────────────────────────────────────

        /// <summary>
        /// Records an Azure Monitor alert notification delivered via the ops alert webhook
        /// (AzureMonitorAlertWebhookFunction). severity is already mapped onto the ops scale;
        /// azureSeverity keeps the original Sev0–Sev4 value for the details payload.
        /// </summary>
        public Task RecordAzureMonitorAlertAsync(string alertRule, string severity, string monitorCondition,
            string? description, string? azureSeverity, string? monitoringService, string? targetResource,
            double? metricValue)
        {
            var suffix = string.IsNullOrWhiteSpace(description) ? string.Empty : $": {description}";
            return WriteAsync(OpsEventCategory.Platform, OpsEventTypes.AzureMonitorAlert, severity,
                $"Azure Monitor alert '{alertRule}' {monitorCondition}{suffix}",
                null, "System.AzureMonitor",
                new { alertRule, monitorCondition, azureSeverity, monitoringService, targetResource, metricValue });
        }

        /// <summary>
        /// The push sender got a configuration-class answer (400/401/403) from a push service, or a
        /// device's VAPID kid matches no configured key. Error. Deduplicated to one per cause and
        /// hour by the caller; details carry the service, status and kid — never an endpoint.
        /// </summary>
        public virtual Task RecordPushDeliveryFailedAsync(string service, int? statusCode, string kid, string reason)
            => WriteAsync(OpsEventCategory.Platform, OpsEventTypes.PushDeliveryFailed, OpsEventSeverity.Error,
                $"Push delivery to {service} failed: {reason}" + (statusCode is int s ? $" (HTTP {s})" : string.Empty),
                null, "System.Push",
                new { service, statusCode, kid, reason, portalPath = "/admin/settings/alerts" });

        /// <summary>
        /// A pairing or re-subscribe named an endpoint outside the push-service allow-list. Warning;
        /// the hostname is the only endpoint-derived value recorded (the endpoint is a credential).
        /// </summary>
        public virtual Task RecordPushEndpointRefusedAsync(string host, string scopeKind)
            => WriteAsync(OpsEventCategory.Platform, OpsEventTypes.PushEndpointRefused, OpsEventSeverity.Warning,
                $"Push subscription refused: {host} is not a known push service",
                null, "System.Push",
                new { host, scope = scopeKind });

        /// <summary>
        /// The MCP server's sign-in turned away a callback host that is on no redirect list. Warning. The
        /// message names the host only: the names in <paramref name="clientNamesAsSent"/> are text the
        /// clients chose themselves and stay in the details. Returns the event id, null when the write
        /// failed, so the caller can tell and can link to the event.
        /// </summary>
        public virtual Task<string?> RecordAiClientSignInRefusedAsync(
            string host, IReadOnlyList<string> paths, IReadOnlyList<string> stages, long attempts,
            DateTime firstSeenUtc, DateTime lastSeenUtc, IReadOnlyList<string> clientNamesAsSent)
            => WriteAsync(OpsEventCategory.Platform, OpsEventTypes.AiClientSignInRefused, OpsEventSeverity.Warning,
                $"AI client sign-in refused: {host}",
                null, "System.Maintenance",
                new { host, paths, stages, attempts, firstSeenUtc, lastSeenUtc, clientNamesAsSent });

        /// <summary>
        /// One run found more new refused callback hosts than it reports one by one: a single summary
        /// event, without a <c>host</c> of its own. <paramref name="more"/> says the log held more hosts
        /// than the run read. Returns the event id, null when the write failed.
        /// </summary>
        public virtual Task<string?> RecordAiClientSignInsRefusedAsync(int hostCount, bool more, IReadOnlyList<string> hosts)
            => WriteAsync(OpsEventCategory.Platform, OpsEventTypes.AiClientSignInRefused, OpsEventSeverity.Warning,
                $"AI client sign-ins refused: {hostCount}{(more ? " or more" : string.Empty)} new callback hosts",
                null, "System.Maintenance",
                new { hostCount, more, hosts });

        // ── Tenant: customer-initiated submissions ────────────────────────────────
        // Info events, so an alert rule can route them to any channel. Like FeedbackReceived, message
        // and details carry ids only — never the submitter or a comment; the portal page behind
        // portalPath has them. The user id column keeps the submitter for the admin view and never
        // reaches a channel.

        public virtual Task RecordTenantSignupAsync(string tenantId, string upn)
            => WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.TenantSignup, OpsEventSeverity.Info,
                "New tenant signed up", tenantId, upn,
                new { portalPath = $"/admin/tenants/management?tenantId={Uri.EscapeDataString(tenantId)}" });

        public virtual Task RecordSessionReportSubmittedAsync(string tenantId, string submittedBy, string sessionId, string reportId)
            => WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.SessionReportSubmitted, OpsEventSeverity.Info,
                "Session report submitted", tenantId, submittedBy,
                new { sessionId, reportId, portalPath = $"/admin/reports/session-reports?reportId={Uri.EscapeDataString(reportId)}" });

        public virtual Task RecordDiagFilesReportSubmittedAsync(string tenantId, string submittedBy, string reportId)
            => WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.DiagFilesReportSubmitted, OpsEventSeverity.Info,
                "Diagnostic files submitted", tenantId, submittedBy,
                new { reportId, portalPath = $"/admin/reports/session-reports?reportId={Uri.EscapeDataString(reportId)}" });

        public virtual Task RecordRuleSubmissionReceivedAsync(string tenantId, string submittedBy, string submissionId, string ruleKind, string ruleId)
            => WriteAsync(OpsEventCategory.Tenant, OpsEventTypes.RuleSubmissionReceived, OpsEventSeverity.Info,
                "Rule submission received", tenantId, submittedBy,
                new { submissionId, ruleKind, ruleId, portalPath = $"/admin/reports/rule-submissions?submissionId={Uri.EscapeDataString(submissionId)}" });

        // ── Core write method ──────────────────────────────────────────────────

        /// <summary>How a message names a tenant: "domain (tenantId)", or the bare id without a domain.</summary>
        private static string TenantLabel(string tenantId, string? domainName)
            => string.IsNullOrWhiteSpace(domainName) ? tenantId : $"{domainName} ({tenantId})";

        /// <summary>Writes the event and returns its id; null when the write failed (logged, never thrown).</summary>
        private async Task<string?> WriteAsync(string category, string eventType, string severity,
            string message, string? tenantId, string? userId, object? details)
        {
            try
            {
                var entry = new OpsEventEntry
                {
                    Category  = category,
                    EventType = eventType,
                    Severity  = severity,
                    TenantId  = tenantId,
                    UserId    = userId,
                    Message   = message,
                    Details   = details != null ? JsonSerializer.Serialize(details) : null,
                    Timestamp = DateTime.UtcNow,
                };

                await _repository.SaveOpsEventAsync(entry);

                // Fire-and-forget: dispatch alerts to the channels the rules target.
                // DispatchAsync has its own top-level try/catch so unobserved exceptions are safe.
                // The serialized details ride along: an outbound channel that only knows category,
                // event and tenant GUID forces the reader back into the portal for every alert.
                // The id the save assigned becomes the alert's link to exactly this event.
                _ = _alertDispatch.DispatchAsync(category, eventType, severity, message, tenantId, entry.Details, entry.Id);
                return entry.Id;
            }
            catch (Exception ex)
            {
                // Never throw from ops event recording — it must not break the calling flow
                _logger.LogWarning(ex, "Failed to record ops event {Category}/{EventType}", category, eventType);
                return null;
            }
        }
    }
}
