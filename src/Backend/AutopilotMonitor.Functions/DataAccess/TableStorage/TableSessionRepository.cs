using System.Threading;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Vulnerability;
using AutopilotMonitor.Shared.Pagination;
using AutopilotMonitor.Functions.Services;

namespace AutopilotMonitor.Functions.DataAccess.TableStorage
{
    /// <summary>
    /// Table Storage implementation of ISessionRepository.
    /// Delegates to existing TableStorageService for backwards compatibility.
    /// </summary>
    public class TableSessionRepository : ISessionRepository
    {
        private readonly TableStorageService _storage;
        private readonly IDataEventPublisher _publisher;

        public TableSessionRepository(TableStorageService storage, IDataEventPublisher publisher)
        {
            _storage = storage;
            _publisher = publisher;
        }

        public async Task<bool> StoreSessionAsync(SessionRegistration registration, SessionServerFacts serverFacts, SessionOwner? ownerToStamp = null)
        {
            var result = await _storage.StoreSessionAsync(registration, serverFacts, ownerToStamp);
            if (result)
                await _publisher.PublishAsync("session.created", registration, registration.TenantId);
            return result;
        }

        public Task<SessionSummary?> GetSessionAsync(string tenantId, string sessionId)
            => _storage.GetSessionAsync(tenantId, sessionId);

        public Task<SessionIngestSnapshot?> GetSessionIngestSnapshotAsync(string tenantId, string sessionId)
            => _storage.GetSessionIngestSnapshotAsync(tenantId, sessionId);

        public Task<string?> ResolveSessionTenantIdAsync(string sessionId)
            => _storage.ResolveSessionTenantIdAsync(sessionId);

        public Task<List<SessionSummary>> GetOpenSessionsForDeviceAsync(string tenantId, string serialNumber)
            => _storage.GetOpenSessionsForDeviceAsync(tenantId, serialNumber);

        public Task<IReadOnlyList<string>> GetOwnerDeviceIdsForSerialAsync(string tenantId, string serialNumber, int max = 5)
            => _storage.GetOwnerDeviceIdsForSerialAsync(tenantId, serialNumber, max);

        public Task<string?> FindNewestSessionIdBySerialAsync(string tenantId, string serialNumber)
            => _storage.FindNewestSessionIdBySerialAsync(tenantId, serialNumber);

        public Task<string?> FindNewestSessionIdByDeviceNameAsync(string tenantId, string deviceName)
            => _storage.FindNewestSessionIdByDeviceNameAsync(tenantId, deviceName);

        public Task<IReadOnlyDictionary<string, DateTime>?> GetLastCertificateIngestBySerialAsync(
            string tenantId, IReadOnlyCollection<string> serialNumbers, DateTime startedSince)
            => _storage.GetLastCertificateIngestBySerialAsync(tenantId, serialNumbers, startedSince);

        public Task<List<SessionSummary>> GetSessionsAsync(string tenantId, int? days = null)
            => _storage.GetSessionsAsync(tenantId, days);

        public Task<List<SessionSummary>> GetAllSessionsAsync(string? tenantIdFilter = null, int? days = null, IReadOnlyCollection<string>? allowedTenantIds = null)
            => _storage.GetAllSessionsAsync(tenantIdFilter, days, allowedTenantIds);

        public Task<RawPage<SessionSummary>> GetSessionsPageAsync(string tenantId, int? days, int pageSize, string? continuation)
            => _storage.GetSessionsPageAsync(tenantId, days, pageSize, continuation);

        public Task<bool> HasAnySessionStrictAsync(string tenantId)
            => _storage.HasAnySessionStrictAsync(tenantId);

        public Task<RawPage<SessionSummary>> GetAllSessionsPageAsync(string? tenantIdFilter, int? days, int pageSize, string? continuation, IReadOnlyCollection<string>? allowedTenantIds = null, IEnumerable<string>? select = null, IReadOnlyCollection<string>? hiddenTenantIds = null, CancellationToken cancellationToken = default)
            => _storage.GetAllSessionsPageAsync(tenantIdFilter, days, pageSize, continuation, allowedTenantIds, select, hiddenTenantIds, cancellationToken);

        public Task<SessionStats> GetSessionStatsAsync(string tenantId, int days)
            => _storage.GetSessionStatsAsync(tenantId, days);

        public Task<SessionStats> GetAllSessionStatsAsync(string? tenantIdFilter, int days, IReadOnlyCollection<string>? allowedTenantIds = null)
            => _storage.GetAllSessionStatsAsync(tenantIdFilter, days, allowedTenantIds);

        public async Task<bool> UpdateSessionStatusAsync(
            string tenantId, string sessionId, SessionStatus status, string verdictPath,
            EnrollmentPhase? currentPhase = null, string? failureReason = null,
            DateTime? completedAt = null, DateTime? earliestEventTimestamp = null,
            DateTime? latestEventTimestamp = null, bool? isPreProvisioned = null,
            bool? isUserDriven = null, DateTime? resumedAt = null,
            DateTime? stalledAt = null, bool clearStalledAt = false, bool clearFailureReason = false,
            string? failureSource = null, string? adminMarkedAction = null,
            string? failureSnapshotJson = null, bool allowTerminalReclassification = false,
            bool espSoftFailure = false, string? completionSource = null)
        {
            var transitioned = await _storage.UpdateSessionStatusAsync(tenantId, sessionId, status, verdictPath,
                currentPhase, failureReason, completedAt, earliestEventTimestamp,
                latestEventTimestamp, isPreProvisioned, isUserDriven, resumedAt,
                stalledAt, clearStalledAt, clearFailureReason, failureSource, adminMarkedAction,
                failureSnapshotJson, allowTerminalReclassification, espSoftFailure, completionSource);

            // Reconcile the authoritative EventCount + RebootCount whenever a session actually
            // transitions to a terminal state through ANY caller — ingest, admin mark
            // (Mark{Succeeded,Failed}Function), maintenance timeout (Failed OR Incomplete), or
            // rule-engine fail. This is the single seam they all funnel through, so the stored
            // counts stay correct even on the non-ingest terminal paths that never run a terminal
            // ingest batch. The ingest path additionally reconciles after its event-count increment
            // (covering already-terminal batch replays, where this call's transitioned=false
            // short-circuits). Incomplete is terminal too, so it must reconcile like Failed —
            // otherwise a swept-Incomplete session keeps whatever stale live count it had.
            // Idempotent + fail-soft, so the redundancy is cheap.
            if (transitioned && (status == SessionStatus.Succeeded || status == SessionStatus.Failed || status == SessionStatus.Incomplete))
            {
                await _storage.ReconcileSessionCountersAsync(tenantId, sessionId);
                // F1 PR1: same single-writer seam — join the session's app rows against its
                // latest esp_config_detected lists exactly once, when the event stream is
                // complete. Positive evidence only (listed ⇒ EspBlocking=true, absent ⇒ stays
                // unknown). Idempotent + fail-soft like the counter reconcile above.
                await _storage.ResolveEspBlockingForSessionAsync(tenantId, sessionId);
                // D-393: a failed app row whose failure event carried no code takes IME's code
                // from the registry (same AppId join). Fill only; the shutdown batch and the
                // sweep re-run it for registry events that land after the verdict.
                await _storage.ResolveRegistryFailureCodesForSessionAsync(tenantId, sessionId);
                // Observation end: app rows still InProgress on a terminal session never get a
                // terminal event — close them as Incomplete (outcome unknown, not a failure).
                // Early for the ingest path (verdict batch, the agent may still be watching),
                // never wrong in the end state: a real terminal arriving later still wins via
                // the sticky-status reconcile, and the shutdown batch re-runs the close for rows
                // opened after the verdict. Idempotent + fail-soft.
                await _storage.CloseOpenAppInstallsForSessionAsync(tenantId, sessionId);

                // F1 PR2: compute + persist the time-attribution breakdown once, now that the
                // terminal write stamped CompletedAt/DurationSeconds and the event stream is
                // complete. Succeeded/Failed only — Incomplete deliberately stores no duration,
                // so there is no wall clock to partition (the compute would no-op anyway; the
                // gate just saves the point-reads). Fail-soft; the 30d maintenance sweep
                // self-heals any miss.
                if (status == SessionStatus.Succeeded || status == SessionStatus.Failed)
                    await _storage.ComputeAndStoreSessionTimeBreakdownAsync(tenantId, sessionId);

                // F2 PR4: upsert this terminal session into its device's history chain at the
                // same seam, so the session-detail "Attempt N" banner is fresh rather than a
                // sweep-cycle old. ALL three terminal statuses — Incomplete is a non-successful
                // journey attempt, unlike the duration-gated breakdown above. Re-terminal
                // reclassifications (admin mark, late completion) flow through here too and
                // update the chain entry's status. Fail-soft + idempotent; the maintenance
                // sweep self-heals any miss.
                await _storage.UpdateDeviceHistoryForSessionAsync(tenantId, sessionId);

                // Cumulative success counter, at the one seam every Succeeded writer passes:
                // transitioned means the session was not Succeeded before, so each session
                // counts once. Fail-soft.
                if (status == SessionStatus.Succeeded)
                    await _storage.IncrementTenantStatAsync(tenantId, nameof(TenantStats.SuccessfulEnrollments));
            }

            return transitioned;
        }

        public Task<bool> QueueServerActionAsync(string tenantId, string sessionId, ServerAction action)
            => _storage.QueueServerActionAsync(tenantId, sessionId, action);

        public Task<List<ServerAction>> FetchAndClearPendingActionsAsync(string tenantId, string sessionId)
            => _storage.FetchAndClearPendingActionsAsync(tenantId, sessionId);

        public Task<SessionIngestSnapshot?> IncrementSessionEventCountAsync(
            string tenantId, string sessionId, int increment,
            DateTime? earliestEventTimestamp = null, DateTime? latestEventTimestamp = null,
            EnrollmentPhase? currentPhase = null,
            int platformScriptIncrement = 0, int remediationScriptIncrement = 0,
            int rebootIncrement = 0, IReadOnlyList<EnrollmentEvent>? upload = null)
            => _storage.IncrementSessionEventCountAsync(tenantId, sessionId, increment,
                earliestEventTimestamp, latestEventTimestamp, currentPhase,
                platformScriptIncrement, remediationScriptIncrement, rebootIncrement, upload);

        public Task<SessionSkewScan?> ReconcileSessionCountersAsync(string tenantId, string sessionId)
            => _storage.ReconcileSessionCountersAsync(tenantId, sessionId);

        public Task<Dictionary<string, int>> GetImeOffsetOriginHistogramAsync(string tenantId, string sessionId, int maxRows = 500)
            => _storage.GetImeOffsetOriginHistogramAsync(tenantId, sessionId, maxRows);

        public Task UpdateSessionOwnerAsync(string tenantId, string sessionId, SessionOwner owner)
            => _storage.UpdateSessionOwnerAsync(tenantId, sessionId, owner);

        public Task UpdateSessionDiagnosticsBlobAsync(
            string tenantId, string sessionId, string blobName, string? destination = null)
            => _storage.UpdateSessionDiagnosticsBlobAsync(tenantId, sessionId, blobName, destination);

        public Task SetSessionPreProvisionedAsync(string tenantId, string sessionId, bool isPreProvisioned,
            SessionStatus? status = null, bool? isUserDriven = null, string? verdictPath = null)
            => _storage.SetSessionPreProvisionedAsync(tenantId, sessionId, isPreProvisioned, status, isUserDriven, verdictPath);

        public Task UpdateSessionGeoAsync(string tenantId, string sessionId,
            string? country, string? region, string? city, string? loc, string? asn, string? asOrg)
            => _storage.UpdateSessionGeoAsync(tenantId, sessionId, country, region, city, loc, asn, asOrg);

        public Task<bool> UpdateSessionImeAgentVersionAsync(string tenantId, string sessionId, string version)
            => _storage.UpdateSessionImeAgentVersionAsync(tenantId, sessionId, version);

        public Task UpdateSessionNetworkLatencyAsync(string tenantId, string sessionId,
            double avgLatencyMs, int requestCount)
            => _storage.UpdateSessionNetworkLatencyAsync(tenantId, sessionId, avgLatencyMs, requestCount);

        public Task UpdateSessionConnectionTypeAsync(string tenantId, string sessionId,
            string connectionType)
            => _storage.UpdateSessionConnectionTypeAsync(tenantId, sessionId, connectionType);

        public Task<List<RunawaySessionCandidate>> GetRunawaySessionCandidatesAsync(string tenantId, int threshold)
            => _storage.GetRunawaySessionCandidatesAsync(tenantId, threshold);

        public Task MarkExcessiveEventsAlertedAsync(string tenantId, string sessionId)
            => _storage.MarkExcessiveEventsAlertedAsync(tenantId, sessionId);

        public Task<bool> RecordSessionBlockAsync(string tenantId, string sessionId, SessionBlockRecord record)
            => _storage.RecordSessionBlockAsync(tenantId, sessionId, record);

        public Task<ImeVersionSighting> RecordImeVersionAsync(string version, string tenantId, string sessionId)
            => _storage.RecordImeVersionAsync(version, tenantId, sessionId);

        public Task<List<ImeVersionHistoryEntry>> GetImeVersionHistoryAsync()
            => _storage.GetImeVersionHistoryAsync();

        public Task UpdateImeVersionArchiveInfoAsync(
            string version, string status, string? blobPath, string? sha256, long? sizeBytes, string? sourceUrl)
            => _storage.UpdateImeVersionArchiveInfoAsync(version, status, blobPath, sha256, sizeBytes, sourceUrl);

        public async Task<bool> StoreEventAsync(EnrollmentEvent evt)
        {
            var result = await _storage.StoreEventAsync(evt);
            if (result)
                await _publisher.PublishAsync("event.ingested", evt, evt.TenantId);
            return result;
        }

        public async Task<List<EnrollmentEvent>> StoreEventsBatchAsync(List<EnrollmentEvent> events)
        {
            var result = await _storage.StoreEventsBatchAsync(events);
            if (result.Count > 0 && events.Count > 0)
                await _publisher.PublishAsync("events.ingested", new { count = result.Count }, events[0].TenantId);
            return result;
        }

        public Task<List<EnrollmentEvent>> GetSessionEventsAsync(string tenantId, string sessionId, int maxResults = 1000)
            => _storage.GetSessionEventsAsync(tenantId, sessionId, maxResults);

        public Task<List<EnrollmentEvent>> GetSessionEventsStrictAsync(string tenantId, string sessionId, int maxResults = 1000)
            => _storage.GetSessionEventsStrictAsync(tenantId, sessionId, maxResults);

        public Task<List<EnrollmentEvent>> GetSessionEventsByTypeAsync(string tenantId, string sessionId, string eventType, int maxResults = 200)
            => _storage.GetSessionEventsByTypeAsync(tenantId, sessionId, eventType, maxResults);

        public Task<List<EnrollmentEvent>> GetSessionEventsByTypesAsync(string tenantId, string sessionId, IReadOnlyCollection<string> eventTypes, IEnumerable<string>? select = null, int maxResults = 2000)
            => _storage.GetSessionEventsByTypesAsync(tenantId, sessionId, eventTypes, select, maxResults);

        public Task<RawPage<EnrollmentEvent>> GetSessionEventsPageAsync(string tenantId, string sessionId, int pageSize, string? continuation)
            => _storage.GetSessionEventsPageAsync(tenantId, sessionId, pageSize, continuation);

        public Task<RawPage<EnrollmentEvent>> GetSessionEventsScanPageAsync(string tenantId, string sessionId, Func<EnrollmentEvent, bool> keep, int pageSize, string? continuation)
            => _storage.GetSessionEventsScanPageAsync(tenantId, sessionId, keep, pageSize, continuation);

        public Task<RawPage<IReadOnlyDictionary<string, object?>>> SearchSessionsRawPageAsync(
            string? tenantId, SessionSearchFilter filter, int pageSize, string? continuation, IReadOnlyCollection<string> hiddenTenantIds)
            => _storage.SearchSessionsRawPageAsync(tenantId, filter, pageSize, continuation, hiddenTenantIds);

        public Task<RawPage<IReadOnlyDictionary<string, object?>>> GetSessionEventsRawPageAsync(string tenantId, string sessionId, int pageSize, string? continuation)
            => _storage.GetSessionEventsRawPageAsync(tenantId, sessionId, pageSize, continuation);

        public Task<List<IReadOnlyDictionary<string, object?>>> GetSessionEventsRawByTypeAsync(string tenantId, string sessionId, string eventType, int maxResults = 200, DateTime? occurredAfterUtc = null, DateTime? occurredBeforeUtc = null)
            => _storage.GetSessionEventsRawByTypeAsync(tenantId, sessionId, eventType, maxResults, occurredAfterUtc, occurredBeforeUtc);

        public Task<RawPage<EventTypeIndexEntry>> GetEventTypeIndexPageAsync(
            string? tenantId, string eventType, string? source, string? severity,
            DateTime? writtenAfterUtc, int pageSize, string? continuation)
            => _storage.GetEventTypeIndexPageAsync(tenantId, eventType, source, severity, writtenAfterUtc, pageSize, continuation);

        public Task<List<QuickSearchResult>> QuickSearchSessionsAsync(
            string? tenantId, string query, int limit = 10, IReadOnlyCollection<string>? hiddenTenantIds = null)
            => _storage.QuickSearchSessionsAsync(tenantId, query, limit, hiddenTenantIds);

        public Task<RawPage<SessionSummary>> SearchSessionsPageAsync(
            string? tenantId, SessionSearchFilter filter, int pageSize, string? continuation, IReadOnlyCollection<string> hiddenTenantIds)
            => _storage.SearchSessionsPageAsync(tenantId, filter, pageSize, continuation, hiddenTenantIds);

        public Task<RawPage<SessionSummary>> SearchSessionsByEventPageAsync(
            string? tenantId, string eventType, DateTime? startedAfter, DateTime? startedBefore,
            int pageSize, string? continuation, IReadOnlyCollection<string> hiddenTenantIds)
            => _storage.SearchSessionsByEventPageAsync(tenantId, eventType, startedAfter, startedBefore, pageSize, continuation, hiddenTenantIds);

        public Task<RawPage<CveSessionHit>> SearchSessionsByCvePageAsync(
            string? tenantId, string cveId, double? minCvssScore, string? overallRisk,
            DateTime? startedAfter, DateTime? startedBefore,
            int pageSize, string? continuation, IReadOnlyCollection<string> hiddenTenantIds)
            => _storage.SearchSessionsByCvePageAsync(
                tenantId, cveId, minCvssScore, overallRisk, startedAfter, startedBefore, pageSize, continuation, hiddenTenantIds);

        public Task<(IReadOnlyList<CveExposureEntry> Rows, bool Truncated)> ScanCveIndexAsync(
            string? tenantId, int maxRows, DateTime? detectedSinceUtc = null, CancellationToken ct = default)
            => _storage.ScanCveIndexAsync(tenantId, maxRows, detectedSinceUtc, ct);

        public Task UpsertEventTypeIndexBatchAsync(string tenantId, string sessionId, IEnumerable<EnrollmentEvent> events)
            => _storage.UpsertEventTypeIndexBatchAsync(tenantId, sessionId, events);

        public Task UpsertDeviceSnapshotAsync(string tenantId, string sessionId, IEnumerable<EnrollmentEvent> events)
            => _storage.UpsertDeviceSnapshotAsync(tenantId, sessionId, events);

        public Task<(IReadOnlyList<string> Domains, int RecordsRead, bool Capped)> GetAutopilotProfileTenantDomainsAsync(
            string tenantId, int maxRecords, CancellationToken ct = default)
            => _storage.GetAutopilotProfileTenantDomainsAsync(tenantId, maxRecords, ct);

        public Task ReplaceCveIndexEntriesAsync(
            string tenantId, string sessionId,
            List<Dictionary<string, object>>? findings,
            List<Dictionary<string, object>>? previousFindings)
            => _storage.ReplaceCveIndexEntriesAsync(tenantId, sessionId, findings, previousFindings);
    }
}
