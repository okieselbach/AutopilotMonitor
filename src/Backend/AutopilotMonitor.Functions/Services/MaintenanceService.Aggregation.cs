using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Services;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using AutopilotMonitor.Functions.Helpers;

namespace AutopilotMonitor.Functions.Services
{
    /// <summary>
    /// Partial: Metrics aggregation, data cleanup, and platform stats recomputation.
    /// </summary>
    public partial class MaintenanceService
    {
        /// <summary>
        /// Aggregates every day of the last week that has no usage snapshot yet (yesterday included). A day that fails
        /// is reported and stays without snapshot, so the next run tries it again.
        /// </summary>
        internal async Task AggregateMetricsWithCatchUpAsync(MaintenanceTaskReporter report)
        {
            const int maxCatchUpDays = 7;
            var today = DateTime.UtcNow.Date;
            var aggregatedCount = 0;

            for (int daysBack = maxCatchUpDays; daysBack >= 1; daysBack--)
            {
                var date = today.AddDays(-daysBack);
                var dateStr = date.ToString("yyyy-MM-dd");

                try
                {
                    if (await _metricsRepo.HasUsageMetricsSnapshotAsync(dateStr))
                        continue;

                    _logger.LogInformation($"Catch-up: Aggregating metrics for missed date {dateStr}");
                    await AggregateMetricsForDateAsync(date, report);
                    aggregatedCount++;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"Failed to aggregate metrics for {dateStr} during catch-up");
                    report.Fail($"date {dateStr}", ex);
                }
            }

            report.Count("days aggregated", aggregatedCount);

            if (aggregatedCount > 0)
                _logger.LogInformation($"Catch-up completed: aggregated {aggregatedCount} missed day(s)");
            else
                _logger.LogInformation("No missed days to catch up on");
        }

        /// <summary>
        /// Aggregates metrics for a specific date and saves them as historical snapshots. Throws when the date fails;
        /// a failed rule-stats reconcile of the date is reported and leaves the snapshots in place.
        /// </summary>
        internal async Task AggregateMetricsForDateAsync(DateTime targetDate, MaintenanceTaskReporter report)
        {
            _logger.LogInformation($"Aggregating metrics for {targetDate:yyyy-MM-dd}...");
            var aggregateStart = Stopwatch.StartNew();

            try
            {
                var targetDateStr = targetDate.ToString("yyyy-MM-dd");

                var targetDateSessions = await _maintenanceRepo.GetSessionsByDateRangeForMaintenanceAsync(targetDate, targetDate.AddDays(1));

                if (targetDateSessions.Count == 0)
                {
                    _logger.LogInformation($"No sessions found for {targetDateStr}");
                    return;
                }

                var globalMetrics = await ComputeUsageMetricsSnapshotAsync(targetDateStr, "global", targetDateSessions);
                await _metricsRepo.SaveUsageMetricsSnapshotAsync(globalMetrics);

                var tenantGroups = targetDateSessions.GroupBy(s => s.TenantId);
                foreach (var tenantGroup in tenantGroups)
                {
                    var tenantMetrics = await ComputeUsageMetricsSnapshotAsync(targetDateStr, tenantGroup.Key, tenantGroup.ToList());
                    await _metricsRepo.SaveUsageMetricsSnapshotAsync(tenantMetrics);
                }

                // Aggregate rule stats from RuleResults table for this date
                await AggregateRuleStatsForDateAsync(targetDate, report);

                aggregateStart.Stop();
                _logger.LogInformation($"Aggregated metrics for {targetDateSessions.Count} sessions from {targetDateStr} in {aggregateStart.ElapsedMilliseconds}ms");
                report.Count("sessions", targetDateSessions.Count);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Failed to aggregate metrics for {targetDate:yyyy-MM-dd}");
                throw;
            }
        }

        /// <summary>
        /// Computes historical metrics for a specific date and tenant
        /// </summary>
        private async Task<UsageMetricsSnapshot> ComputeUsageMetricsSnapshotAsync(string date, string tenantId, List<SessionSummary> sessions)
        {
            var computeStart = Stopwatch.StartNew();

            var completed = sessions.Where(s => s.Status == SessionStatus.Succeeded || s.Status == SessionStatus.Failed).ToList();
            var succeeded = sessions.Count(s => s.Status == SessionStatus.Succeeded);
            var successRate = completed.Count > 0 ? Math.Round((succeeded / (double)completed.Count) * 100, 1) : 0;

            var completedWithDuration = sessions.Where(s => s.DurationSeconds.HasValue && s.DurationSeconds.Value > 0).ToList();
            double avgDuration = 0, medianDuration = 0, p95Duration = 0, p99Duration = 0;

            if (completedWithDuration.Any())
            {
                var durations = completedWithDuration.Select(s => s.DurationSeconds!.Value / 60.0).OrderBy(d => d).ToList();
                avgDuration = Math.Round(durations.Average(), 1);
                medianDuration = MetricsMath.Percentile(durations, 50);
                p95Duration = MetricsMath.Percentile(durations, 95);
                p99Duration = MetricsMath.Percentile(durations, 99);
            }

            var manufacturers = sessions
                .GroupBy(s => s.Manufacturer)
                .Select(g => new { Name = g.Key, Count = g.Count(), Percentage = Math.Round((g.Count() / (double)sessions.Count) * 100, 1) })
                .OrderByDescending(x => x.Count)
                .Take(5)
                .ToList();

            var models = sessions
                .GroupBy(s => s.Model)
                .Select(g => new { Name = g.Key, Count = g.Count(), Percentage = Math.Round((g.Count() / (double)sessions.Count) * 100, 1) })
                .OrderByDescending(x => x.Count)
                .Take(5)
                .ToList();

            var targetDate = DateTime.ParseExact(date, "yyyy-MM-dd", null);
            var (uniqueUsers, loginCount) = await _metricsRepo.GetUserActivityForDateAsync(
                tenantId == "global" ? null : tenantId, targetDate);

            // App metrics: count apps per session from AppInstallSummaries table
            var sessionIdSet = new HashSet<string>(sessions.Select(s => s.SessionId));
            List<AppInstallSummary> appSummaries;
            // Bound the AppInstall scan to this snapshot's day. The session set is already
            // [targetDate, targetDate+1) and apps install during their session (StartedAt >= targetDate),
            // so relevantApps is unchanged; without sinceUtc this scanned the whole table per aggregated day.
            if (tenantId == "global")
                appSummaries = await _metricsRepo.GetAllAppInstallSummariesAsync(targetDate);
            else
                appSummaries = await _metricsRepo.GetAppInstallSummariesByTenantAsync(tenantId, targetDate);

            var relevantApps = appSummaries.Where(a => sessionIdSet.Contains(a.SessionId)).ToList();
            var appsPerSession = relevantApps.GroupBy(a => a.SessionId).Select(g => g.Count()).ToList();
            var avgAppsPerSession = appsPerSession.Count > 0 ? Math.Round(appsPerSession.Average(), 1) : 0;
            var totalUniqueApps = relevantApps.Select(a => a.AppName).Distinct(StringComparer.OrdinalIgnoreCase).Count();

            // Script metrics: computed from session-level counters (zero extra queries)
            var totalPlatformScripts = sessions.Sum(s => s.PlatformScriptCount);
            var totalRemediationScripts = sessions.Sum(s => s.RemediationScriptCount);
            var avgPlatformScripts = sessions.Count > 0 ? Math.Round(sessions.Average(s => (double)s.PlatformScriptCount), 1) : 0;
            var avgRemediationScripts = sessions.Count > 0 ? Math.Round(sessions.Average(s => (double)s.RemediationScriptCount), 1) : 0;

            computeStart.Stop();

            return new UsageMetricsSnapshot
            {
                Date = date,
                TenantId = tenantId,
                ComputedAt = DateTime.UtcNow,
                ComputeDurationMs = (int)computeStart.ElapsedMilliseconds,
                SessionsTotal = sessions.Count,
                SessionsSucceeded = succeeded,
                SessionsFailed = sessions.Count(s => s.Status == SessionStatus.Failed),
                SessionsInProgress = sessions.Count(s => s.Status == SessionStatus.InProgress),
                SessionsIncomplete = sessions.Count(s => s.Status == SessionStatus.Incomplete),
                SessionsSuccessRate = successRate,
                AvgDurationMinutes = avgDuration,
                MedianDurationMinutes = medianDuration,
                P95DurationMinutes = p95Duration,
                P99DurationMinutes = p99Duration,
                UniqueTenants = tenantId == "global" ? sessions.Select(s => s.TenantId).Distinct().Count() : 0,
                UserDrivenSessions = sessions.Count(s => s.IsUserDriven),
                WhiteGloveSessions = sessions.Count(s => s.IsPreProvisioned),
                UniqueUsers = uniqueUsers,
                LoginCount = loginCount,
                TopManufacturers = JsonConvert.SerializeObject(manufacturers),
                TopModels = JsonConvert.SerializeObject(models),
                AvgAppsPerSession = avgAppsPerSession,
                TotalUniqueApps = totalUniqueApps,
                AvgPlatformScriptsPerSession = avgPlatformScripts,
                AvgRemediationScriptsPerSession = avgRemediationScripts,
                TotalPlatformScripts = totalPlatformScripts,
                TotalRemediationScripts = totalRemediationScripts
            };
        }

        // Plan §5 PR6 / §16 R14: the session retention loop that previously lived here is now
        // owned by SessionDeletionMaintenanceFunction (12h cadence, dedicated watchdog OpsEvents,
        // cascade-delete dispatch via SessionRetentionFanoutService). The non-session tail of
        // this method (UserUsageLog + RuleStats cleanup) was already a separate method
        // (CleanupOldUsageDataAsync), the body of the catalog task usageData.

        /// <summary>
        /// Reconciles rule stats for a given date by computing global aggregate rows
        /// from per-tenant rows. This ensures consistency even if real-time global
        /// increments were missed (e.g. during transient failures).
        /// </summary>
        private async Task AggregateRuleStatsForDateAsync(DateTime targetDate, MaintenanceTaskReporter report)
        {
            try
            {
                var dateStr = targetDate.ToString("yyyy-MM-dd");
                // One partition read per registered tenant (D-199). A tenant whose configuration
                // row is gone (offboarded) no longer contributes to the global aggregate.
                var tenantIds = await _maintenanceRepo.GetAllTenantIdsAsync();
                var tenantEntries = await _metricsRepo.GetRuleStatsForTenantsAsync(tenantIds, dateStr, dateStr);

                if (tenantEntries.Count == 0)
                {
                    _logger.LogInformation("No tenant rule stats for {Date}, skipping rule stats aggregation", dateStr);
                    return;
                }

                // Group by RuleId to compute global aggregates
                var groups = tenantEntries.GroupBy(e => e.RuleId);
                int written = 0;

                foreach (var group in groups)
                {
                    var first = group.First();
                    var totalFire = group.Sum(e => e.FireCount);
                    var totalEval = group.Sum(e => e.EvaluationCount);
                    var totalSessions = group.Sum(e => e.SessionsEvaluated);
                    var totalConfSum = group.Sum(e => e.ConfidenceScoreSum);

                    var globalEntry = new RuleStatsEntry
                    {
                        Date = dateStr,
                        TenantId = "global",
                        RuleId = first.RuleId,
                        RuleType = first.RuleType,
                        RuleTitle = first.RuleTitle,
                        Category = first.Category,
                        Severity = first.Severity,
                        FireCount = totalFire,
                        EvaluationCount = totalEval,
                        SessionsEvaluated = totalSessions,
                        ConfidenceScoreSum = totalConfSum,
                        AvgConfidenceScore = totalFire > 0 ? Math.Round((double)totalConfSum / totalFire, 1) : 0,
                        UpdatedAt = DateTime.UtcNow
                    };

                    await _metricsRepo.SaveRuleStatsEntryAsync(globalEntry);
                    written++;
                }

                _logger.LogInformation("Rule stats aggregation for {Date}: reconciled {Count} global rule entries from {TenantEntries} tenant entries",
                    dateStr, written, tenantEntries.Count);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to aggregate rule stats for {Date} (non-fatal)", targetDate.ToString("yyyy-MM-dd"));
                report.Fail($"rule stats {targetDate:yyyy-MM-dd}", ex);
            }
        }

        // ===== F1 TIME ATTRIBUTION (insights spec §F1, PR2) =====

        /// <summary>Rolling sweep window: sessions started in the last 30 days (spec backfill horizon).</summary>
        private const int TimeAttributionSweepDays = 30;

        /// <summary>
        /// RowKey date component of the rolling-window aggregate rows ("rolling30|{class}").
        /// Sorts after every "yyyy-MM-dd|…" key, so date-range reads and the age-based retention
        /// sweep never touch these perpetually-refreshed rows.
        /// </summary>
        internal const string RollingAggregateDateKey = "rolling30";

        /// <summary>
        /// Self-healing sweep for the F1 time attribution — deliberately NOT hooked into the
        /// usage-snapshot catch-up (that pass skips dates whose snapshot already exists, and a
        /// session that terminates days after it STARTED would then never reach its date's
        /// aggregate). Owns both halves for the rolling window:
        /// 1. Breakdown backfill: every terminal Succeeded/Failed session gets its breakdown
        ///    computed if missing or written by an older AttributionVersion (rule 8: aggregates
        ///    never mix algorithm versions — a stale row that cannot be recomputed, because its
        ///    events aged out, counts as missing rather than polluting the stats). The inline
        ///    terminal-transition compute is the primary writer; this converges to point-read
        ///    existence checks.
        /// 2. Daily aggregates: recomputed idempotently per (tenant × enrollment class × date)
        ///    plus the "global" rows — late-terminating sessions and backfilled breakdowns are
        ///    folded in on the next run by construction.
        /// Sessions with a deletion cascade in flight are skipped so the sweep cannot write a
        /// breakdown row after the session's deletion manifest was snapshotted.
        /// </summary>
        internal Task SweepTimeAttributionAsync(IReadOnlyList<SessionSummary> sweepWindow, MaintenanceTaskReporter report)
            => RunTimeAttributionPassAsync(_metricsRepo, _logger, sweepWindow, day: null, () => DateTime.UtcNow, report);

        /// <summary>
        /// The sweep for one day (the task run with a date): the breakdowns of the sessions that started on
        /// <paramref name="date"/>, healed by the sweep's rule, and that day's aggregate rows. The rolling rows stay as
        /// they are; the next sweep refreshes them.
        /// </summary>
        internal Task RecomputeTimeAttributionDayAsync(DateTime date, IReadOnlyList<SessionSummary> sweepWindow, MaintenanceTaskReporter report)
            => RunTimeAttributionPassAsync(_metricsRepo, _logger, sweepWindow, date.Date, () => DateTime.UtcNow, report);

        /// <summary>
        /// The pass behind <see cref="SweepTimeAttributionAsync"/> (<paramref name="day"/> null: the last 30 days and the
        /// rolling rows) and <see cref="RecomputeTimeAttributionDayAsync"/> (one day's sessions and rows).
        /// </summary>
        internal static async Task RunTimeAttributionPassAsync(
            IMetricsRepository metricsRepo, ILogger logger, IReadOnlyList<SessionSummary> sweepWindow, DateTime? day,
            Func<DateTime> utcNow, MaintenanceTaskReporter report)
        {
            var sw = Stopwatch.StartNew();
            var today = utcNow().Date;
            var sessions = day is { } dayStart
                ? sweepWindow.Where(s => s.StartedAt >= dayStart && s.StartedAt < dayStart.AddDays(1)).ToList()
                : SliceSweepWindow(sweepWindow, today.AddDays(-TimeAttributionSweepDays));

            var pairs = new List<(SessionSummary Session, SessionTimeBreakdown Breakdown)>();
            var missing = new List<SessionSummary>();
            var computed = 0;

            foreach (var session in sessions)
            {
                if (session.Status != SessionStatus.Succeeded && session.Status != SessionStatus.Failed)
                    continue;
                if (!session.DurationSeconds.HasValue || session.DurationSeconds.Value <= 0)
                    continue;
                if (!string.IsNullOrEmpty(session.DeletionState) && session.DeletionState != "None")
                    continue;

                var breakdown = await metricsRepo.GetSessionTimeBreakdownAsync(session.TenantId, session.SessionId);
                // Recompute when the row is missing, algorithm-stale, OR computed from an
                // incomplete event stream: the inline terminal compute is one-shot, but
                // batches can arrive AFTER the terminal transition (upload lag, replays,
                // the agent's async esp_config re-emits) — the session's EventCount is the
                // change signal (Codex review finding).
                var eventCountMoved = breakdown != null && breakdown.EventCountAtCompute != session.EventCount;
                if (breakdown == null || breakdown.AttributionVersion != TimeAttributionCalculator.CurrentVersion || eventCountMoved)
                {
                    var hadNoRow = breakdown == null;
                    breakdown = await metricsRepo.ComputeAndStoreSessionTimeBreakdownAsync(session.TenantId, session.SessionId);
                    if (breakdown != null) computed++;
                    // Late batches can also carry esp_config_detected re-emits and app
                    // events — re-join the blocking evidence from the fuller stream.
                    // Idempotent, positive-evidence-only; also heals sessions that went
                    // terminal before the resolution seam existed (hadNoRow backfill).
                    if (eventCountMoved || hadNoRow)
                    {
                        await metricsRepo.ResolveEspBlockingForSessionAsync(session.TenantId, session.SessionId);
                        // Same late-batch reasoning: an app row opened after the agent's
                        // shutdown batch was never closed — the sweep is its self-heal.
                        await metricsRepo.CloseOpenAppInstallsForSessionAsync(session.TenantId, session.SessionId);
                        // And a registry failure code (D-393) that arrived with a late batch.
                        await metricsRepo.ResolveRegistryFailureCodesForSessionAsync(session.TenantId, session.SessionId);
                    }
                }

                if (breakdown == null)
                    missing.Add(session); // events aged out before backfill — disclosed, never guessed
                else
                    pairs.Add((session, breakdown));
            }

            var now = utcNow();
            var aggregates = BuildTimeAttributionAggregates(pairs, missing, now);
            if (day == null)
            {
                // Rolling window rows (RK "rolling30|{class}"): range statistics computed over the
                // window's actual sessions. The daily rows can NOT be merged into a range claim
                // (a median of per-day medians is not the range median), so the fleet panel reads
                // these; the daily rows serve the per-day trend. Refreshed whole every sweep.
                // "Last 30 days" means exactly 30 calendar days including today — the sweep's own
                // query window is one day wider (backfill/late-heal coverage), so filter here.
                var rollingWindowStart = today.AddDays(-(TimeAttributionSweepDays - 1));
                aggregates.AddRange(BuildTimeAttributionAggregates(
                    pairs.Where(p => p.Session.StartedAt >= rollingWindowStart).ToList(),
                    missing.Where(s => s.StartedAt >= rollingWindowStart).ToList(),
                    now, RollingAggregateDateKey));
            }
            var saved = 0;
            foreach (var aggregate in aggregates)
            {
                if (await metricsRepo.SaveTimeAttributionAggregateAsync(aggregate))
                    saved++;
                else
                    report.Fail($"aggregate row {aggregate.TenantId} {aggregate.Date} {aggregate.EnrollmentClass}");
            }

            // Stale-bucket reconcile (Codex review): a bucket that existed on a previous run
            // but was NOT regenerated now (its sessions were deleted, or its class left the
            // window) must not keep serving old numbers — a rolling row would otherwise stay
            // stale forever. Scope: every partition this run wrote rows for, over the dates it
            // covered; a partition that went FULLY quiet is not enumerable here — its rolling rows
            // are neutralized read-side by the ComputedAt age filter in TimeAttributionResponse,
            // and its daily rows age out of every queried window by construction.
            var generatedKeys = new HashSet<(string TenantId, string Date, string Class)>(
                aggregates.Select(a => (a.TenantId, a.Date, a.EnrollmentClass)));
            var removedStale = 0;
            foreach (var partition in aggregates.Select(a => a.TenantId).Distinct().ToList())
            {
                var existingRows = day is { } reconciledDay
                    ? await metricsRepo.GetTimeAttributionAggregatesAsync(partition, reconciledDay, reconciledDay)
                    : await metricsRepo.GetRollingTimeAttributionAggregatesAsync(partition);
                if (day == null)
                    existingRows.AddRange(await metricsRepo.GetTimeAttributionAggregatesAsync(
                        partition, today.AddDays(-TimeAttributionSweepDays), today));
                foreach (var row in existingRows)
                {
                    if (generatedKeys.Contains((partition, row.Date, row.EnrollmentClass))) continue;
                    await metricsRepo.DeleteTimeAttributionAggregateAsync(partition, row.Date, row.EnrollmentClass);
                    removedStale++;
                }
            }

            sw.Stop();
            logger.LogInformation(
                "Time-attribution sweep ({Scope}): {Sessions} terminal sessions, {Computed} breakdowns computed, {Missing} missing, {Aggregates} aggregate rows written, {Removed} stale buckets removed in {Ms}ms",
                day is { } scopeDay ? scopeDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : $"{TimeAttributionSweepDays}d window",
                pairs.Count + missing.Count, computed, missing.Count, saved, removedStale, sw.ElapsedMilliseconds);
            report.Count("breakdowns computed", computed);
            report.Count("rows written", saved);
            report.Count("stale rows removed", removedStale);
        }

        /// <summary>
        /// Pure aggregation core behind <see cref="SweepTimeAttributionAsync"/> — internal static
        /// so the bucketing/gating contract is pinned by unit tests. Per (tenant × class × date)
        /// bucket plus mirrored "global" rows: only breakdowns without DURATION-critical flags
        /// (<see cref="TimeAttributionFlagQuality.DurationCriticalFlags"/>) form the statistics —
        /// blocking-set-only flags stay in (their spans are sound; unknown blocking simply
        /// contributes no per-app intervals); excluded and missing ones are counted, never
        /// silently dropped (rule 7).
        /// Rows are written even below the ≥20 UI gate — the UI needs the n (rule 4). Segment
        /// stats always carry the nine canonical segments + unattributed (a session without a
        /// span of a segment contributes 0 — the honest "per enrollment of this class" answer).
        /// The RealmJoin counts include flagged breakdowns: they count outcomes, not durations. A session
        /// counts as "RealmJoin did not start" only when it waited for RealmJoin.
        /// Per-app rows gate at ≥5 sessions, order by median interval, cap 20.
        /// </summary>
        internal static List<TimeAttributionDailyAggregate> BuildTimeAttributionAggregates(
            IReadOnlyList<(SessionSummary Session, SessionTimeBreakdown Breakdown)> pairs,
            IReadOnlyList<SessionSummary> missing,
            DateTime computedAtUtc,
            string? fixedDateKey = null)
        {
            const int minSessionsPerAppRow = 5;
            const int maxAppRows = 20;

            var buckets = new Dictionary<(string TenantId, string Date, string Class), List<SessionTimeBreakdown>>();
            var flaggedCounts = new Dictionary<(string, string, string), int>();
            var missingCounts = new Dictionary<(string, string, string), int>();
            var realmJoinCounts = new Dictionary<(string, string, string), int>();
            var realmJoinNotStartedCounts = new Dictionary<(string, string, string), int>();

            void Bump(Dictionary<(string, string, string), int> map, (string, string, string) key)
            {
                map.TryGetValue(key, out var current);
                map[key] = current + 1;
            }

            foreach (var (session, breakdown) in pairs)
            {
                var date = fixedDateKey ?? session.StartedAt.ToString("yyyy-MM-dd");
                var cls = EnrollmentClasses.Of(session);
                foreach (var tenantKey in new[] { session.TenantId, "global" })
                {
                    var key = (tenantKey, date, cls);
                    if (breakdown.RealmJoin != null)
                    {
                        Bump(realmJoinCounts, key);
                        // Only a session that waited for RealmJoin: a wait that ran out before everything else
                        // was done held nothing up (not_started without a waiting_for_realmjoin span).
                        if (breakdown.RealmJoin.Outcome == RealmJoinOutcomes.NotStarted && breakdown.RealmJoin.WaitSeconds > 0)
                            Bump(realmJoinNotStartedCounts, key);
                    }
                    if (TimeAttributionFlagQuality.ExcludesFromFleetStats(breakdown.QualityFlags))
                    {
                        Bump(flaggedCounts, key);
                        // Flagged sessions still materialize the bucket so a day whose sessions
                        // were ALL flagged yields a row disclosing exactly that.
                        if (!buckets.ContainsKey(key)) buckets[key] = new List<SessionTimeBreakdown>();
                        continue;
                    }
                    if (!buckets.TryGetValue(key, out var list))
                    {
                        list = new List<SessionTimeBreakdown>();
                        buckets[key] = list;
                    }
                    list.Add(breakdown);
                }
            }

            foreach (var session in missing)
            {
                var date = fixedDateKey ?? session.StartedAt.ToString("yyyy-MM-dd");
                var cls = EnrollmentClasses.Of(session);
                foreach (var tenantKey in new[] { session.TenantId, "global" })
                {
                    var key = (tenantKey, date, cls);
                    Bump(missingCounts, key);
                    if (!buckets.ContainsKey(key)) buckets[key] = new List<SessionTimeBreakdown>();
                }
            }

            var segmentKeys = new[]
            {
                TimeAttributionSegments.DevicePrep,
                TimeAttributionSegments.EspApps,
                TimeAttributionSegments.OsUpdate,
                TimeAttributionSegments.AwaitingSignIn,
                TimeAttributionSegments.IdentityHello,
                TimeAttributionSegments.UserEsp,
                TimeAttributionSegments.WaitingForRealmJoin,
                TimeAttributionSegments.RealmJoin,
                TimeAttributionSegments.DesktopHandoff,
                TimeAttributionSegments.Unattributed,
            };

            var result = new List<TimeAttributionDailyAggregate>();
            foreach (var entry in buckets)
            {
                var (tenantId, date, cls) = entry.Key;
                var clean = entry.Value;

                var aggregate = new TimeAttributionDailyAggregate
                {
                    TenantId = tenantId,
                    Date = date,
                    EnrollmentClass = cls,
                    AttributionVersion = TimeAttributionCalculator.CurrentVersion,
                    CleanSessionCount = clean.Count,
                    FlaggedExcludedCount = flaggedCounts.TryGetValue(entry.Key, out var f) ? f : 0,
                    MissingBreakdownCount = missingCounts.TryGetValue(entry.Key, out var m) ? m : 0,
                    RealmJoinSessionCount = realmJoinCounts.TryGetValue(entry.Key, out var rj) ? rj : 0,
                    RealmJoinNotStartedCount = realmJoinNotStartedCounts.TryGetValue(entry.Key, out var rjNotStarted) ? rjNotStarted : 0,
                    ComputedAt = computedAtUtc,
                };

                if (clean.Count > 0)
                {
                    var totalsPerSession = clean
                        .Select(b =>
                        {
                            var totals = b.GetSegmentTotals();
                            totals[TimeAttributionSegments.Unattributed] = b.UnattributedSeconds;
                            return totals;
                        })
                        .ToList();

                    var durations = clean.Select(b => (double)b.WallClockSeconds).OrderBy(v => v).ToList();
                    aggregate.TotalStats = new TimeAttributionTotalStat
                    {
                        MedianSeconds = (int)Math.Round(MetricsMath.Percentile(durations, 50)),
                        P75Seconds = (int)Math.Round(MetricsMath.Percentile(durations, 75)),
                        P90Seconds = (int)Math.Round(MetricsMath.Percentile(durations, 90)),
                    };

                    foreach (var segmentKey in segmentKeys)
                    {
                        var values = totalsPerSession
                            .Select(t => t.TryGetValue(segmentKey, out var v) ? (double)v : 0d)
                            .OrderBy(v => v)
                            .ToList();
                        aggregate.SegmentStats.Add(new TimeAttributionSegmentStat
                        {
                            SegmentKey = segmentKey,
                            MedianSeconds = (int)Math.Round(MetricsMath.Percentile(values, 50)),
                            P75Seconds = (int)Math.Round(MetricsMath.Percentile(values, 75)),
                            P90Seconds = (int)Math.Round(MetricsMath.Percentile(values, 90)),
                        });
                    }

                    aggregate.TopBlockingApps = clean
                        .SelectMany(b => b.BlockingApps.Select(interval => (Breakdown: b, Interval: interval)))
                        .GroupBy(x => x.Interval.AppId, StringComparer.OrdinalIgnoreCase)
                        .Where(g => g.Count() >= minSessionsPerAppRow)
                        .Select(g =>
                        {
                            var seconds = g.Select(x => (double)x.Interval.Seconds).OrderBy(v => v).ToList();
                            var savings = g
                                // Cap at the session's wall clock: the what-if delta is computed
                                // from raw interval endpoints, which can straddle the WhiteGlove
                                // pause — no removal can save more than the enrollment took.
                                .Select(x => (double)Math.Min(
                                    TimeAttributionCalculator.WhatIfSavingSeconds(x.Breakdown.BlockingApps, g.Key),
                                    x.Breakdown.WallClockSeconds))
                                .OrderBy(v => v)
                                .ToList();
                            return new TimeAttributionBlockingAppStat
                            {
                                AppId = g.Key,
                                AppName = g.Select(x => x.Interval.AppName).FirstOrDefault(n => !string.IsNullOrEmpty(n)) ?? string.Empty,
                                SessionCount = g.Count(),
                                MedianSeconds = (int)Math.Round(MetricsMath.Percentile(seconds, 50)),
                                P75Seconds = (int)Math.Round(MetricsMath.Percentile(seconds, 75)),
                                MedianSavingSeconds = (int)Math.Round(MetricsMath.Percentile(savings, 50)),
                                P75SavingSeconds = (int)Math.Round(MetricsMath.Percentile(savings, 75)),
                            };
                        })
                        .OrderByDescending(a => a.MedianSeconds)
                        .ThenBy(a => a.AppName, StringComparer.OrdinalIgnoreCase)
                        .Take(maxAppRows)
                        .ToList();
                }

                result.Add(aggregate);
            }

            return result;
        }

        /// <summary>
        /// Deletes usage tracking records older than 90 days from UserUsageLog and McpTenantUsage, plus the rule-stats,
        /// login and presence rows past their lifetime. Each table is its own step: one that fails is reported and the
        /// others still run.
        /// </summary>
        internal async Task CleanupOldUsageDataAsync(MaintenanceTaskReporter report)
        {
            var cutoffDate = DateTime.UtcNow.AddDays(-90).ToString("yyyyMMdd");
            try
            {
                var deleted = await _userUsageRepo.DeleteRecordsOlderThanAsync(cutoffDate);
                report.Count("deleted", deleted);

                if (deleted > 0)
                    _logger.LogInformation("Usage data cleanup: deleted {Count} records older than 90 days (cutoff: {Cutoff})", deleted, cutoffDate);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup old usage data");
                report.Fail("UserUsageLog cleanup", ex);
            }

            try
            {
                var deleted = await _userUsageRepo.DeleteTenantRecordsOlderThanAsync(cutoffDate);
                report.Count("deleted", deleted);

                if (deleted > 0)
                    _logger.LogInformation("Tenant MCP usage cleanup: deleted {Count} counters older than 90 days (cutoff: {Cutoff})", deleted, cutoffDate);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup old tenant MCP usage counters");
                report.Fail("McpTenantUsage cleanup", ex);
            }

            // Rule stats: tenant partitions follow the tenant's retention (pruned per tenant by the
            // retention fanout); this pass is their ceiling, plus the platform rows and the legacy
            // layout at their own lifetime.
            try
            {
                var ruleStatsTenantIds = await _maintenanceRepo.GetAllTenantIdsAsync();
                var deletedRuleStats = await _metricsRepo.DeleteRuleStatsOlderThanAsync(
                    DateTime.UtcNow.AddDays(-DataLifetimes.TenantRowCeilingDays),
                    DateTime.UtcNow.AddDays(-DataLifetimes.GlobalRuleStatsDays),
                    ruleStatsTenantIds);
                report.Count("deleted", deletedRuleStats);

                if (deletedRuleStats > 0)
                    _logger.LogInformation("Rule stats cleanup: deleted {Count} entries beyond the tenant ceiling or platform lifetime", deletedRuleStats);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup old rule stats");
                report.Fail("RuleStats cleanup", ex);
            }

            // User activity retention: delete login rows older than 90 days. The UserActivity table is
            // append-only (one row per login) and is otherwise only wiped on tenant offboarding, so
            // without this it grows unbounded and the full-table activity-metric scans get slower.
            try
            {
                var userActivityCutoff = DateTime.UtcNow.AddDays(-90);
                var deletedUserActivity = await _metricsRepo.DeleteUserActivityOlderThanAsync(userActivityCutoff);
                report.Count("deleted", deletedUserActivity);

                if (deletedUserActivity > 0)
                    _logger.LogInformation("User activity cleanup: deleted {Count} login rows older than 90 days", deletedUserActivity);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup old user activity");
                report.Fail("UserActivity cleanup", ex);
            }

            // Presence retention: delete stale presence rows older than 1 day. Presence is purely a
            // "currently active" view (read only for windows ≤60 min); historical activity is covered by
            // the UserActivity table, so older presence rows carry zero value. A 1-day window minimizes
            // data (a one-off tester's UPN doesn't linger) and keeps the LastSeen scan in
            // GetActivePresenceAsync (a cross-partition scan polled every 30s by the GA page) tiny.
            try
            {
                var presenceCutoff = DateTime.UtcNow.AddDays(-1);
                var deletedPresence = await _metricsRepo.DeleteUserPresenceOlderThanAsync(presenceCutoff);
                report.Count("deleted", deletedPresence);

                if (deletedPresence > 0)
                    _logger.LogInformation("Presence cleanup: deleted {Count} stale rows older than 1 day", deletedPresence);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup stale presence rows");
                report.Fail("UserPresence cleanup", ex);
            }
        }

        /// <summary>
        /// Rolls the platform-wide stats (public landing page, no auth) up from the per-tenant
        /// counters. The hot paths increment the tenant rows only; this run adds the growth of
        /// their sums since the previous run to the platform row, so the figures move in
        /// two-hour steps. A tenant whose counter floor could not be written is reported, and so
        /// is the rollup it holds back: the landing page figures then stay where they are.
        /// </summary>
        internal async Task RecomputePlatformStatsAsync(MaintenanceTaskReporter report)
        {
            _logger.LogInformation("Recomputing platform stats...");
            var sw = Stopwatch.StartNew();

            var tenantIds = await _maintenanceRepo.GetAllTenantIdsAsync();
            var allConfigs = await _tenantConfigService.GetAllConfigurationsAsync();
            long totalUsers = 0;
            var liveModels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var floorsInPlace = true;

            foreach (var tid in tenantIds)
            {
                var sessions = await _sessionRepo.GetSessionsAsync(tid);
                long liveEvents = 0;

                foreach (var s in sessions)
                {
                    var modelKey = $"{s.Manufacturer} {s.Model}".Trim();
                    if (!string.IsNullOrEmpty(modelKey))
                        liveModels.Add(modelKey);
                    liveEvents += s.EventCount;
                }

                var userMetrics = await _metricsRepo.GetUserActivityMetricsAsync(tid);
                totalUsers += userMetrics.TotalUniqueUsers;

                // Seed / self-heal the cumulative per-tenant counters: the live figures
                // (within retention) are a lower bound for "since signup". Raise-only —
                // retention prunes sessions, so overwriting would regress the counters.
                if (sessions.Count > 0)
                {
                    var floorWritten = await _metricsRepo.EnsureTenantStatFloorsAsync(tid, new Dictionary<string, long>
                    {
                        [nameof(TenantStats.TotalEnrollments)] = sessions.Count,
                        [nameof(TenantStats.SuccessfulEnrollments)] = sessions.Count(s => s.Status == SessionStatus.Succeeded),
                        [nameof(TenantStats.TotalEventsProcessed)] = liveEvents,
                    });
                    if (!floorWritten)
                    {
                        floorsInPlace = false;
                        report.Fail($"tenant {tid} counter floor");
                    }
                }
            }

            // A floor that lands one run late would be counted as growth although the
            // platform row already contains it. Skip the rollup; the baseline stays, so the
            // next run adds the whole growth since the last successful one.
            if (!floorsInPlace)
            {
                _logger.LogWarning("Platform stats rollup skipped: a tenant counter floor could not be written");
                report.Fail("platform rollup skipped: a tenant counter floor could not be written");
                return;
            }

            var tenantStats = await _metricsRepo.GetAllTenantStatsAsync();
            var sources = new PlatformRollupSources
            {
                TotalEnrollments = tenantStats.Sum(t => t.TotalEnrollments),
                SuccessfulEnrollments = tenantStats.Sum(t => t.SuccessfulEnrollments),
                TotalEventsProcessed = tenantStats.Sum(t => t.TotalEventsProcessed),
                ActiveTenants = tenantStats.Count(t => t.TotalEnrollments > 0),
                SeenDeviceModels = await _metricsRepo.RecordSeenDeviceModelsAsync(liveModels),
            };

            var nowUtc = DateTime.UtcNow;
            var signedUpTenants = allConfigs.Count;
            var stats = await _metricsRepo.RollupPlatformStatsAsync(
                (existing, baseline) => BuildPlatformStatsRollup(existing, baseline, sources, totalUsers, signedUpTenants, nowUtc),
                sources);
            if (stats == null)
            {
                _logger.LogWarning("Platform stats rollup was not persisted; publish skipped");
                report.Fail("platform rollup not persisted");
                return;
            }

            await TryPublishPlatformStatsJsonAsync(stats, report);

            sw.Stop();
            _logger.LogInformation($"Platform stats rolled up in {sw.ElapsedMilliseconds}ms: " +
                $"{stats.TotalEnrollments} enrollments, {stats.TotalUsers} users, {tenantIds.Count} tenants, " +
                $"{stats.UniqueDeviceModels} models");
            report.Count("tenants", tenantIds.Count);
        }

        /// <summary>
        /// One cumulative platform counter: the persisted total plus the growth of its source
        /// since the previous run. The total is never derived from the source's absolute value —
        /// the sources shrink (retention prunes sessions, offboarding deletes a tenant's
        /// counters), and a high-water-mark over a shrinking source stops moving for good. A
        /// shrunken source costs the growth of that one interval. Without a baseline (first run)
        /// the source is a lower bound only, so nothing already contained in the total is added
        /// a second time.
        /// </summary>
        internal static long Accumulate(long existingTotal, long? previousSource, long currentSource)
            => previousSource is null
                ? Math.Max(existingTotal, currentSource)
                : existingTotal + Math.Max(0, currentSource - previousSource.Value);

        /// <summary>
        /// Merges one rollup run into the persisted platform row ("since release" counters for the
        /// public landing page). TotalUsers stays a high-water-mark over the live count: a
        /// persisted set of users would outlive the user-activity retention. IssuesDetected is
        /// increment-only and carried over for the published JSON; the storage write leaves it
        /// alone. TotalSignedUpTenants is current state — the TenantConfiguration table is not
        /// retention-pruned, so a drop reflects real offboarding, not data loss.
        /// </summary>
        internal static PlatformStats BuildPlatformStatsRollup(
            PlatformStats? existing,
            PlatformRollupSources? baseline,
            PlatformRollupSources sources,
            long recomputedUsers,
            long signedUpTenants,
            DateTime nowUtc)
        {
            return new PlatformStats
            {
                TotalEnrollments = Accumulate(existing?.TotalEnrollments ?? 0, baseline?.TotalEnrollments, sources.TotalEnrollments),
                SuccessfulEnrollments = Accumulate(existing?.SuccessfulEnrollments ?? 0, baseline?.SuccessfulEnrollments, sources.SuccessfulEnrollments),
                TotalEventsProcessed = Accumulate(existing?.TotalEventsProcessed ?? 0, baseline?.TotalEventsProcessed, sources.TotalEventsProcessed),
                TotalTenants = Accumulate(existing?.TotalTenants ?? 0, baseline?.ActiveTenants, sources.ActiveTenants),
                UniqueDeviceModels = Accumulate(existing?.UniqueDeviceModels ?? 0, baseline?.SeenDeviceModels, sources.SeenDeviceModels),
                TotalUsers = Math.Max(recomputedUsers, existing?.TotalUsers ?? 0),
                TotalSignedUpTenants = signedUpTenants,
                IssuesDetected = existing?.IssuesDetected ?? 0,
                LastFullCompute = nowUtc,
                LastUpdated = nowUtc
            };
        }

        /// <summary>
        /// Publishes versioned platform stats JSON + alias manifest to Blob Storage. A failed
        /// publish is logged and reported; the rollup it publishes is already persisted.
        /// </summary>
        private async Task TryPublishPlatformStatsJsonAsync(PlatformStats stats, MaintenanceTaskReporter report)
        {
            try
            {
                var adminConfig = await _adminConfigurationService.GetConfigurationAsync();
                var containerSasUrl = adminConfig.PlatformStatsBlobSasUrl?.Trim();

                if (string.IsNullOrWhiteSpace(containerSasUrl))
                {
                    _logger.LogInformation("Skipping platform stats JSON publish: PlatformStatsBlobSasUrl is not configured.");
                    return;
                }

                var containerClient = new BlobContainerClient(new Uri(containerSasUrl));
                var generatedAtUtc = DateTime.UtcNow;
                var versionedFileName = PlatformStatsVersionedFileName(generatedAtUtc);

                var versionedPayload = new
                {
                    totalEnrollments = stats.TotalEnrollments,
                    totalUsers = stats.TotalUsers,
                    totalTenants = stats.TotalTenants,
                    totalSignedUpTenants = stats.TotalSignedUpTenants,
                    uniqueDeviceModels = stats.UniqueDeviceModels,
                    totalEventsProcessed = stats.TotalEventsProcessed,
                    successfulEnrollments = stats.SuccessfulEnrollments,
                    issuesDetected = stats.IssuesDetected,
                    lastFullCompute = stats.LastFullCompute,
                    lastUpdated = stats.LastUpdated
                };

                var aliasPayload = new
                {
                    latest = versionedFileName,
                    generatedAtUtc = generatedAtUtc.ToString("o")
                };

                await UploadJsonBlobAsync(containerClient, versionedFileName, versionedPayload, PlatformStatsVersionedCacheControl);
                await UploadJsonBlobAsync(containerClient, PlatformStatsAliasFileName, aliasPayload, PlatformStatsAliasCacheControl);

                _logger.LogInformation(
                    "Published platform stats JSON blobs: versioned={VersionedFile} and alias={AliasFile}",
                    versionedFileName,
                    PlatformStatsAliasFileName);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to publish platform stats JSON to Blob Storage. Maintenance continues.");
                report.Fail("platform stats JSON publish", ex);
            }
        }

        /// <summary>
        /// Name of the versioned stats file of one publish. The file is served immutable for a year
        /// (<see cref="PlatformStatsVersionedCacheControl"/>), so a name must never be written twice:
        /// maintenance publishes every 2 hours, and the per-day name of the once-a-night schedule was
        /// rewritten up to 12 times a day under that header — caches kept the first copy of the day.
        /// Browsers revalidate only the manifest, which names the current file.
        /// </summary>
        internal static string PlatformStatsVersionedFileName(DateTime generatedAtUtc) =>
            $"platform-stats.{generatedAtUtc.ToString("yyyy-MM-dd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}.json";

        private async Task UploadJsonBlobAsync(BlobContainerClient containerClient, string blobName, object payload, string cacheControl)
        {
            var blobClient = containerClient.GetBlobClient(blobName);
            var json = JsonConvert.SerializeObject(payload);
            await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));

            // Headers and tier travel with the upload, which still overwrites (the manifest relies on
            // it). Set in follow-up calls, the blob was briefly served without Cache-Control and
            // content type, and stayed that way when a follow-up call failed.
            await blobClient.UploadAsync(stream, new BlobUploadOptions
            {
                HttpHeaders = new BlobHttpHeaders
                {
                    ContentType = "application/json; charset=utf-8",
                    CacheControl = cacheControl
                },
                AccessTier = AccessTier.Hot
            });
        }

        /// <summary>
        /// Removes distress reports older than 14 days. Distress data is unverified
        /// and low-volume; short retention keeps Table Storage lean.
        /// </summary>
        internal async Task CleanupOldDistressReportsAsync(MaintenanceTaskReporter report)
        {
            const int retentionDays = 14;
            var cutoff = DateTime.UtcNow.AddDays(-retentionDays);
            _logger.LogInformation("Starting distress report cleanup (retention: {Days} days, cutoff: {Cutoff:yyyy-MM-dd})", retentionDays, cutoff);

            var tenantIds = await _maintenanceRepo.GetAllTenantIdsAsync();
            var totalDeleted = 0;

            foreach (var tenantId in tenantIds)
            {
                try
                {
                    var deleted = await _distressReportRepo.DeleteDistressReportsOlderThanAsync(tenantId, cutoff);
                    if (deleted > 0)
                    {
                        totalDeleted += deleted;
                        _logger.LogInformation("Tenant {TenantId}: Deleted {Count} old distress reports", tenantId, deleted);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to cleanup distress reports for tenant {TenantId}", tenantId);
                    report.Fail($"tenant {tenantId}", ex);
                }
            }

            _logger.LogInformation("Distress report cleanup complete: {Total} reports deleted across all tenants", totalDeleted);
            report.Count("deleted", totalDeleted);
        }

        /// <summary>
        /// Verifies that agent binaries and bootstrap script are available on the canonical
        /// download alias (Front Door → current blob origin) AND on the legacy blob keepalive
        /// account that already-deployed customer bootstrap scripts still use.
        /// Records an OpsEvent for each missing item so Global Admins see it in the dashboard; an
        /// endpoint that cannot be reached at all is an OpsEvent too, and a failed check.
        /// </summary>
        internal async Task CheckAgentBlobStorageAsync(MaintenanceTaskReporter report)
        {
            _logger.LogInformation("Checking agent download endpoint availability...");

            var probes = new (string Label, string Url)[]
            {
                ($"Agent ZIP ({AutopilotMonitor.Shared.Constants.AgentZipFileName}, download alias)",
                    $"{AutopilotMonitor.Shared.Constants.AgentDownloadBaseUrl}/{AutopilotMonitor.Shared.Constants.AgentZipFileName}"),
                ($"Bootstrap script ({AutopilotMonitor.Shared.Constants.BootstrapScriptName}, download alias)",
                    $"{AutopilotMonitor.Shared.Constants.AgentDownloadBaseUrl}/{AutopilotMonitor.Shared.Constants.BootstrapScriptName}"),
                ($"Agent ZIP ({AutopilotMonitor.Shared.Constants.AgentZipFileName}, legacy blob keepalive)",
                    $"{AutopilotMonitor.Shared.Constants.AgentBlobBaseUrl}/{AutopilotMonitor.Shared.Constants.AgentZipFileName}"),
                ($"Bootstrap script ({AutopilotMonitor.Shared.Constants.BootstrapScriptName}, legacy blob keepalive)",
                    $"{AutopilotMonitor.Shared.Constants.AgentBlobBaseUrl}/{AutopilotMonitor.Shared.Constants.BootstrapScriptName}")
            };

            try
            {
                var client = _httpClientFactory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(15);

                var results = await Task.WhenAll(
                    probes.Select(p => client.SendAsync(new HttpRequestMessage(HttpMethod.Head, p.Url)))
                );

                var missing = 0;
                for (var i = 0; i < probes.Length; i++)
                {
                    if (results[i].IsSuccessStatusCode) continue;
                    missing++;
                    _logger.LogError("{Item} not available: HTTP {StatusCode}", probes[i].Label, (int)results[i].StatusCode);
                    await _opsEventService.RecordBlobStorageMissingAsync(probes[i].Label, (int)results[i].StatusCode);
                }
                report.Count("missing", missing);

                if (missing == 0)
                {
                    _logger.LogInformation("Agent download endpoint check passed: all binaries available on alias + legacy blob");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Agent download endpoint check failed — endpoints unreachable");
                await _opsEventService.RecordBlobStorageUnreachableAsync(ex.Message);
                report.Fail("agent download endpoints", ex);
            }
        }

        /// <summary>
        /// Removes operational events older than the configured retention period.
        /// Retention is controlled by AdminConfiguration.OpsEventRetentionDays (default: 90).
        /// </summary>
        internal async Task CleanupOldOpsEventsAsync(MaintenanceTaskReporter report)
        {
            var adminConfig = await _adminConfigurationService.GetConfigurationAsync();
            var retentionDays = adminConfig.OpsEventRetentionDays;

            if (retentionDays <= 0)
            {
                _logger.LogInformation("OpsEvents cleanup disabled (OpsEventRetentionDays = 0)");
                report.Skip($"OpsEventRetentionDays is {retentionDays}");
                return;
            }

            var cutoff = DateTime.UtcNow.AddDays(-retentionDays);
            _logger.LogInformation("Starting OpsEvents cleanup (retention: {Days} days, cutoff: {Cutoff:yyyy-MM-dd})", retentionDays, cutoff);

            var deleted = await _opsEventRepo.DeleteOpsEventsOlderThanAsync(cutoff);
            _logger.LogInformation("OpsEvents cleanup complete: {Deleted} events deleted", deleted);
            report.Count("deleted", deleted);

            if (deleted > 0)
            {
                await _opsEventService.RecordOpsEventCleanupAsync(deleted, retentionDays);
            }
        }

        /// <summary>
        /// Retention cleanup for append-only tables that previously had no purge mechanism and
        /// therefore grew unbounded: GlobalNotifications + TenantNotifications (hybrid: dismissed 30d /
        /// unread 180d), HardwareRejectionNotificationTracker (30d), UsageMetrics (180d), BackupJobs
        /// (365d), CacheSignals (1d), ConfigurationBackups (newest 10, 90d), plus the outer bounds of the rows that follow tenant retention (see
        /// <see cref="DataLifetimes"/>): AuditLogs, time-attribution, device-journey and
        /// verdict-calibration aggregates. Each table is handled in its own try/catch so one failure
        /// never blocks the others; a failed table is reported. Retention windows are fixed product decisions (no AdminConfig knob),
        /// mirroring the DistressReports pattern. PlatformStats is intentionally excluded — it is a
        /// single upserted row, not append-only.
        /// </summary>
        internal async Task CleanupUnboundedTablesAsync(MaintenanceTaskReporter report)
        {
            // Notifications use a hybrid policy: dismissed rows drop at the short window, but an
            // unread (still-actionable) admin warning survives until the long window so it is never
            // silently lost inside the dismiss window.
            const int notificationDismissedRetentionDays = 30;
            const int notificationUnreadRetentionDays = 180;
            const int hardwareRejectionRetentionDays = 30;
            const int backupJobRetentionDays = 365;

            var now = DateTime.UtcNow;
            var notificationDismissedCutoff = now.AddDays(-notificationDismissedRetentionDays);
            var notificationUnreadCutoff = now.AddDays(-notificationUnreadRetentionDays);

            try
            {
                var deleted = await _notificationRepo.DeleteNotificationsByRetentionAsync(notificationDismissedCutoff, notificationUnreadCutoff);
                report.Count("deleted", deleted);
                if (deleted > 0)
                    _logger.LogInformation("Global notifications cleanup: deleted {Count} rows (dismissed {DismissedDays}d / unread {UnreadDays}d)", deleted, notificationDismissedRetentionDays, notificationUnreadRetentionDays);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup old global notifications");
                report.Fail("GlobalNotifications cleanup", ex);
            }

            try
            {
                var deleted = await _tenantNotificationRepo.DeleteNotificationsByRetentionAsync(notificationDismissedCutoff, notificationUnreadCutoff);
                report.Count("deleted", deleted);
                if (deleted > 0)
                    _logger.LogInformation("Tenant notifications cleanup: deleted {Count} rows (dismissed {DismissedDays}d / unread {UnreadDays}d)", deleted, notificationDismissedRetentionDays, notificationUnreadRetentionDays);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup old tenant notifications");
                report.Fail("TenantNotifications cleanup", ex);
            }

            try
            {
                // Closed community rule submissions: withdrawn 30d, declined 90d (RuleSubmissionRetention);
                // pending/approved/published rows are never swept.
                var deleted = await _ruleSubmissionRepo.DeleteExpiredAsync(now);
                report.Count("deleted", deleted);
                if (deleted > 0)
                    _logger.LogInformation("Rule submissions cleanup: deleted {Count} closed rows (withdrawn {WithdrawnDays}d / declined {DeclinedDays}d)",
                        deleted, RuleSubmissionRetention.WithdrawnDays, RuleSubmissionRetention.DeclinedDays);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup closed rule submissions");
                report.Fail("RuleSubmissions cleanup", ex);
            }

            try
            {
                var deleted = await _hardwareRejectionTracker.DeleteOlderThanAsync(now.AddDays(-hardwareRejectionRetentionDays));
                report.Count("deleted", deleted);
                if (deleted > 0)
                    _logger.LogInformation("Hardware-rejection tracker cleanup: deleted {Count} rows older than {Days} days", deleted, hardwareRejectionRetentionDays);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup old hardware-rejection tracker rows");
                report.Fail("HardwareRejectionNotificationTracker cleanup", ex);
            }

            try
            {
                // Self-service delegation invitations / slot holds: all rows are terminal long before 90 days
                // (7-day invitation TTL, 24-hour release hold) — sweep them with the audit-grade retention.
                var deleted = await _delegationInvitationRepo.DeleteOlderThanAsync(now.AddDays(-90));
                report.Count("deleted", deleted);
                if (deleted > 0)
                    _logger.LogInformation("Delegation invitation cleanup: deleted {Count} rows older than 90 days", deleted);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup old delegation invitation rows");
                report.Fail("DelegationInvitations cleanup", ex);
            }

            // Audit trail: each tenant's rows follow its retention with a 180-day floor, pruned per
            // tenant by the retention fanout; this pass is the ceiling for tenant rows, while the
            // platform partition (no tenant, no retention) and the legacy rows without a recoverable
            // event time keep the floor.
            try
            {
                var floorCutoff = now.AddDays(-DataLifetimes.AuditLogFloorDays);
                var deleted =
                    await _maintenanceRepo.DeleteAuditLogsOlderThanAsync(
                        now.AddDays(-DataLifetimes.TenantRowCeilingDays), legacyCutoffUtc: floorCutoff)
                    + await _maintenanceRepo.DeleteTenantAuditLogsOlderThanAsync(
                        AutopilotMonitor.Shared.Constants.AuditGlobalTenantId, floorCutoff);
                report.Count("deleted", deleted);
                if (deleted > 0)
                    _logger.LogInformation("Audit log cleanup: deleted {Count} entries beyond the tenant ceiling or the platform/legacy floor",
                        deleted);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup old audit logs");
                report.Fail("AuditLogs cleanup", ex);
            }

            try
            {
                var cutoffDate = now.AddDays(-DataLifetimes.UsageMetricsDays).ToString("yyyy-MM-dd");
                var deleted = await _metricsRepo.DeleteUsageMetricsSnapshotsOlderThanAsync(cutoffDate);
                report.Count("deleted", deleted);
                if (deleted > 0)
                    _logger.LogInformation("Usage metrics cleanup: deleted {Count} snapshots older than {Cutoff}", deleted, cutoffDate);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup old usage metrics snapshots");
                report.Fail("UsageMetrics cleanup", ex);
            }

            try
            {
                var deleted = await _backupJobsRepo.DeleteJobsOlderThanAsync(now.AddDays(-backupJobRetentionDays));
                report.Count("deleted", deleted);
                if (deleted > 0)
                    _logger.LogInformation("Backup job cleanup: deleted {Count} records older than {Days} days", deleted, backupJobRetentionDays);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup old backup job records");
                report.Fail("BackupJobs cleanup", ex);
            }

            // Custom rules an offboarded tenant left behind: kept for a return, then deleted. They
            // never feed the community pool — the trust pages and the Terms state this period.
            try
            {
                var deleted = await _customsArchiveRepo.DeleteArchivedBeforeAsync(now.AddDays(-DataLifetimes.OffboardedCustomRulesDays));
                report.Count("deleted", deleted);
                if (deleted > 0)
                    _logger.LogInformation("Offboarding rule archive cleanup: deleted {Count} entries older than {Days} days", deleted, DataLifetimes.OffboardedCustomRulesDays);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup the offboarding rule archive");
                report.Fail("TenantOffboardingCustomsArchive cleanup", ex);
            }

            // Configuration snapshots: every write prunes its own partition by count; this pass applies
            // the age limit and catches the partitions a failed prune left behind.
            try
            {
                var deleted = await _configBackupRepo.PruneAllAsync(
                    AutopilotMonitor.Shared.Constants.ConfigBackupKeepCount, now.AddDays(-DataLifetimes.ConfigBackupDays));
                report.Count("deleted", deleted);
                if (deleted > 0)
                    _logger.LogInformation("Config backup cleanup: deleted {Count} snapshots beyond the newest {Keep} or older than {Days} days",
                        deleted, AutopilotMonitor.Shared.Constants.ConfigBackupKeepCount, DataLifetimes.ConfigBackupDays);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup old config backups");
                report.Fail("ConfigurationBackups cleanup", ex);
            }

            // Bootstrap codes: main and lookup rows are deleted 7 days after the code expired
            // (the repository logs the count). The trust pages state this period.
            try
            {
                report.Count("deleted", await _bootstrapRepo.CleanupExpiredAsync());
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup expired bootstrap codes");
                report.Fail("BootstrapSessions cleanup", ex);
            }

            // Change signals between the backend processes: read within two minutes of their write,
            // kept for a day (CacheSignalStore.RowLifetime).
            try
            {
                var deleted = await _cacheSignalStore.DeleteOlderThanAsync(now - Caching.CacheSignalStore.RowLifetime);
                report.Count("deleted", deleted);
                if (deleted > 0)
                    _logger.LogInformation("Cache signal cleanup: deleted {Count} rows older than {Hours} hours", deleted, Caching.CacheSignalStore.RowLifetime.TotalHours);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup old cache signal rows");
                report.Fail("CacheSignals cleanup", ex);
            }

            // Time-attribution daily aggregates: tenant rows follow the tenant's retention (pruned per
            // tenant by the retention fanout); this pass bounds every partition, the platform rows
            // included, at the route's needs. (SessionTimeBreakdowns needs no age sweep — breakdown
            // rows are deleted with their session via the deletion-manifest cascade / offboarding wipe.)
            try
            {
                var deleted = await _metricsRepo.DeleteTimeAttributionAggregatesOlderThanAsync(now.AddDays(-DataLifetimes.TimeAttributionDays));
                report.Count("deleted", deleted);
                if (deleted > 0)
                    _logger.LogInformation("Time-attribution aggregate cleanup: deleted {Count} rows older than {Days} days", deleted, DataLifetimes.TimeAttributionDays);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup old time-attribution aggregates");
                report.Fail("TimeAttributionAggregates cleanup", ex);
            }

            // Device-journey (FTR) daily aggregates: tenant rows follow the tenant's retention (pruned
            // per tenant by the retention fanout); this pass is the ceiling for tenant rows and the
            // lifetime of the platform rows. (DeviceHistories needs no age sweep — chain refs of
            // deleted sessions are pruned tombstone-driven by SweepDeviceJourneysAsync and the rows
            // die with tenant offboarding.)
            try
            {
                var deleted = await _metricsRepo.DeleteDeviceJourneyAggregatesOlderThanAsync(now.AddDays(-DataLifetimes.GlobalDeviceJourneyDays));
                report.Count("deleted", deleted);
                if (deleted > 0)
                    _logger.LogInformation("Device-journey aggregate cleanup: deleted {Count} rows older than {Days} days", deleted, DataLifetimes.GlobalDeviceJourneyDays);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup old device-journey aggregates");
                report.Fail("DeviceJourneyAggregates cleanup", ex);
            }

            // Finished peer benchmark months: a tenant's own rows follow its retention (pruned per tenant
            // by the retention fanout); this pass bounds every row by the month's end, the other
            // organizations' rows and the month markers included.
            try
            {
                var deleted = await _peerBenchmarkRepo.DeleteMonthsEndedBeforeAsync(
                    now.AddDays(-DataLifetimes.PeerBenchmarkHistoryDays), CancellationToken.None);
                report.Count("deleted", deleted);
                if (deleted > 0)
                    _logger.LogInformation("Peer benchmark month cleanup: deleted {Count} rows of months that ended more than {Days} days ago", deleted, DataLifetimes.PeerBenchmarkHistoryDays);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup old peer benchmark months");
                report.Fail("PeerBenchmarkHistory cleanup", ex);
            }

            // Verdict-calibration daily aggregates (regenerable; the radar needs 35d, the matrix
            // serves up to the lifetime).
            try
            {
                var deleted = await _metricsRepo.DeleteVerdictCalibrationAggregatesOlderThanAsync(now.AddDays(-DataLifetimes.VerdictCalibrationDays));
                report.Count("deleted", deleted);
                if (deleted > 0)
                    _logger.LogInformation("Verdict-calibration aggregate cleanup: deleted {Count} rows older than {Days} days", deleted, DataLifetimes.VerdictCalibrationDays);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup old verdict-calibration aggregates");
                report.Fail("VerdictCalibrationAggregates cleanup", ex);
            }
        }
    }
}

