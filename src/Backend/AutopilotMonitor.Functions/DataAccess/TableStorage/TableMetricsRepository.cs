using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Functions.Services;

namespace AutopilotMonitor.Functions.DataAccess.TableStorage
{
    /// <summary>
    /// Table Storage implementation of IMetricsRepository.
    /// Delegates to existing TableStorageService for backwards compatibility.
    /// </summary>
    public class TableMetricsRepository : IMetricsRepository
    {
        private readonly TableStorageService _storage;

        public TableMetricsRepository(TableStorageService storage)
        {
            _storage = storage;
        }

        public Task<bool> SaveUsageMetricsSnapshotAsync(UsageMetricsSnapshot metrics)
            => _storage.SaveUsageMetricsSnapshotAsync(metrics);

        public Task<List<TenantActivityDay>> GetTenantActivityDaysAsync(DateTime fromDay, DateTime toDay)
            => _storage.GetTenantActivityDaysAsync(fromDay, toDay);

        public Task<bool> HasUsageMetricsSnapshotAsync(string date)
            => _storage.HasUsageMetricsSnapshotAsync(date);

        public Task<int> DeleteUsageMetricsSnapshotsOlderThanAsync(string cutoffDate)
            => _storage.DeleteUsageMetricsSnapshotsOlderThanAsync(cutoffDate);

        public Task<bool> StoreAppInstallSummaryAsync(AppInstallSummary summary)
            => _storage.StoreAppInstallSummaryAsync(summary);

        public Task<List<AppInstallSummary>> GetAppInstallSummariesByTenantAsync(string tenantId, DateTime? sinceUtc = null)
            => _storage.GetAppInstallSummariesByTenantAsync(tenantId, sinceUtc);

        public Task<List<AppInstallSummary>> GetAllAppInstallSummariesAsync(DateTime? sinceUtc = null)
            => _storage.GetAllAppInstallSummariesAsync(sinceUtc);

        public Task<List<SessionAppRef>> GetAppInstallRefsAsync(DateTime sinceUtc, string? tenantId = null)
            => _storage.GetAppInstallRefsAsync(sinceUtc, tenantId);

        public Task<List<AppInstallSummary>> GetGeoAppInstallSummariesAsync(DateTime sinceUtc, string? tenantId = null)
            => _storage.GetGeoAppInstallSummariesAsync(sinceUtc, tenantId);

        public Task<List<AppInstallSummary>> GetAppMetricsSummariesAsync(DateTime sinceUtc, string? tenantId = null)
            => _storage.GetAppMetricsSummariesAsync(sinceUtc, tenantId);

        public Task<List<AppInstallSummary>> GetAppsDashboardSummariesAsync(DateTime sinceUtc, string? tenantId = null)
            => _storage.GetAppsDashboardSummariesAsync(sinceUtc, tenantId);

        public Task<List<AppInstallSummary>> GetAppInstallsByNameAcrossTenantsAsync(DateTime sinceUtc, string appName, CancellationToken cancellationToken = default)
            => _storage.GetAppInstallsByNameAcrossTenantsAsync(sinceUtc, appName, cancellationToken);

        public Task<PlatformStats?> GetPlatformStatsAsync()
            => _storage.GetPlatformStatsAsync();

        public Task<PlatformStats?> RollupPlatformStatsAsync(
            Func<PlatformStats?, PlatformRollupSources?, PlatformStats> merge, PlatformRollupSources sources)
            => _storage.RollupPlatformStatsAsync(merge, sources);

        public Task IncrementPlatformStatAsync(string field, long amount = 1)
            => _storage.IncrementPlatformStatAsync(field, amount);

        public Task<long> RecordSeenDeviceModelsAsync(IReadOnlyCollection<string> models)
            => _storage.RecordSeenDeviceModelsAsync(models);

        public Task<TenantStats?> GetTenantStatsAsync(string tenantId)
            => _storage.GetTenantStatsAsync(tenantId);

        public Task<bool> TenantHasEnrollmentsAsync(string tenantId)
            => _storage.TenantHasEnrollmentsAsync(tenantId);

        public Task<List<TenantStats>> GetAllTenantStatsAsync()
            => _storage.GetAllTenantStatsAsync();

        public Task IncrementTenantStatAsync(string tenantId, string field, long amount = 1)
            => _storage.IncrementTenantStatAsync(tenantId, field, amount);

        public Task<bool> EnsureTenantStatFloorsAsync(string tenantId, IReadOnlyDictionary<string, long> floors)
            => _storage.EnsureTenantStatFloorsAsync(tenantId, floors);

        public Task RecordTenantDeviceEndpointAsync(string tenantId, string host, DateTime seenAtUtc, string? agentVersion, string? fallbackReason)
            => _storage.RecordTenantDeviceEndpointAsync(tenantId, host, seenAtUtc, agentVersion, fallbackReason);

        public Task<List<TenantDeviceEndpointItem>> GetAllTenantDeviceEndpointsAsync()
            => _storage.GetAllTenantDeviceEndpointsAsync();

        public Task RecordUserLoginAsync(string tenantId, string upn, string? displayName, string? objectId)
            => _storage.RecordUserLoginAsync(tenantId, upn, displayName, objectId);

        public Task<UserActivityMetrics> GetUserActivityMetricsAsync(string tenantId)
            => _storage.GetUserActivityMetricsAsync(tenantId);

        public Task<UserActivityMetrics> GetAllUserActivityMetricsAsync()
            => _storage.GetAllUserActivityMetricsAsync();

        public Task<(int uniqueUsers, int loginCount)> GetUserActivityForDateAsync(string? tenantId, DateTime date)
            => _storage.GetUserActivityForDateAsync(tenantId, date);

        public Task<int> DeleteUserActivityOlderThanAsync(DateTime cutoffUtc)
            => _storage.DeleteUserActivityOlderThanAsync(cutoffUtc);

        public Task<List<UserSignInIdentity>> GetSignInIdentitiesByUpnAsync(string upn)
            => _storage.GetSignInIdentitiesByUpnAsync(upn);

        public Task<List<string>> GetSignInUpnsAsync(string tenantId)
            => _storage.GetSignInUpnsAsync(tenantId);

        public Task<List<PortalVisit>> GetPortalVisitsSinceAsync(DateTime sinceUtc)
            => _storage.GetPortalVisitsSinceAsync(sinceUtc);

        public Task RecordUserPresenceAsync(string tenantId, string upn, string userRole)
            => _storage.RecordUserPresenceAsync(tenantId, upn, userRole);

        public Task<UserWhatsNewSeen> GetUserWhatsNewSeenAsync(string tenantId, string upn)
            => _storage.GetUserWhatsNewSeenAsync(tenantId, upn);

        public Task MarkUserWhatsNewSeenAsync(string tenantId, string upn, string channel, DateTime seenUtc)
            => _storage.MarkUserWhatsNewSeenAsync(tenantId, upn, channel, seenUtc);

        public Task<List<UserPresenceEntry>> GetActivePresenceAsync(TimeSpan window)
            => _storage.GetActivePresenceAsync(window);

        public Task<int> DeleteUserPresenceOlderThanAsync(DateTime cutoffUtc)
            => _storage.DeleteUserPresenceOlderThanAsync(cutoffUtc);

        public Task<List<MetricsSummaryTenantItem>> GetMetricsSummaryAsync(string? tenantId, int days = 30)
            => _storage.GetMetricsSummaryAsync(tenantId, days);

        public Task RecordRuleStatsAsync(string date, string scope, IReadOnlyList<RuleStatIncrement> increments)
            => _storage.RecordRuleStatsAsync(date, scope, increments);

        public Task<bool> SaveRuleStatsEntryAsync(RuleStatsEntry entry)
            => _storage.SaveRuleStatsEntryAsync(entry);

        public Task UpsertImePatternStatsAsync(string imeVersion, IReadOnlyDictionary<string, int> hits, DateTime nowUtc)
            => _storage.UpsertImePatternStatsAsync(imeVersion, hits, nowUtc);

        public Task<List<ImePatternStatsEntry>> GetImePatternStatsAsync()
            => _storage.GetImePatternStatsAsync();

        public Task<bool> TryMarkImePatternDriftFlaggedAsync(string imeVersion, string patternId, DateTime nowUtc)
            => _storage.TryMarkImePatternDriftFlaggedAsync(imeVersion, patternId, nowUtc);

        public Task<List<RuleStatsEntry>> GetRuleStatsAsync(string tenantId, string? startDate = null,
            string? endDate = null, string? ruleType = null, int maxResults = 10000)
            => _storage.GetRuleStatsAsync(tenantId, startDate, endDate, ruleType, maxResults);

        public Task<List<RuleStatsEntry>> GetRuleStatsForTenantsAsync(IReadOnlyCollection<string> tenantIds, string? startDate = null,
            string? endDate = null, string? ruleType = null, int maxResultsPerTenant = 10000)
            => _storage.GetRuleStatsForTenantsAsync(tenantIds, startDate, endDate, ruleType, maxResultsPerTenant);

        public Task<int> DeleteRuleStatsOlderThanAsync(DateTime tenantCutoffDate, DateTime platformCutoffDate, IReadOnlyCollection<string> tenantIds)
            => _storage.DeleteRuleStatsOlderThanAsync(tenantCutoffDate, platformCutoffDate, tenantIds);

        public Task<int> DeleteTenantRuleStatsOlderThanAsync(string tenantId, DateTime cutoffDate)
            => _storage.DeleteTenantRuleStatsOlderThanAsync(tenantId, cutoffDate);

        public Task<SessionTimeBreakdown?> ComputeAndStoreSessionTimeBreakdownAsync(string tenantId, string sessionId)
            => _storage.ComputeAndStoreSessionTimeBreakdownAsync(tenantId, sessionId);

        public Task<SessionTimeBreakdown?> GetSessionTimeBreakdownAsync(string tenantId, string sessionId)
            => _storage.GetSessionTimeBreakdownAsync(tenantId, sessionId);

        public Task ResolveEspBlockingForSessionAsync(string tenantId, string sessionId)
            => _storage.ResolveEspBlockingForSessionAsync(tenantId, sessionId);

        public Task<int> ResolveRegistryFailureCodesForSessionAsync(string tenantId, string sessionId)
            => _storage.ResolveRegistryFailureCodesForSessionAsync(tenantId, sessionId);

        public Task<int> CloseOpenAppInstallsForSessionAsync(string tenantId, string sessionId)
            => _storage.CloseOpenAppInstallsForSessionAsync(tenantId, sessionId);

        public Task<bool> SaveTimeAttributionAggregateAsync(TimeAttributionDailyAggregate aggregate)
            => _storage.SaveTimeAttributionAggregateAsync(aggregate);

        public Task<List<TimeAttributionDailyAggregate>> GetTimeAttributionAggregatesAsync(string tenantId, DateTime startDate, DateTime endDate)
            => _storage.GetTimeAttributionAggregatesAsync(tenantId, startDate, endDate);

        public Task<List<TimeAttributionDailyAggregate>> GetRollingTimeAttributionAggregatesAsync(string tenantId)
            => _storage.GetRollingTimeAttributionAggregatesAsync(tenantId);

        public Task DeleteTimeAttributionAggregateAsync(string tenantId, string dateKey, string enrollmentClass)
            => _storage.DeleteTimeAttributionAggregateAsync(tenantId, dateKey, enrollmentClass);

        public Task<int> DeleteTimeAttributionAggregatesOlderThanAsync(DateTime cutoffDate)
            => _storage.DeleteTimeAttributionAggregatesOlderThanAsync(cutoffDate);

        public Task<int> DeleteTenantTimeAttributionAggregatesOlderThanAsync(string tenantId, DateTime cutoffDate)
            => _storage.DeleteTenantTimeAttributionAggregatesOlderThanAsync(tenantId, cutoffDate);

        public Task<DeviceHistory?> GetDeviceHistoryAsync(string tenantId, string serialKey)
            => _storage.GetDeviceHistoryAsync(tenantId, serialKey);

        public Task<List<DeviceHistory>> GetDeviceHistoriesByTenantAsync(string tenantId)
            => _storage.GetDeviceHistoriesByTenantAsync(tenantId);

        public Task<bool> UpsertDeviceHistoryAsync(DeviceHistory history)
            => _storage.UpsertDeviceHistoryAsync(history);

        public Task DeleteDeviceHistoryAsync(string tenantId, string serialKey)
            => _storage.DeleteDeviceHistoryAsync(tenantId, serialKey);

        public Task<bool> SaveDeviceJourneyAggregateAsync(DeviceJourneyDailyAggregate aggregate)
            => _storage.SaveDeviceJourneyAggregateAsync(aggregate);

        public Task<List<DeviceJourneyDailyAggregate>> GetDeviceJourneyAggregatesAsync(string tenantId, DateTime startDate, DateTime endDate)
            => _storage.GetDeviceJourneyAggregatesAsync(tenantId, startDate, endDate);

        public Task DeleteDeviceJourneyAggregateAsync(string tenantId, string dateKey)
            => _storage.DeleteDeviceJourneyAggregateAsync(tenantId, dateKey);

        public Task<int> DeleteDeviceJourneyAggregatesOlderThanAsync(DateTime cutoffDate)
            => _storage.DeleteDeviceJourneyAggregatesOlderThanAsync(cutoffDate);

        public Task<int> DeleteTenantDeviceJourneyAggregatesOlderThanAsync(string tenantId, DateTime cutoffDate)
            => _storage.DeleteTenantDeviceJourneyAggregatesOlderThanAsync(tenantId, cutoffDate);

        public Task<bool> SaveVerdictCalibrationAggregateAsync(VerdictCalibrationDailyAggregate aggregate)
            => _storage.SaveVerdictCalibrationAggregateAsync(aggregate);

        public Task<List<VerdictCalibrationDailyAggregate>> GetVerdictCalibrationAggregatesAsync(string tenantId, DateTime startDate, DateTime endDate)
            => _storage.GetVerdictCalibrationAggregatesAsync(tenantId, startDate, endDate);

        public Task DeleteVerdictCalibrationAggregateAsync(string tenantId, string dateKey)
            => _storage.DeleteVerdictCalibrationAggregateAsync(tenantId, dateKey);

        public Task<int> DeleteVerdictCalibrationAggregatesOlderThanAsync(DateTime cutoffDate)
            => _storage.DeleteVerdictCalibrationAggregatesOlderThanAsync(cutoffDate);
    }
}
