using System.Diagnostics;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Services;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services
{
    /// <summary>What one computation of the peer benchmark did, for its ops event.</summary>
    public sealed record PeerBenchmarkRunSummary(
        int Organizations, int Groups, int Compared, int NotCompared, int Excluded, int ViewOnly, int Removed, int Failed, long DurationMs);

    /// <summary>
    /// The maintenance task <c>peerBenchmark</c> (<see cref="PeerBenchmarkCalculator"/>). Step A computes every
    /// organization's own figures per group from its sessions of the longest window and replaces its rows in
    /// <c>PeerBenchmarkTenantStats</c>; step B reads only those rows and replaces each organization's comparison in
    /// <c>PeerBenchmarkResults</c>.
    /// <para>
    /// A tenant with <see cref="TenantConfiguration.PeerBenchmarkExcluded"/> is skipped in both steps and its rows
    /// are deleted, as are the rows of a tenant without a session in the window. A tenant with
    /// <see cref="TenantConfiguration.PeerBenchmarkViewOnly"/> (and not excluded) gets its figures under view-only
    /// rules and its comparison, and counts for no other organization. The exclusion list, the view-only list
    /// and the sessions are read before anything is written, and a failed read fails the task: an excluded or
    /// view-only tenant must never be compared for others because its flag could not be read. A tenant whose
    /// own figures fail keeps its previous ones for step B and makes the task partial.
    /// </para>
    /// </summary>
    public class PeerBenchmarkMaintenance
    {
        /// <summary>Organizations whose own figures are computed at the same time (three reads each).</summary>
        internal const int Concurrency = 8;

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

        private sealed record TenantOutcome(string TenantId, Exception? Error);

        public async Task RunAsync(MaintenanceTaskReporter report, string triggeredBy, CancellationToken stopping)
        {
            var stopwatch = Stopwatch.StartNew();
            var nowUtc = _time.GetUtcNow().UtcDateTime;
            var sinceUtc = nowUtc.AddDays(-PeerBenchmarkRules.LongWindowDays);

            var excluded = await _repo.GetExcludedTenantIdsAsync(stopping);
            var viewOnly = await _repo.GetViewOnlyTenantIdsAsync(stopping);
            var sessionsByTenant = (await _repo.GetSessionsSinceAsync(sinceUtc, stopping))
                .Where(s => !excluded.Contains(s.TenantId))
                .GroupBy(s => s.TenantId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            // Step A: each organization's own figures.
            var outcomes = await BoundedFanOut.RunAsync(sessionsByTenant.Keys, Concurrency, async (tenantId, ct) =>
            {
                try
                {
                    var breakdowns = await _repo.GetTimeBreakdownsSinceAsync(tenantId, sinceUtc, ct);
                    var apps = await _repo.GetAppInstallsSinceAsync(tenantId, sinceUtc, ct);
                    var histories = await _metricsRepo.GetDeviceHistoriesByTenantAsync(tenantId);
                    var stats = PeerBenchmarkCalculator.ComputeTenantStats(
                        tenantId, sessionsByTenant[tenantId], breakdowns, apps, histories, nowUtc, viewOnly.Contains(tenantId));
                    await _repo.SaveTenantStatsAsync(stats, ct);
                    return new List<TenantOutcome> { new(tenantId, null) };
                }
                catch (Exception ex) when (!stopping.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Peer benchmark: own figures of tenant {TenantId} not computed; its previous ones stay", tenantId);
                    return new List<TenantOutcome> { new(tenantId, ex) };
                }
            }, stopping);

            var failed = 0;
            foreach (var outcome in outcomes.Where(o => o.Error != null))
            {
                failed++;
                report.Fail($"tenant {outcome.TenantId}", outcome.Error);
            }

            // Rows of excluded tenants and of tenants without a session in the window go before step B reads.
            var removed = 0;
            // An excluded tenant whose rows stay behind still takes no part: step B gets the exclusion list.
            foreach (var tenantId in (await _repo.GetStoredTenantIdsAsync(stopping)).Where(t => !sessionsByTenant.ContainsKey(t)))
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

            var summary = new PeerBenchmarkRunSummary(
                Organizations: results.Count,
                Groups: results.Sum(r => r.Groups.Count + r.NotCompared.Count),
                Compared: results.Sum(r => r.Groups.Count),
                NotCompared: results.Sum(r => r.NotCompared.Count),
                Excluded: excluded.Count,
                ViewOnly: results.Count(r => r.ViewOnly),
                Removed: removed,
                Failed: failed,
                DurationMs: stopwatch.ElapsedMilliseconds);

            report.Count("organizations", summary.Organizations);
            report.Count("compared", summary.Compared);
            report.Count("not compared", summary.NotCompared);
            report.Count("excluded", summary.Excluded);
            report.Count("view only", summary.ViewOnly);
            report.Count("removed", summary.Removed);
            await _opsEvents.RecordPeerBenchmarkCompletedAsync(summary, triggeredBy);
        }
    }
}
