using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Pagination;

namespace AutopilotMonitor.Shared.DataAccess
{
    /// <summary>
    /// Storage for <see cref="SessionAnnotation"/> rows. Backed by the dedicated
    /// <c>SessionAnnotations</c> table (PK = tenantId, RK = <c>{sessionId}_{lane}</c>).
    /// Rows are wiped on tenant offboarding and cascade-deleted with their session;
    /// the table is in the critical-backup set because annotations are hand-labeled data.
    /// </summary>
    public interface ISessionAnnotationRepository
    {
        /// <summary>Returns the annotation for one session + lane, or null.</summary>
        Task<SessionAnnotation?> GetAsync(string tenantId, string sessionId, string lane);

        /// <summary>Returns all lanes present for one session (0–3 rows).</summary>
        Task<List<SessionAnnotation>> GetForSessionAsync(string tenantId, string sessionId);

        /// <summary>Creates or replaces the row for the annotation's session + lane.</summary>
        Task UpsertAsync(SessionAnnotation annotation);

        /// <summary>Deletes the row for one session + lane. Missing row is a no-op.</summary>
        Task DeleteAsync(string tenantId, string sessionId, string lane);

        /// <summary>
        /// Global evaluation query (cross-tenant filtered table scan; annotation volume is
        /// human-entered and small). All filters optional. <paramref name="ruleId"/> is
        /// matched client-side against <see cref="SessionAnnotation.RuleIds"/> and
        /// <paramref name="query"/> is a case-insensitive substring match on the note and
        /// the verdict (Table Storage has no <c>contains</c>), so this method fills the page
        /// from as many store pages as it takes until <paramref name="pageSize"/> matches
        /// accumulate, the scan is exhausted or the per-call budget ends it
        /// (<see cref="RawPage{T}.Partial"/>) — a filtered-out row never consumes page budget.
        /// </summary>
        /// <returns>The page items plus the scan cursor for the next page (null when done).</returns>
        /// <param name="excludeGlobalAdminLane">
        /// True for callers without global scope: adds a server-side <c>Lane ne 'globaladmin'</c>
        /// clause so the platform-internal lane never consumes page budget (and an explicit
        /// <paramref name="lane"/>=globaladmin filter simply yields an empty page).
        /// </param>
        /// <param name="hiddenTenantIds">Tenants whose rows the scan skips while it fills the page
        /// (detection-improvement opt-out on a platform-scope read); empty skips none.</param>
        Task<RawPage<SessionAnnotation>> QueryPageAsync(
            string? tenantId,
            string? lane,
            string? verdict,
            string? ruleId,
            string? query,
            DateTime? dateFrom,
            DateTime? dateTo,
            int pageSize,
            string? continuation,
            IReadOnlyCollection<string> hiddenTenantIds,
            bool excludeGlobalAdminLane = false);
    }
}
