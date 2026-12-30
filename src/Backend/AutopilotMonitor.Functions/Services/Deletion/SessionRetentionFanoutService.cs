using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Deletion;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services.Deletion
{
    /// <summary>
    /// Per-tenant retention fanout for cascade-delete. Replaces the session-retention loop
    /// previously embedded in <c>MaintenanceService.CleanupOldDataAsync</c>: each tenant's
    /// <c>DataRetentionDays</c> is read; sessions older than the cutoff are dispatched to
    /// <see cref="ISessionDeletionEnqueuer.EnqueueAsync"/> with <c>reason="retention_cutoff"</c>.
    /// The producer's own CAS-then-build-then-enqueue handles the <c>DeletionState != None</c>
    /// case (returns <c>AlreadyInFlight</c>).
    /// <para>
    /// <b>Rate limit:</b> at most <see cref="MaxEnqueuesPerTenantPerRun"/> dispatches per tenant
    /// per invocation, with <see cref="EnqueueThrottleDelay"/> between successive dispatches.
    /// Bounds the cost of a maintenance fan-out when a tenant has months of backlog behind a
    /// freshly-shortened retention setting.
    /// </para>
    /// <para>
    /// <b>Rows outside the session cascade</b> follow the same retention: the tenant's
    /// first-time-right and time-attribution aggregates, rule statistics and own peer benchmark
    /// months, and its audit trail with its own floor (<see cref="DataLifetimes"/>), are pruned per
    /// tenant before the session scan. The cross-tenant cleanups in the maintenance service only
    /// bound them from outside.
    /// </para>
    /// </summary>
    public class SessionRetentionFanoutService
    {
        public const int MaxEnqueuesPerTenantPerRun = 100;
        public static readonly TimeSpan EnqueueThrottleDelay = TimeSpan.FromMilliseconds(50);

        private readonly IMaintenanceRepository _maintenanceRepo;
        private readonly IMetricsRepository _metricsRepo;
        private readonly IPeerBenchmarkRepository _peerBenchmarkRepo;
        private readonly TenantConfigurationService _tenantConfig;
        private readonly ISessionDeletionEnqueuer _enqueuer;
        private readonly AdminConfigurationService _adminConfig;
        private readonly ILogger<SessionRetentionFanoutService> _logger;
        private readonly Func<TimeSpan, CancellationToken, Task> _throttle;
        private readonly Func<DateTime> _utcNow;

        public SessionRetentionFanoutService(
            IMaintenanceRepository maintenanceRepo,
            IMetricsRepository metricsRepo,
            IPeerBenchmarkRepository peerBenchmarkRepo,
            TenantConfigurationService tenantConfig,
            ISessionDeletionEnqueuer enqueuer,
            AdminConfigurationService adminConfig,
            ILogger<SessionRetentionFanoutService> logger)
            : this(maintenanceRepo, metricsRepo, peerBenchmarkRepo, tenantConfig, enqueuer, adminConfig, logger, throttle: Task.Delay, utcNow: () => DateTime.UtcNow)
        {
        }

        /// <summary>
        /// Test seam — tests inject a no-op throttle to make the rate-limit loop exercise its
        /// counter without waiting 50ms × N in real time, and a scripted clock so the run-budget
        /// deadline can be crossed deterministically.
        /// </summary>
        internal SessionRetentionFanoutService(
            IMaintenanceRepository maintenanceRepo,
            IMetricsRepository metricsRepo,
            IPeerBenchmarkRepository peerBenchmarkRepo,
            TenantConfigurationService tenantConfig,
            ISessionDeletionEnqueuer enqueuer,
            AdminConfigurationService adminConfig,
            ILogger<SessionRetentionFanoutService> logger,
            Func<TimeSpan, CancellationToken, Task> throttle,
            Func<DateTime>? utcNow = null)
        {
            _maintenanceRepo = maintenanceRepo;
            _metricsRepo = metricsRepo;
            _peerBenchmarkRepo = peerBenchmarkRepo;
            _tenantConfig = tenantConfig;
            _enqueuer = enqueuer;
            _adminConfig = adminConfig;
            _logger = logger;
            _throttle = throttle;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        /// <summary>
        /// Aggregate result of a single fanout invocation; used for the per-tenant audit + the
        /// completion summary OpsEvent. The caller allocates it and <see cref="RunAsync"/> mutates
        /// it incrementally (per tenant / per session), so watchdog snapshots taken while the
        /// fanout is still running read real progress instead of zeros.
        /// </summary>
        public sealed class FanoutResult
        {
            public int TenantsProcessed { get; set; }
            public int TenantsFailed { get; set; }         // tenant skipped on an exception (e.g. unreadable config) — nothing deleted
            public int SessionsEnqueued { get; set; }     // enqueued for cascade
            public int SessionsSkipped { get; set; }       // already locked / poisoned / kill-switch / etc.
            public int RateLimitedTenants { get; set; }    // tenants that hit MaxEnqueuesPerTenantPerRun
            public bool AbortedByKillSwitch { get; set; }  // kill-switch flipped mid-run
            public bool AbortedByBudget { get; set; }      // run-budget deadline crossed mid-tenant — the rest of that tenant waits for the next run
            public string? ContinueAtTenantId { get; set; } // first tenant left for a following part; null = every tenant had its turn
            public int TenantRowsPruned { get; set; }      // aggregate/rule-stats/peer-benchmark-month/audit rows beyond tenant retention
        }

        /// <summary>What one part of a run takes on: from which tenant, and when it stops.</summary>
        /// <param name="HandOverAtUtc">From here on no further tenant is started; the rest goes to the next part.</param>
        /// <param name="DeadlineUtc">Hard stop, also inside a tenant: well before the host's function timeout.</param>
        /// <param name="ResumeFromTenantId">First tenant of this part; null starts at the front.</param>
        public sealed record FanoutWindow(DateTime HandOverAtUtc, DateTime DeadlineUtc, string? ResumeFromTenantId = null);

        /// <summary>
        /// Runs the fanout for the tenants returned by <see cref="IMaintenanceRepository.GetAllTenantIdsAsync"/>,
        /// in ordinal order of their id from <see cref="FanoutWindow.ResumeFromTenantId"/> on.
        /// Each tenant is processed independently; an exception on tenant A is logged and the loop
        /// continues with tenant B (matches the existing maintenance behaviour: per-tenant
        /// failures must not cascade).
        /// <para>
        /// A run works in parts, so that its length follows the backlog and not the host's 60min
        /// <c>functionTimeout</c>. Whatever stops a part early for time names the tenant the next part
        /// starts with in <see cref="FanoutResult.ContinueAtTenantId"/>. That is always a tenant this
        /// run has not started: <see cref="MaxEnqueuesPerTenantPerRun"/> stays the limit of a tenant
        /// per run however many parts it has, and a part cannot come back to where it began. A tenant
        /// the deadline cuts off (<see cref="FanoutResult.AbortedByBudget"/>) keeps its rest for the
        /// next run, like one that reached that limit.
        /// </para>
        /// </summary>
        public virtual async Task RunAsync(FanoutResult result, FanoutWindow window, CancellationToken cancellationToken)
        {
            // Compared, not searched: the tenant a part was to start with can be offboarded by now.
            var tenantIds = (await _maintenanceRepo.GetAllTenantIdsAsync().ConfigureAwait(false))
                .Where(id => window.ResumeFromTenantId == null || string.CompareOrdinal(id, window.ResumeFromTenantId) >= 0)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList();

            for (var i = 0; i < tenantIds.Count; i++)
            {
                var tenantId = tenantIds[i];
                cancellationToken.ThrowIfCancellationRequested();

                if (_utcNow() >= window.HandOverAtUtc)
                {
                    _logger.LogInformation(
                        "SessionRetentionFanout: part is over after {Processed} tenants — the next one starts with tenant {TenantId}",
                        result.TenantsProcessed, tenantId);
                    result.ContinueAtTenantId = tenantId;
                    break;
                }

                // Per-tenant kill-switch check so a flip-ON mid-run halts the remaining tenants.
                // The maintenance function gates entry; this gates iteration.
                if (await _adminConfig.IsSessionDeletionKillSwitchActiveAsync().ConfigureAwait(false))
                {
                    _logger.LogWarning(
                        "SessionRetentionFanout: kill-switch flipped on mid-run — halting before tenant {TenantId}",
                        tenantId);
                    result.AbortedByKillSwitch = true;
                    break;
                }

                try
                {
                    await RunForTenantAsync(tenantId, window.DeadlineUtc, result, cancellationToken).ConfigureAwait(false);
                    result.TenantsProcessed++;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    result.TenantsFailed++;
                    _logger.LogError(ex, "SessionRetentionFanout failed for tenant {TenantId} — continuing with next tenant", tenantId);
                }

                // The inner loop sets these when the producer's Step 0 reports KillSwitchActive
                // mid-tenant, or when the budget deadline is crossed mid-tenant. Both are
                // authoritative stop signals — don't touch the remaining tenants. Only the deadline
                // leaves them to a following part: a flipped switch means stop.
                if (result.AbortedByKillSwitch || result.AbortedByBudget)
                {
                    if (!result.AbortedByKillSwitch && i + 1 < tenantIds.Count)
                        result.ContinueAtTenantId = tenantIds[i + 1];
                    _logger.LogWarning(
                        "SessionRetentionFanout: aborting outer loop after tenant {TenantId} (killSwitch={KillSwitch}, budget={Budget})",
                        tenantId, result.AbortedByKillSwitch, result.AbortedByBudget);
                    break;
                }
            }
        }

        private async Task RunForTenantAsync(string tenantId, DateTime deadlineUtc, FanoutResult result, CancellationToken cancellationToken)
        {
            // Strict read: a storage failure throws — RunAsync's per-tenant catch skips and counts
            // the tenant — instead of yielding the synthesized default, whose 90 days would delete
            // what a Pro-365 or never-delete tenant chose to keep. No row means it vanished since
            // the tenant listing (which reads these rows): nothing to decide on, skip.
            var config = await _tenantConfig.GetConfigurationIfExistsAsync(tenantId).ConfigureAwait(false);
            if (config == null)
            {
                _logger.LogWarning("SessionRetentionFanout: tenant {TenantId} has no configuration row any more — skipped", tenantId);
                return;
            }

            // Edition retention cap (fail-closed backstop): the stored value is clamped to the
            // effective edition's cap at read time (Community 90 / Pro 365). A tenant whose
            // trial expired, or whose stored value predates the cap, is enforced here even though
            // the stored DataRetentionDays is left untouched. days <= 0 stays the GA-only
            // "infinite" escape hatch (skipped below, never clamped).
            var nowUtc = _utcNow();
            var storedDays = config.DataRetentionDays;
            var retentionDays = TenantEntitlementService.GetEffectiveRetentionDays(config, nowUtc);
            if (retentionDays > 0 && retentionDays < storedDays)
            {
                _logger.LogWarning(
                    "Tenant {TenantId}: DataRetentionDays={Stored} exceeds the {Edition}-edition cap — enforcing {Effective} days",
                    tenantId, storedDays,
                    TenantEntitlementService.ResolveEdition(config, nowUtc), retentionDays);
            }

            if (retentionDays <= 0)
            {
                _logger.LogInformation("Tenant {TenantId}: DataRetentionDays=0 → skipping retention fanout", tenantId);
                return;
            }

            var cutoffUtc = nowUtc.AddDays(-retentionDays);

            // Before the session scan: its early return would skip a tenant with no session left to delete.
            result.TenantRowsPruned += await PruneTenantRowsAsync(tenantId, retentionDays, nowUtc, cancellationToken).ConfigureAwait(false);

            // Server-bounded read: fetch one more than the per-run dispatch cap. The loop below
            // only ever advances MaxEnqueuesPerTenantPerRun sessions, so loading the whole backlog
            // every run is wasted I/O that grows with the backlog. The "+1" is a cheap probe that
            // lets us tell "exactly cap eligible, done" from "cap+ eligible, more deferred" without
            // scanning the rest — it is observability only and is never dispatched.
            // excludeInFlightDeletions: sessions already locked in a deletion state (Poisoned /
            // stranded Queued are never auto-cleared) must not occupy slots in the capped head —
            // ≥cap of them at the RowKey front would otherwise starve the tail on every run.
            const int fetchLimit = MaxEnqueuesPerTenantPerRun + 1;
            var oldSessions = await _maintenanceRepo.GetSessionsOlderThanAsync(
                tenantId, cutoffUtc, fetchLimit, excludeInFlightDeletions: true).ConfigureAwait(false);
            bool moreRemaining = oldSessions.Count > MaxEnqueuesPerTenantPerRun;

            if (oldSessions.Count == 0)
            {
                _logger.LogInformation("Tenant {TenantId}: no sessions older than {Days} days", tenantId, retentionDays);
                return;
            }

            int processed = 0;
            int enqueued = 0;
            int skipped = 0;

            foreach (var session in oldSessions)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (processed >= MaxEnqueuesPerTenantPerRun)
                {
                    // We only fetched cap+1, so we know "more remain" but not the exact backlog
                    // size (that would require the full scan this change removes). Report it as a
                    // floor — the next run drains the following batch.
                    _logger.LogInformation(
                        "Tenant {TenantId}: hit rate limit ({Limit}/run) — at least one more batch deferred to next run",
                        tenantId, MaxEnqueuesPerTenantPerRun);
                    result.RateLimitedTenants++;
                    break;
                }

                // Run-budget check per session: a single tenant's batch has no time limit of its
                // own, so on slow storage the tenant-boundary check alone would not stop a part
                // drifting into the host's hard functionTimeout.
                if (_utcNow() >= deadlineUtc)
                {
                    _logger.LogWarning(
                        "SessionRetentionFanout: run budget exhausted mid-tenant — halting at session {SessionId} of {TenantId}",
                        session.SessionId, tenantId);
                    result.AbortedByBudget = true;
                    break;
                }

                // Per-session kill-switch check so an emergency flip-ON halts immediately instead
                // of after the rest of this tenant's backlog. Uncached read — uniform behaviour
                // across scaled-out instances within seconds.
                if (await _adminConfig.IsSessionDeletionKillSwitchActiveAsync().ConfigureAwait(false))
                {
                    _logger.LogWarning(
                        "SessionRetentionFanout: kill-switch flipped on mid-tenant — halting at session {SessionId} of {TenantId}",
                        session.SessionId, tenantId);
                    result.AbortedByKillSwitch = true;
                    break;
                }

                var outcome = await EnqueueAsync(session, cancellationToken).ConfigureAwait(false);

                // The producer's own kill-switch check (Step 0) flipped between our pre-check
                // and the producer call. Abort the inner loop AND mark the fanout aborted so
                // the outer loop also stops — otherwise we'd keep pushing sessions through a
                // producer that's already 503'ing every call.
                if (outcome == SessionDeletionEnqueueOutcome.KillSwitchActive)
                {
                    _logger.LogWarning(
                        "SessionRetentionFanout: producer reported KillSwitchActive — aborting at session {SessionId} of {TenantId}",
                        session.SessionId, tenantId);
                    skipped++;
                    result.SessionsSkipped++;
                    result.AbortedByKillSwitch = true;
                    break;
                }

                // Live counters on the shared result (in addition to the per-tenant locals used
                // for the audit entry) so the maintenance watchdog reports real progress.
                if (outcome == SessionDeletionEnqueueOutcome.Enqueued) { enqueued++; result.SessionsEnqueued++; }
                else { skipped++; result.SessionsSkipped++; }

                processed++;

                // Rate-limit pacing — bounds the cost of a fanout when a tenant has months of
                // backlog (e.g. retention freshly shortened). Throttle is injected so unit tests
                // can exercise the loop without waiting real time.
                if (processed < oldSessions.Count && processed < MaxEnqueuesPerTenantPerRun)
                    await _throttle(EnqueueThrottleDelay, cancellationToken).ConfigureAwait(false);
            }

            // In-flight deletions are already excluded from the read, so a full batch with zero
            // enqueues means every dispatchable session failed at the producer (CAS exhausted,
            // races, …) — this run made no retention progress and the next run will fetch the
            // same head. Warning so it reaches App Insights (kill-switch aborts are intentional
            // and excluded).
            if (enqueued == 0 && moreRemaining && !result.AbortedByKillSwitch)
            {
                _logger.LogWarning(
                    "Tenant {TenantId}: retention fanout enqueued 0 of {Processed} dispatchable sessions with more remaining — no progress this run (skipped={Skipped})",
                    tenantId, processed, skipped);
            }

            // result.SessionsEnqueued / SessionsSkipped are already bumped live inside the loop.
            await _maintenanceRepo.LogAuditEntryAsync(
                tenantId,
                "SessionDeletionMaintenanceFanout",
                "Session",
                $"{processed} sessions",
                "System.Maintenance",
                new Dictionary<string, string>
                {
                    { "RetentionDays", retentionDays.ToString() },
                    { "CutoffUtc", cutoffUtc.ToString("o") },
                    // Read is capped at MaxEnqueuesPerTenantPerRun+1, so this is a floor, not the
                    // exact backlog size. MoreRemaining=true ⇒ at least one further batch is pending.
                    { "EligibleThisRun", Math.Min(oldSessions.Count, MaxEnqueuesPerTenantPerRun).ToString() },
                    { "MoreRemaining", moreRemaining.ToString() },
                    { "Enqueued", enqueued.ToString() },
                    { "Skipped", skipped.ToString() },
                    { "AbortedByKillSwitch", result.AbortedByKillSwitch.ToString() },
                    { "AbortedByBudget", result.AbortedByBudget.ToString() },
                }).ConfigureAwait(false);

            _logger.LogInformation(
                "Tenant {TenantId}: retention fanout — cutoff={Cutoff:o} eligibleThisRun={Eligible} moreRemaining={More} enqueued={Enqueued} skipped={Skipped}",
                tenantId, cutoffUtc, Math.Min(oldSessions.Count, MaxEnqueuesPerTenantPerRun), moreRemaining, enqueued, skipped);
        }

        /// <summary>
        /// Deletes the tenant's rows that follow its retention outside the session cascade:
        /// first-time-right and time-attribution aggregates, rule statistics and the own side of its
        /// finished peer benchmark months at the retention cutoff (a month by its end; the other
        /// organizations' side of a month holds nothing of this tenant and keeps its own lifetime),
        /// the audit trail at its own window (<see cref="DataLifetimes.TenantAuditDays"/>).
        /// The storage calls are fail-soft; a failure never blocks the session fanout, the next run
        /// retries.
        /// </summary>
        private async Task<int> PruneTenantRowsAsync(string tenantId, int retentionDays, DateTime nowUtc, CancellationToken cancellationToken)
        {
            var cutoffUtc = nowUtc.AddDays(-retentionDays);
            var auditDays = DataLifetimes.TenantAuditDays(retentionDays);
            try
            {
                var deleted =
                    await _metricsRepo.DeleteTenantDeviceJourneyAggregatesOlderThanAsync(tenantId, cutoffUtc).ConfigureAwait(false)
                    + await _metricsRepo.DeleteTenantTimeAttributionAggregatesOlderThanAsync(tenantId, cutoffUtc).ConfigureAwait(false)
                    + await _metricsRepo.DeleteTenantRuleStatsOlderThanAsync(tenantId, cutoffUtc).ConfigureAwait(false)
                    + await _peerBenchmarkRepo.DeleteOwnMonthsEndedBeforeAsync(tenantId, cutoffUtc, cancellationToken).ConfigureAwait(false)
                    + await _maintenanceRepo.DeleteTenantAuditLogsOlderThanAsync(tenantId, nowUtc.AddDays(-auditDays)).ConfigureAwait(false);
                if (deleted > 0)
                    _logger.LogInformation(
                        "Tenant {TenantId}: pruned {Count} aggregate/rule-stats/peer-benchmark-month/audit rows beyond retention ({Days} days, audit {AuditDays} days)",
                        tenantId, deleted, retentionDays, auditDays);
                return deleted;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Tenant {TenantId}: pruning aggregate/rule-stats/peer-benchmark-month/audit rows failed — the session fanout continues", tenantId);
                return 0;
            }
        }

        /// <summary>
        /// Enqueue a cascade for one session. The producer handles CAS-Preparing, manifest build,
        /// blob upload, and queue send; we just translate the outcome into a counter bump (or
        /// skip) and log the reason. Maintenance-side audits (<c>deletion_started</c>) are
        /// written by the producer.
        /// </summary>
        private async Task<SessionDeletionEnqueueOutcome> EnqueueAsync(SessionSummary session, CancellationToken cancellationToken)
        {
            var actor = new DeletionActor { Type = "maintenance", Actor = "System.Maintenance" };
            var result = await _enqueuer.EnqueueAsync(
                session.TenantId,
                session.SessionId,
                "retention_cutoff",
                actor,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            switch (result.Outcome)
            {
                case SessionDeletionEnqueueOutcome.Enqueued:
                    return SessionDeletionEnqueueOutcome.Enqueued;
                case SessionDeletionEnqueueOutcome.AlreadyInFlight:
                    _logger.LogInformation(
                        "Retention fanout: session {SessionId} already has a cascade in flight (state={State}, manifestId={ManifestId}) — skipping",
                        session.SessionId, result.ExistingState, result.ManifestId);
                    return result.Outcome;
                case SessionDeletionEnqueueOutcome.Poisoned:
                    _logger.LogWarning(
                        "Retention fanout: session {SessionId} is in DeletionState=Poisoned (manifestId={ManifestId}) — operator must run POST /restore first",
                        session.SessionId, result.ManifestId);
                    return result.Outcome;
                case SessionDeletionEnqueueOutcome.KillSwitchActive:
                    // Should not normally reach here because the caller (maintenance function) is
                    // expected to gate the whole fanout on the kill-switch. Belt-and-suspenders.
                    _logger.LogWarning("Retention fanout: kill-switch flipped on mid-fanout — aborting tenant {TenantId}", session.TenantId);
                    return result.Outcome;
                case SessionDeletionEnqueueOutcome.SessionNotFound:
                    _logger.LogInformation("Retention fanout: session {SessionId} no longer exists — skipping", session.SessionId);
                    return result.Outcome;
                case SessionDeletionEnqueueOutcome.CasExhausted:
                    _logger.LogWarning(
                        "Retention fanout: ETag-CAS exhausted for session {SessionId} — will retry next run",
                        session.SessionId);
                    return result.Outcome;
                default:
                    _logger.LogError(
                        "Retention fanout: unexpected enqueue outcome {Outcome} for session {SessionId}",
                        result.Outcome, session.SessionId);
                    return result.Outcome;
            }
        }
    }
}
