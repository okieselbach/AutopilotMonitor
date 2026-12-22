using System.Runtime.CompilerServices;
using System.Threading;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Pagination;
using AutopilotMonitor.Functions.Services;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.DataAccess.TableStorage
{
    /// <summary>
    /// Table Storage implementation of IMaintenanceRepository.
    /// Delegates to existing TableStorageService for backwards compatibility.
    /// </summary>
    public class TableMaintenanceRepository : IMaintenanceRepository
    {
        private readonly TableStorageService _storage;

        public TableMaintenanceRepository(TableStorageService storage)
        {
            _storage = storage;
        }

        public Task<bool> LogAuditEntryAsync(string tenantId, string action, string entityType,
            string entityId, string performedBy, Dictionary<string, string>? details = null)
            => _storage.LogAuditEntryAsync(tenantId, action, entityType, entityId, performedBy, details);

        public Task<List<AuditLogEntry>> GetAuditLogsAsync(string tenantId, DateTime? dateFrom = null, DateTime? dateTo = null,
            AuditLogQueryFilters? filters = null)
            => _storage.GetAuditLogsAsync(tenantId, dateFrom, dateTo, filters);

        public Task<List<AuditLogEntry>> GetAllAuditLogsAsync(DateTime? dateFrom = null, DateTime? dateTo = null,
            AuditLogQueryFilters? filters = null)
            => _storage.GetAllAuditLogsAsync(dateFrom, dateTo, filters);

        public Task<RawPage<AuditLogEntry>> GetAuditLogsPageAsync(
            string tenantId, DateTime? dateFrom, DateTime? dateTo, int pageSize, string? continuation,
            bool excludeDeletions = false, AuditLogQueryFilters? filters = null)
            => _storage.GetAuditLogsPageAsync(tenantId, dateFrom, dateTo, pageSize, continuation, excludeDeletions, filters);

        public Task<RawPage<AuditLogEntry>> GetAllAuditLogsPageAsync(
            DateTime? dateFrom, DateTime? dateTo, int pageSize, string? continuation,
            bool excludeDeletions = false, AuditLogQueryFilters? filters = null)
            => _storage.GetAllAuditLogsPageAsync(dateFrom, dateTo, pageSize, continuation, excludeDeletions, filters);

        public Task<int> DeleteAuditLogsOlderThanAsync(DateTime cutoffUtc, DateTime legacyCutoffUtc)
            => _storage.DeleteAuditLogsOlderThanAsync(cutoffUtc, legacyCutoffUtc);

        public Task<int> DeleteTenantAuditLogsOlderThanAsync(string tenantId, DateTime cutoffUtc)
            => _storage.DeleteTenantAuditLogsOlderThanAsync(tenantId, cutoffUtc);

        public Task<List<SessionSummary>> GetSessionsOlderThanAsync(string tenantId, DateTime cutoffDate, int maxResults = int.MaxValue, bool excludeInFlightDeletions = false)
            => _storage.GetSessionsOlderThanAsync(tenantId, cutoffDate, maxResults, excludeInFlightDeletions);

        public Task<List<SessionSummary>> GetSessionsByDateRangeAsync(DateTime startDate, DateTime endDate, string? tenantId = null, CancellationToken cancellationToken = default)
            => _storage.GetSessionsByDateRangeAsync(startDate, endDate, tenantId, cancellationToken);

        public Task<List<SessionSummary>> GetSessionsByDateRangeForMaintenanceAsync(DateTime startDate, DateTime endDate, string? tenantId = null)
            => _storage.GetSessionsByDateRangeForMaintenanceAsync(startDate, endDate, tenantId);

        public Task<List<SessionSummary>> GetUsageWindowSessionsAsync(DateTime startDate, DateTime endDate, string? tenantId = null)
            => _storage.GetUsageWindowSessionsAsync(startDate, endDate, tenantId);

        public Task<List<SessionSummary>> GetMaintenanceWindowSessionsAsync(DateTime startDate, DateTime endDate)
            => _storage.GetMaintenanceWindowSessionsAsync(startDate, endDate);

        public Task<List<SessionSummary>> GetGeoWindowSessionsAsync(DateTime startDate, DateTime endDate, string? tenantId = null, CancellationToken cancellationToken = default)
            => _storage.GetGeoWindowSessionsAsync(startDate, endDate, tenantId, cancellationToken);

        public Task<List<SessionSummary>> GetStalledSessionsAsync(string tenantId, DateTime cutoffTime)
            => _storage.GetStalledSessionsAsync(tenantId, cutoffTime);

        public Task<List<SessionSummary>> GetAgentSilentSessionsAsync(string tenantId, DateTime silenceCutoff, DateTime hardCutoff)
            => _storage.GetAgentSilentSessionsAsync(tenantId, silenceCutoff, hardCutoff);

        public Task<List<SessionSummary>> GetLegacyTimeoutFailedSessionsAsync(string tenantId, int maxResults)
            => _storage.GetLegacyTimeoutFailedSessionsAsync(tenantId, maxResults);

        public Task<List<SessionSummary>> GetSelfDeployingSilentSessionsAsync(string tenantId, int maxResults)
            => _storage.GetSelfDeployingSilentSessionsAsync(tenantId, maxResults);

        public Task<List<SessionSummary>> GetSessionsLeanAsync(string tenantId)
            => _storage.GetSessionsLeanAsync(tenantId);

        public Task<List<string>> GetAllTenantIdsAsync()
            => _storage.GetAllTenantIdsAsync();

        public Task<int> DeleteSessionRuleResultsAsync(string tenantId, string sessionId)
            => _storage.DeleteSessionRuleResultsAsync(tenantId, sessionId);

        public Task<(int Indexed, int Failed)> BackfillSessionIndexAsync()
            => _storage.BackfillSessionIndexAsync();

        public Task<bool> IsSessionIndexEmptyAsync()
            => _storage.IsSessionIndexEmptyAsync();

        public Task<HashSet<(string TenantId, string SessionId)>> GetSessionKeysAsync(CancellationToken ct = default)
            => _storage.GetSessionKeysAsync(ct);

        public Task<IReadOnlyList<OrphanSessionHandle>> GetEventSessionIndexHandlesAsync(CancellationToken ct = default)
            => _storage.GetEventSessionIndexHandlesAsync(ct);

        public Task<OrphanSessionHandle?> GetEventSessionIndexHandleAsync(string tenantId, string sessionId, CancellationToken ct = default)
            => _storage.GetEventSessionIndexHandleAsync(tenantId, sessionId, ct);

        public Task<string?> StampHandleInventoryDecrementedAsync(string tenantId, string sessionId, string etag, CancellationToken ct = default)
            => _storage.StampHandleInventoryDecrementedAsync(tenantId, sessionId, etag, ct);

        public Task<bool> DeleteEventSessionIndexHandleAsync(string tenantId, string sessionId, string etag, CancellationToken ct = default)
            => _storage.DeleteEventSessionIndexHandleAsync(tenantId, sessionId, etag, ct);

        public Task<int> DeleteOrphanSessionRowsAsync(string table, string tenantId, string sessionId, CancellationToken ct = default)
            => _storage.DeleteOrphanSessionRowsAsync(table, tenantId, sessionId, ct);

        public Task<EventTypeIndexReconcile> ReconcileEventTypeIndexAsync(DateTime writtenBefore, DateTime? newSince, TimeSpan mergeBudget, CancellationToken ct = default)
            => _storage.ReconcileEventTypeIndexAsync(writtenBefore, newSince, mergeBudget, ct);

        public Task<List<(string TenantId, string SessionId)>> GetAllSessionTombstoneKeysAsync()
            => _storage.GetAllSessionTombstoneKeysAsync();

        /// <summary>
        /// Tenant offboarding cascade-worker session enumerator. Yields one row per session
        /// belonging to <paramref name="tenantId"/>. Storage exceptions are intentionally
        /// NOT caught (memory: feedback_storage_helpers_fail_soft) — the worker must see
        /// transient failures so the queue can retry/poison rather than treating an outage as
        /// "0 sessions, proceed with wipe".
        /// </summary>
        public async IAsyncEnumerable<string> EnumerateSessionsForOffboardingAsync(
            string tenantId,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));

            var tableClient = _storage.GetTableClient(Constants.TableNames.Sessions);
            var filter = $"PartitionKey eq '{tenantId}'";

            await foreach (var entity in tableClient.QueryAsync<TableEntity>(
                filter,
                select: new[] { "PartitionKey", "RowKey" },
                cancellationToken: ct))
            {
                if (!string.Equals(entity.PartitionKey, tenantId, StringComparison.Ordinal))
                {
                    // Defensive: server-side filter should already guarantee this, but if a row
                    // ever slips through with a foreign PK we must fail-loud rather than enqueue
                    // a cascade for the wrong tenant.
                    throw new InvalidOperationException(
                        $"Sessions row returned by tenant filter has PartitionKey '{entity.PartitionKey}' " +
                        $"but expected '{tenantId}' (RowKey={entity.RowKey}).");
                }

                yield return entity.RowKey;
            }
        }
    }
}
