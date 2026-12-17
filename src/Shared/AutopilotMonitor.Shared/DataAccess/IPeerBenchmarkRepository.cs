using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Shared.DataAccess
{
    /// <summary>
    /// Storage of the peer benchmark: the reads of the daily computation and its two tables,
    /// <c>PeerBenchmarkTenantStats</c> and <c>PeerBenchmarkResults</c>. Every method throws when
    /// storage fails: a partial read must never pass for "no data".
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
    }
}
