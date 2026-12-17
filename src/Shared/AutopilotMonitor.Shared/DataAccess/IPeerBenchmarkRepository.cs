using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Shared.DataAccess
{
    /// <summary>
    /// Storage of the peer benchmark: the reads of the daily computation, its two current-state tables,
    /// <c>PeerBenchmarkTenantStats</c> and <c>PeerBenchmarkResults</c>, and the finished months in
    /// <c>PeerBenchmarkHistory</c>. Every method throws when storage fails: a partial read must never
    /// pass for "no data".
    /// </summary>
    public interface IPeerBenchmarkRepository
    {
        /// <summary>The sessions of every tenant with an enrollment that started at or after <paramref name="sinceUtc"/>, with the columns the computation reads.</summary>
        Task<List<SessionSummary>> GetSessionsSinceAsync(DateTime sinceUtc, CancellationToken cancellationToken);

        /// <summary>The tenant's time-attribution breakdowns computed at or after <paramref name="sinceUtc"/>.</summary>
        Task<List<SessionTimeBreakdown>> GetTimeBreakdownsSinceAsync(string tenantId, DateTime sinceUtc, CancellationToken cancellationToken);

        /// <summary>The tenant's app installs that started at or after <paramref name="sinceUtc"/>.</summary>
        Task<List<AppInstallSummary>> GetAppInstallsSinceAsync(string tenantId, DateTime sinceUtc, CancellationToken cancellationToken);

        /// <summary>The tenants whose configuration carries <c>PeerBenchmarkExcluded</c>, read from the store on every call.</summary>
        Task<HashSet<string>> GetExcludedTenantIdsAsync(CancellationToken cancellationToken);

        /// <summary>The tenants whose configuration carries <c>PeerBenchmarkViewOnly</c>, read from the store on every call.</summary>
        Task<HashSet<string>> GetViewOnlyTenantIdsAsync(CancellationToken cancellationToken);

        /// <summary>Replaces the tenant's stats partition with <paramref name="stats"/>.</summary>
        Task SaveTenantStatsAsync(PeerBenchmarkTenantStats stats, CancellationToken cancellationToken);

        Task<List<PeerBenchmarkTenantStats>> GetAllTenantStatsAsync(CancellationToken cancellationToken);

        /// <summary>Replaces the tenant's result partition with <paramref name="result"/>.</summary>
        Task SaveResultAsync(PeerBenchmarkTenantResult result, CancellationToken cancellationToken);

        /// <summary>The tenant's comparison; null before its first computation.</summary>
        Task<PeerBenchmarkTenantResult?> GetResultAsync(string tenantId, CancellationToken cancellationToken);

        /// <summary>Tenants that hold rows in either table.</summary>
        Task<HashSet<string>> GetStoredTenantIdsAsync(CancellationToken cancellationToken);

        /// <summary>Deletes the tenant's rows in both tables.</summary>
        Task DeleteTenantAsync(string tenantId, CancellationToken cancellationToken);

        // ── Finished months (PeerBenchmarkHistory) ──

        /// <summary>The months ("yyyy-MM", UTC) whose marker says they are finished.</summary>
        Task<HashSet<string>> GetFinishedMonthsAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Replaces the tenant's rows of the month that ends at <paramref name="monthEndUtc"/> with
        /// <paramref name="points"/> in one transaction; an empty list removes them.
        /// </summary>
        Task SaveMonthAsync(string tenantId, DateTime monthEndUtc, IReadOnlyList<PeerBenchmarkMonthPoint> points, CancellationToken cancellationToken);

        /// <summary>Marks the month finished; written only after every organization of the month was saved.</summary>
        Task SaveMonthMarkerAsync(PeerBenchmarkMonthMarker marker, CancellationToken cancellationToken);

        /// <summary>
        /// The tenant's finished months, one point per month and group with a row of the other organizations;
        /// the own side is empty where its row is missing.
        /// </summary>
        Task<List<PeerBenchmarkMonthPoint>> GetMonthsAsync(string tenantId, CancellationToken cancellationToken);

        /// <summary>Deletes the tenant's partition of finished months; returns the rows deleted.</summary>
        Task<int> DeleteMonthsAsync(string tenantId, CancellationToken cancellationToken);

        /// <summary>Deletes the tenant's own rows of months that ended before <paramref name="cutoffUtc"/>; returns the rows deleted.</summary>
        Task<int> DeleteOwnMonthsEndedBeforeAsync(string tenantId, DateTime cutoffUtc, CancellationToken cancellationToken);

        /// <summary>
        /// Deletes every row (each tenant's own and others rows and the markers) of months that ended before
        /// <paramref name="cutoffUtc"/>; returns the rows deleted.
        /// </summary>
        Task<int> DeleteMonthsEndedBeforeAsync(DateTime cutoffUtc, CancellationToken cancellationToken);
    }
}
