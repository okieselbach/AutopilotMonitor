using System.Diagnostics;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Services;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services
{
    /// <summary>
    /// What one computation of the peer benchmark did, for its ops event. The month figures: months marked finished,
    /// months that stay open for the next run, rows written for the months, and rows of excluded tenants' months deleted.
    /// </summary>
    public sealed record PeerBenchmarkRunSummary(
        int Organizations, int Groups, int Compared, int NotCompared, int Excluded, int ViewOnly, int Removed, int Failed,
        int MonthsFinalized, int MonthsOpen, int MonthRows, int HistoryRemoved, long DurationMs);

    /// <summary>
    /// The maintenance task <c>peerBenchmark</c> (<see cref="PeerBenchmarkCalculator"/>). Step A computes every
    /// organization's own figures per group from its sessions of the longest window and replaces its rows in
    /// <c>PeerBenchmarkTenantStats</c>; step B reads only those rows and replaces each organization's comparison in
    /// <c>PeerBenchmarkResults</c>. Then every finished month without its marker in <c>PeerBenchmarkHistory</c> is
    /// computed as of its end, oldest first, from the same reads.
    /// <para>
    /// A tenant with <see cref="TenantConfiguration.PeerBenchmarkExcluded"/> is skipped in both steps and in the
    /// months, and its rows are deleted, its months included; the rows of a tenant without a session in the window
    /// are deleted too, its months stay. A tenant with <see cref="TenantConfiguration.PeerBenchmarkViewOnly"/> (and
    /// not excluded) gets its figures under view-only rules and its comparison, and counts for no other organization.
    /// The exclusion list, the view-only list, the finished months and the sessions are read before anything is
    /// written, and a failed read fails the task: an excluded or view-only tenant must never be compared for others
    /// because its flag could not be read. A tenant whose own figures fail keeps its previous ones for step B and
    /// makes the task partial.
    /// </para>
    /// <para>
    /// A month is marked finished only after every organization of it was computed and written; otherwise the next
    /// run computes it again and replaces its rows. A finished month is never computed again, also not when a tenant
    /// is excluded later: its rows hold only figures of at least 10 other organizations.
    /// </para>
    /// </summary>
    public class PeerBenchmarkMaintenance
    {
        /// <summary>Organizations whose own figures are computed at the same time (three reads each).</summary>
        internal const int Concurrency = 8;

        /// <summary>
        /// A month's group is computed only when its window starts within this many days before now. Retention deletes
        /// sessions by their start, after 90 days by default; the margin keeps a late month off the edge the next
        /// retention run cuts. Tenants that keep less contribute what they still have, as in the live comparison.
        /// </summary>
        internal const int MonthCoverageDays = 88;

        private readonly IPeerBenchmarkRepository _repo;
        private readonly IMetricsRepository _metricsRepo;
        private readonly OpsEventService _opsEvents;
        private readonly ILogger<PeerBenchmarkMaintenance> _logger;
        private readonly TimeProvider _time;

        public PeerBenchmarkMaintenance(
            IPeerBenchmarkRepository repo,
            IMetricsRepository metricsRepo,
            OpsEventService opsEvents,
            ILogger<PeerBenchmarkMaintenance> logger)
            : this(repo, metricsRepo, opsEvents, logger, TimeProvider.System)
        {
        }

        internal PeerBenchmarkMaintenance(
            IPeerBenchmarkRepository repo,
            IMetricsRepository metricsRepo,
            OpsEventService opsEvents,
            ILogger<PeerBenchmarkMaintenance> logger,
            TimeProvider time)
        {
            _repo = repo;
            _metricsRepo = metricsRepo;
            _opsEvents = opsEvents;
            _logger = logger;
            _time = time;
        }

        /// <summary>
        /// One tenant's part of the run: <paramref name="MonthStats"/> holds its figures as of each open month's end,
        /// in the order of the months, or null when its reads failed.
        /// </summary>
        private sealed record TenantOutcome(string TenantId, List<PeerBenchmarkTenantStats>? MonthStats, Exception? Error);

        public async Task RunAsync(MaintenanceTaskReporter report, string triggeredBy, CancellationToken stopping)
        {
            var stopwatch = Stopwatch.StartNew();
            var nowUtc = _time.GetUtcNow().UtcDateTime;
            var sinceUtc = nowUtc.AddDays(-PeerBenchmarkRules.LongWindowDays);
            var coverageStartUtc = nowUtc.AddDays(-MonthCoverageDays);

            var excluded = await _repo.GetExcludedTenantIdsAsync(stopping);
            var viewOnly = await _repo.GetViewOnlyTenantIdsAsync(stopping);
            var monthEnds = OpenMonthEnds(nowUtc, coverageStartUtc, await _repo.GetFinishedMonthsAsync(stopping));
            // One read for the live run and every open month: from the earliest window a month can still use.
            var readSinceUtc = monthEnds.Select(end => MonthReadStart(end, coverageStartUtc)).Append(sinceUtc).Min();
            var sessionsByTenant = (await _repo.GetSessionsSinceAsync(readSinceUtc, stopping))
                .Where(s => !excluded.Contains(s.TenantId))
                .GroupBy(s => s.TenantId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            var liveTenants = new HashSet<string>(
                sessionsByTenant.Where(t => t.Value.Any(s => s.StartedAt >= sinceUtc)).Select(t => t.Key),
                StringComparer.OrdinalIgnoreCase);

            // Step A: each organization's own figures, now and as of each open month's end.
            var failed = 0;
            var outcomes = await BoundedFanOut.RunAsync(sessionsByTenant.Keys, Concurrency, async (tenantId, ct) =>
            {
                var sessions = sessionsByTenant[tenantId];
                var tenantViewOnly = viewOnly.Contains(tenantId);
                List<SessionTimeBreakdown> breakdowns;
                List<DeviceHistory> histories;
                List<PeerBenchmarkTenantStats> monthStats;
                try
                {
                    breakdowns = await _repo.GetTimeBreakdownsSinceAsync(tenantId, readSinceUtc, ct);
                    histories = await _metricsRepo.GetDeviceHistoriesByTenantAsync(tenantId);
                    // A month stores no details, so its figures need no app installs.
                    monthStats = monthEnds.Select(end => PeerBenchmarkCalculator.ComputeTenantStats(
                        tenantId, sessions, breakdowns, Array.Empty<AppInstallSummary>(), histories, end, tenantViewOnly)).ToList();
                }
                catch (Exception ex) when (!stopping.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Peer benchmark: figures of tenant {TenantId} not computed; its previous ones stay and its months stay open", tenantId);
                    return new List<TenantOutcome> { new(tenantId, null, ex) };
                }

                if (!liveTenants.Contains(tenantId))
                    return new List<TenantOutcome> { new(tenantId, monthStats, null) };
                try
                {
                    var apps = await _repo.GetAppInstallsSinceAsync(tenantId, sinceUtc, ct);
                    var stats = PeerBenchmarkCalculator.ComputeTenantStats(tenantId, sessions, breakdowns, apps, histories, nowUtc, tenantViewOnly);
                    await _repo.SaveTenantStatsAsync(stats, ct);
                    return new List<TenantOutcome> { new(tenantId, monthStats, null) };
                }
                catch (Exception ex) when (!stopping.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Peer benchmark: own figures of tenant {TenantId} not computed; its previous ones stay", tenantId);
                    return new List<TenantOutcome> { new(tenantId, monthStats, ex) };
                }
            }, stopping);

            foreach (var outcome in outcomes.Where(o => o.Error != null))
            {
                failed++;
                report.Fail($"tenant {outcome.TenantId}", outcome.Error);
            }

            // Rows of excluded tenants and of tenants without a session in the window go before step B reads.
            var removed = 0;
            // An excluded tenant whose rows stay behind still takes no part: step B gets the exclusion list.
            foreach (var tenantId in (await _repo.GetStoredTenantIdsAsync(stopping)).Where(t => !liveTenants.Contains(t)))
            {
                try
                {
                    await _repo.DeleteTenantAsync(tenantId, stopping);
                    removed++;
                }
                catch (Exception ex) when (!stopping.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Peer benchmark: rows of tenant {TenantId} not removed", tenantId);
                    report.Fail($"removal {tenantId}", ex);
                    failed++;
                }
            }

            // An excluded tenant keeps no month either; a tenant that only paused keeps its months.
            var historyRemoved = 0;
            foreach (var tenantId in excluded)
            {
                try
                {
                    historyRemoved += await _repo.DeleteMonthsAsync(tenantId, stopping);
                }
                catch (Exception ex) when (!stopping.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Peer benchmark: months of excluded tenant {TenantId} not removed", tenantId);
                    report.Fail($"months of {tenantId}", ex);
                    failed++;
                }
            }

            // Step B: the comparisons, from the stored figures only.
            var results = PeerBenchmarkCalculator.ComputeResults(await _repo.GetAllTenantStatsAsync(stopping), excluded, viewOnly, nowUtc);
            foreach (var result in results)
            {
                try
                {
                    await _repo.SaveResultAsync(result, stopping);
                }
                catch (Exception ex) when (!stopping.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Peer benchmark: comparison of tenant {TenantId} not written", result.TenantId);
                    report.Fail($"comparison {result.TenantId}", ex);
                    failed++;
                }
            }

            // The finished months, oldest first.
            var monthsFinalized = 0;
            var monthsOpen = 0;
            var monthRows = 0;
            for (var i = 0; i < monthEnds.Count; i++)
            {
                var monthEndUtc = monthEnds[i];
                var month = PeerBenchmarkMonths.KeyOfMonthEndingAt(monthEndUtc);
                var readStartUtc = MonthReadStart(monthEndUtc, coverageStartUtc);

                // An organization whose figures are missing would be missing from every other one's typical values.
                var missing = outcomes.Count(o => o.MonthStats == null
                    && sessionsByTenant[o.TenantId].Any(s => s.StartedAt >= readStartUtc && s.StartedAt < monthEndUtc));
                if (missing > 0)
                {
                    _logger.LogWarning("Peer benchmark: month {Month} stays open, the figures of {Missing} organizations are missing", month, missing);
                    monthsOpen++;
                    continue;
                }

                var monthStats = outcomes.Where(o => o.MonthStats != null).Select(o => o.MonthStats![i]).Where(s => s.Groups.Count > 0).ToList();
                var pointsByTenant = PeerBenchmarkCalculator
                    .ComputeMonthPoints(monthStats, excluded, viewOnly, monthEndUtc, coverageStartUtc, nowUtc)
                    .GroupBy(p => p.TenantId, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

                var written = true;
                var othersRows = 0;
                var ownRows = 0;
                // Every organization of the month, also one without a point: an empty list removes an earlier attempt's rows.
                foreach (var stats in monthStats)
                {
                    var points = pointsByTenant.TryGetValue(stats.TenantId, out var list) ? list : new List<PeerBenchmarkMonthPoint>();
                    try
                    {
                        await _repo.SaveMonthAsync(stats.TenantId, monthEndUtc, points, stopping);
                        othersRows += points.Count;
                        ownRows += points.Count(p => p.OwnSucceeded != null);
                    }
                    catch (Exception ex) when (!stopping.IsCancellationRequested)
                    {
                        _logger.LogWarning(ex, "Peer benchmark: month {Month} of tenant {TenantId} not written; the month stays open", month, stats.TenantId);
                        report.Fail($"month {month} of {stats.TenantId}", ex);
                        failed++;
                        written = false;
                    }
                }
                monthRows += othersRows + ownRows;

                if (!written)
                {
                    monthsOpen++;
                    continue;
                }
                try
                {
                    await _repo.SaveMonthMarkerAsync(new PeerBenchmarkMonthMarker
                    {
                        MonthEndUtc = monthEndUtc,
                        ComputedAtUtc = nowUtc,
                        Organizations = monthStats.Count,
                        Groups = PeerBenchmarkCalculator.CoveredGroups(monthEndUtc, coverageStartUtc),
                        OthersRows = othersRows,
                        OwnRows = ownRows,
                    }, stopping);
                    monthsFinalized++;
                }
                catch (Exception ex) when (!stopping.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Peer benchmark: marker of month {Month} not written; the month stays open", month);
                    report.Fail($"marker {month}", ex);
                    failed++;
                    monthsOpen++;
                }
            }

            var summary = new PeerBenchmarkRunSummary(
                Organizations: results.Count,
                Groups: results.Sum(r => r.Groups.Count + r.NotCompared.Count),
                Compared: results.Sum(r => r.Groups.Count),
                NotCompared: results.Sum(r => r.NotCompared.Count),
                Excluded: excluded.Count,
                ViewOnly: results.Count(r => r.ViewOnly),
                Removed: removed,
                Failed: failed,
                MonthsFinalized: monthsFinalized,
                MonthsOpen: monthsOpen,
                MonthRows: monthRows,
                HistoryRemoved: historyRemoved,
                DurationMs: stopwatch.ElapsedMilliseconds);

            report.Count("organizations", summary.Organizations);
            report.Count("compared", summary.Compared);
            report.Count("not compared", summary.NotCompared);
            report.Count("excluded", summary.Excluded);
            report.Count("view only", summary.ViewOnly);
            report.Count("removed", summary.Removed);
            report.Count("months finalized", summary.MonthsFinalized);
            if (summary.MonthsOpen > 0)
                report.Count("months open", summary.MonthsOpen);
            await _opsEvents.RecordPeerBenchmarkCompletedAsync(summary, triggeredBy);
        }

        /// <summary>
        /// The ends of the finished months without a marker that hold at least one group, oldest first. Only a month
        /// whose shortest window lies after <paramref name="coverageStartUtc"/> can hold one; an older month without
        /// a marker stays without one.
        /// </summary>
        internal static List<DateTime> OpenMonthEnds(DateTime nowUtc, DateTime coverageStartUtc, IReadOnlySet<string> finishedMonths)
        {
            var monthEnds = new List<DateTime>();
            for (var end = PeerBenchmarkMonths.EndOfMonthOf(coverageStartUtc); end <= nowUtc; end = end.AddMonths(1))
            {
                if (finishedMonths.Contains(PeerBenchmarkMonths.KeyOfMonthEndingAt(end))) continue;
                if (PeerBenchmarkCalculator.CoveredGroups(end, coverageStartUtc).Count == 0) continue;
                monthEnds.Add(end);
            }
            return monthEnds;
        }

        /// <summary>The earliest session a month can use: its longest window, cut where coverage starts.</summary>
        private static DateTime MonthReadStart(DateTime monthEndUtc, DateTime coverageStartUtc)
        {
            var windowStart = monthEndUtc.AddDays(-PeerBenchmarkRules.LongWindowDays);
            return windowStart > coverageStartUtc ? windowStart : coverageStartUtc;
        }
    }
}
