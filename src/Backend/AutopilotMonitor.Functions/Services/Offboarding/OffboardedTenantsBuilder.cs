using System.Text.Json;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Offboarding;

namespace AutopilotMonitor.Functions.Services.Offboarding
{
    /// <summary>
    /// What the offboarding trail says about the tenants that left: reads back the counts
    /// <see cref="TenantOffboardingHandler"/> writes into <see cref="OffboardingHistoryEntry.DeletedRowCountsJson"/>.
    /// </summary>
    internal static class OffboardedTenantsBuilder
    {
        /// <summary>
        /// Tables whose rows prove an enrollment. Tombstones alone do not: they expire after 7 days, so a tenant
        /// whose sessions had aged out before it left has none. The daily usage rows and the lifetime counter exist
        /// only for a tenant with sessions and outlast them.
        /// </summary>
        private static readonly string[] EnrollmentEvidence =
        {
            Constants.TableNames.SessionTombstones,
            Constants.TableNames.UsageMetrics,
            Constants.TableNames.PlatformStats,
        };

        internal static GetOffboardedTenantsResponse Build(IEnumerable<OffboardingHistoryEntry> history) => new()
        {
            // Not completed = still running, failed, or a start that never got its marker: the tenant is still there.
            Offboardings = history
                .Where(h => h.Status == "Completed")
                .OrderBy(h => h.OffboardedAt)
                .Select(ToItem)
                .ToList(),
        };

        private static OffboardedTenantItem ToItem(OffboardingHistoryEntry entry)
        {
            var deleted = string.IsNullOrEmpty(entry.DeletedRowCountsJson)
                ? new Dictionary<string, int>()
                : JsonSerializer.Deserialize<Dictionary<string, int>>(entry.DeletedRowCountsJson)!;
            // Every deleted session leaves a tombstone, so the wipe counts them all; the queued count misses the
            // sessions an interrupted first pass had queued already.
            var sessions = Math.Max(
                deleted.GetValueOrDefault(Constants.TableNames.SessionTombstones), entry.CascadeSessionsEnqueued ?? 0);

            return new OffboardedTenantItem
            {
                TenantId = entry.TenantId,
                DomainName = entry.DomainName,
                OffboardedAt = entry.OffboardedAt,
                Sessions = sessions,
                Enrolled = sessions > 0 || EnrollmentEvidence.Any(table => deleted.GetValueOrDefault(table) > 0),
            };
        }
    }
}
