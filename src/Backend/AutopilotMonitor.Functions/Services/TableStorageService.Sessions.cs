using Azure;
using AutopilotMonitor.Functions.DataAccess.TableStorage;
using Azure.Data.Tables;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Telemetry;
using AutopilotMonitor.Functions.Pagination;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services.Caching;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Deletion;
using AutopilotMonitor.Shared.Pagination;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace AutopilotMonitor.Functions.Services
{
    public partial class TableStorageService
    {
        // Server-clock twins of StartedAt / ResumedAt / CompletedAt (ServerTime). While the session
        // runs, ingest's tracker (ServerTimeStateColumn) writes the first two, for sessions it follows
        // from their first upload; once CompletedAt is set, the counter reconcile writes all three
        // from the full event stream and the tracker stops.
        internal const string StartedAtServerColumn = "StartedAtServer";
        internal const string ResumedAtServerColumn = "ResumedAtServer";
        internal const string CompletedAtServerColumn = "CompletedAtServer";
        internal static readonly string[] ServerTimeTwinColumns = { StartedAtServerColumn, ResumedAtServerColumn, CompletedAtServerColumn };

        /// <summary>Primary-only column holding ingest's <see cref="ServerTime.Tracker"/> state.</summary>
        internal const string ServerTimeStateColumn = "ServerTimeState";

        /// <summary>
        /// Memory backstop for the reconcile's server-time input: a session with more events uploaded
        /// with send time keeps its twins as they are (the live ones, or none).
        /// </summary>
        internal const int MaxServerTimeEvents = 50_000;

        // ===== SESSION INDEX HELPERS =====

        /// <summary>
        /// Computes the inverted-tick RowKey for the SessionsIndex table.
        /// Newest sessions have the smallest RowKey, so Azure Table Storage returns them first.
        /// Format: "{invertedTicks:D19}_{sessionId}" to guarantee uniqueness.
        /// </summary>
        private static string ComputeIndexRowKey(DateTime startedAt, string sessionId)
            => $"{RowKeyCodec.InvertedTicks(startedAt)}_{sessionId}";

        /// <summary>
        /// Computes the SessionsIndex RowKey upper bound (D19 inverted-tick prefix) for a
        /// "last N days" window. Use with `RowKey lt '{prefix}'` — sessions newer than the
        /// cutoff have smaller inverted-tick values than this prefix.
        /// </summary>
        internal static string ComputeCutoffRowKeyPrefix(int days)
        {
            var cutoffDate = DateTime.UtcNow.AddDays(-days);
            return RowKeyCodec.InvertedTicks(cutoffDate);
        }

        /// <summary>
        /// Extracts the SessionId from an index RowKey ("{invertedTicks}_{sessionId}").
        /// </summary>
        private static string ExtractSessionIdFromIndexRowKey(string indexRowKey)
        {
            var underscoreIndex = indexRowKey.IndexOf('_');
            return underscoreIndex >= 0 ? indexRowKey.Substring(underscoreIndex + 1) : indexRowKey;
        }

        /// <summary>
        /// Upserts a session entry in the SessionsIndex table and stores the IndexRowKey
        /// back in the Sessions entity. Copies all SessionSummary-relevant fields so that
        /// listing queries only need to hit the index table. A failure is logged, never thrown;
        /// false tells a caller that counts (the index backfill) that this entry was not written.
        /// </summary>
        // internal (not private) so SessionIndexFieldManifestTests can pin the Replace-mode
        // full-rebuild semantics + the stale-RowKey delete without a live table service.
        internal async Task<bool> UpsertSessionIndexAsync(TableEntity sessionEntity, DateTime startedAt)
        {
            try
            {
                var tenantId = sessionEntity.PartitionKey;
                var sessionId = sessionEntity.RowKey;
                var indexRowKey = ComputeIndexRowKey(startedAt, sessionId);

                var indexTableClient = _tableServiceClient.GetTableClient(Constants.TableNames.SessionsIndex);

                // Check if there's an existing index entry with a different RowKey (StartedAt changed)
                var existingIndexRowKey = sessionEntity.GetString("IndexRowKey");
                var startMoved = !string.IsNullOrEmpty(existingIndexRowKey) && existingIndexRowKey != indexRowKey;
                if (startMoved)
                {
                    // StartedAt shifted — delete old index entry
                    try
                    {
                        await indexTableClient.DeleteEntityAsync(tenantId, existingIndexRowKey);
                    }
                    catch (RequestFailedException ex) when (ex.Status == 404)
                    {
                        // Old index entry already gone — fine
                    }
                }

                // Build index entity from the single SessionsIndex field manifest (lean read-model contract).
                var indexEntity = BuildSessionIndexEntity(sessionEntity, indexRowKey, startedAt);

                // Replace, not merge: the full rebuild is the mirror's truth. Merge-mode upsert
                // could not clear conditional fields the primary meanwhile blanked (e.g. a
                // FailureReason cleared on re-Succeed) — the stale column would survive every
                // non-shift rebuild (re-registration, backfill) forever.
                await indexTableClient.UpsertEntityAsync(indexEntity, TableUpdateMode.Replace);

                // Store IndexRowKey back in the Sessions entity so Merge-mode updates can find it
                var sessionsTableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);
                var indexRefUpdate = new TableEntity(tenantId, sessionId)
                {
                    ["IndexRowKey"] = indexRowKey
                };
                await sessionsTableClient.UpdateEntityAsync(indexRefUpdate, ETag.All, TableUpdateMode.Merge);

                // The event index carries the start in its keys as well, in the same form.
                if (startMoved)
                    await MoveEventTypeIndexRowsAsync(tenantId, sessionId, existingIndexRowKey!, indexRowKey);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to upsert session index for {SessionId}", sessionEntity.RowKey);
                return false;
            }
        }

        /// <summary>
        /// Single source of truth for the SessionsIndex field projection. The SessionsIndex is a
        /// FULL MIRROR of the primary Sessions row, differing only in RowKey (inverted-tick prefix
        /// for newest-first / date-range / cursor paging that the GUID-keyed Sessions table cannot
        /// do). It serves the session list / search / stats AND the <c>/api/raw/sessions</c> endpoint
        /// (which returns every stored index column verbatim, see <c>RawEntityProjection</c>) directly
        /// — no hydration from Sessions — so it must carry the same column set the session lifecycle
        /// writes. The declared column set lives in <see cref="SessionIndexFieldManifest"/>; this
        /// builder is pinned against it bidirectionally by <c>SessionIndexFieldManifestTests</c> and
        /// must stay a SUPERSET of every field any <c>MergeSessionIndexAsync</c> call site writes
        /// (guarded fail-soft there), otherwise a StartedAt-shift full upsert would drop a merged
        /// field until the next merge (the recurring drift bug, e.g. ab90423b). Keep aligned with
        /// <c>MapToSessionSummary</c> (read side — also pinned by the manifest tests).
        ///
        /// Not mirrored here: fields owned by separate write subsystems that do not touch the index —
        /// <c>PendingActionsJson</c>/<c>PendingActionsQueuedAt</c> (ServerActions) and
        /// <c>DeletionState</c>/<c>PendingDeletionManifestId</c> (deletion CAS). They are primary-only
        /// by construction (no index writer); routing them through the index sync is a follow-up.
        /// </summary>
        internal static TableEntity BuildSessionIndexEntity(TableEntity sessionEntity, string indexRowKey, DateTime startedAt)
        {
            var tenantId = sessionEntity.PartitionKey;
            var sessionId = sessionEntity.RowKey;

            var indexEntity = new TableEntity(tenantId, indexRowKey)
            {
                ["SessionId"] = sessionId,
                ["SerialNumber"] = sessionEntity.GetString("SerialNumber") ?? string.Empty,
                ["DeviceName"] = sessionEntity.GetString("DeviceName") ?? string.Empty,
                ["Manufacturer"] = sessionEntity.GetString("Manufacturer") ?? string.Empty,
                ["Model"] = sessionEntity.GetString("Model") ?? string.Empty,
                ["StartedAt"] = EnsureUtc(startedAt),
                ["Status"] = sessionEntity.GetString("Status") ?? "InProgress",
                ["CurrentPhase"] = sessionEntity.GetInt32("CurrentPhase") ?? 0,
                ["CurrentPhaseDetail"] = sessionEntity.GetString("CurrentPhaseDetail") ?? string.Empty,
                ["EventCount"] = sessionEntity.GetInt32("EventCount") ?? 0,
                ["EnrollmentType"] = sessionEntity.GetString("EnrollmentType") ?? "v1",
                ["IsPreProvisioned"] = sessionEntity.GetBoolean("IsPreProvisioned") ?? false,
                ["IsHybridJoin"] = sessionEntity.GetBoolean("IsHybridJoin") ?? false,
                ["IsUserDriven"] = sessionEntity.GetBoolean("IsUserDriven") ?? false,
                ["IsSelfDeployingProfile"] = sessionEntity.GetBoolean("IsSelfDeployingProfile") ?? false,
                ["IsCloudPc"] = sessionEntity.GetBoolean("IsCloudPc") ?? false,
                ["AgentVersion"] = sessionEntity.GetString("AgentVersion") ?? string.Empty,
                // Search-filterable column: search/MCP push an OData filter on ImeAgentVersion against
                // the index, so it MUST be projected (was previously absent → filter matched nothing).
                ["ImeAgentVersion"] = sessionEntity.GetString("ImeAgentVersion") ?? string.Empty,
                ["OsName"] = sessionEntity.GetString("OsName") ?? string.Empty,
                ["OsBuild"] = sessionEntity.GetString("OsBuild") ?? string.Empty,
                ["OsDisplayVersion"] = sessionEntity.GetString("OsDisplayVersion") ?? string.Empty,
                ["OsEdition"] = sessionEntity.GetString("OsEdition") ?? string.Empty,
                ["OsLanguage"] = sessionEntity.GetString("OsLanguage") ?? string.Empty,
                ["GeoCountry"] = sessionEntity.GetString("GeoCountry") ?? string.Empty,
                ["GeoRegion"] = sessionEntity.GetString("GeoRegion") ?? string.Empty,
                ["GeoCity"] = sessionEntity.GetString("GeoCity") ?? string.Empty,
                ["GeoLoc"] = sessionEntity.GetString("GeoLoc") ?? string.Empty,
                // Always-present counts/flags — mirror Sessions defaults (read side defaults to 0/false).
                ["PlatformScriptCount"] = sessionEntity.GetInt32("PlatformScriptCount") ?? 0,
                ["RemediationScriptCount"] = sessionEntity.GetInt32("RemediationScriptCount") ?? 0,
                // Search-filterable column (rebootCountMin/Max push an OData filter on the index),
                // so it MUST be projected — otherwise a StartedAt-shift full upsert drops it.
                ["RebootCount"] = sessionEntity.GetInt32("RebootCount") ?? 0,
                ["ExcessiveEventsAlerted"] = sessionEntity.GetBoolean("ExcessiveEventsAlerted") ?? false
            };

            // Nullable fields — only written when present.
            var completedAt = sessionEntity.GetDateTimeOffset("CompletedAt")?.UtcDateTime;
            if (completedAt.HasValue)
                indexEntity["CompletedAt"] = EnsureUtc(completedAt.Value);

            var failureReason = sessionEntity.GetString("FailureReason");
            if (!string.IsNullOrEmpty(failureReason))
                indexEntity["FailureReason"] = failureReason;

            var failureSource = sessionEntity.GetString("FailureSource");
            if (!string.IsNullOrEmpty(failureSource))
                indexEntity["FailureSource"] = failureSource;

            // Backend-declared success justification — rendered as the "reconciled" badge in the
            // index-served session list, so it must survive a StartedAt-shift full upsert.
            var reconcileReason = sessionEntity.GetString("ReconcileReason");
            if (!string.IsNullOrEmpty(reconcileReason))
                indexEntity["ReconcileReason"] = reconcileReason;

            // Soft-failure marker — rendered as the amber "completed with issues" badge in the
            // index-served session list, so it must survive a StartedAt-shift full upsert too.
            var espSoftFailure = sessionEntity.GetBoolean("EspSoftFailure");
            if (espSoftFailure == true)
                indexEntity["EspSoftFailure"] = true;
            var completionSource = sessionEntity.GetString("CompletionSource");
            if (!string.IsNullOrEmpty(completionSource))
                indexEntity["CompletionSource"] = completionSource;

            // Device-validation path recorded at registration (ValidatorType name) — index-served
            // session reads must carry it too.
            var validatedBy = sessionEntity.GetString("ValidatedBy");
            if (!string.IsNullOrEmpty(validatedBy))
                indexEntity["ValidatedBy"] = validatedBy;

            // Address the session registered through, and the agent's reason where that was its
            // fallback address — index-served session reads show both.
            var deviceEndpoint = sessionEntity.GetString("DeviceEndpoint");
            if (!string.IsNullOrEmpty(deviceEndpoint))
                indexEntity["DeviceEndpoint"] = deviceEndpoint;
            var endpointFallbackReason = sessionEntity.GetString("EndpointFallbackReason");
            if (!string.IsNullOrEmpty(endpointFallbackReason))
                indexEntity["EndpointFallbackReason"] = endpointFallbackReason;

            // Autopilot registration read at validation — the session list filters by group tag.
            foreach (var col in AutopilotRegistrationColumns)
            {
                if (sessionEntity.TryGetValue(col, out var val) && val is not null)
                    indexEntity[col] = val;
            }

            var failureSnapshotJson = sessionEntity.GetString("FailureSnapshotJson");
            if (!string.IsNullOrEmpty(failureSnapshotJson))
                indexEntity["FailureSnapshotJson"] = failureSnapshotJson;

            // AdminMarkedAction is rendered as the "manual" badge in the dashboard session LIST
            // (index-served), so it belongs in the projection — otherwise a StartedAt-shift full
            // upsert drops it until the next merge.
            var adminMarkedAction = sessionEntity.GetString("AdminMarkedAction");
            if (!string.IsNullOrEmpty(adminMarkedAction))
                indexEntity["AdminMarkedAction"] = adminMarkedAction;

            // Verdict calibration attribution (internal/docs/backend/verdict-calibration.md): the aggregate
            // sweep reads these off the session row, and the index mirror must not drop them on a
            // StartedAt-shift full upsert.
            foreach (var col in new[] { "VerdictPath", "PriorStatus", "PriorVerdictPath" })
            {
                var val = sessionEntity.GetString(col);
                if (!string.IsNullOrEmpty(val))
                    indexEntity[col] = val;
            }

            var durationSeconds = sessionEntity.GetInt32("DurationSeconds");
            if (durationSeconds.HasValue)
                indexEntity["DurationSeconds"] = durationSeconds.Value;

            var diagnosticsBlobName = sessionEntity.GetString("DiagnosticsBlobName");
            if (!string.IsNullOrEmpty(diagnosticsBlobName))
                indexEntity["DiagnosticsBlobName"] = diagnosticsBlobName;

            var diagnosticsBlobDestination = sessionEntity.GetString("DiagnosticsBlobDestination");
            if (!string.IsNullOrEmpty(diagnosticsBlobDestination))
                indexEntity["DiagnosticsBlobDestination"] = diagnosticsBlobDestination;

            var lastEventAt = sessionEntity.GetDateTimeOffset("LastEventAt")?.UtcDateTime;
            if (lastEventAt.HasValue)
                indexEntity["LastEventAt"] = EnsureUtc(lastEventAt.Value);

            // Server-frame ingest stamp (IncrementSessionEventCountAsync merges this on every
            // batch, so the index already carries it) — must be in this superset or a
            // StartedAt-shift full upsert drops it and index-served reads lose the field.
            var lastIngestAt = sessionEntity.GetDateTimeOffset("LastIngestAt")?.UtcDateTime;
            if (lastIngestAt.HasValue)
                indexEntity["LastIngestAt"] = EnsureUtc(lastIngestAt.Value);

            var resumedAt = sessionEntity.GetDateTimeOffset("ResumedAt")?.UtcDateTime;
            if (resumedAt.HasValue)
                indexEntity["ResumedAt"] = EnsureUtc(resumedAt.Value);

            var stalledAt = sessionEntity.GetDateTimeOffset("StalledAt")?.UtcDateTime;
            if (stalledAt.HasValue)
                indexEntity["StalledAt"] = EnsureUtc(stalledAt.Value);

            // Server-clock twins (ingest's tracker while running, the terminal reconcile after).
            foreach (var col in ServerTimeTwinColumns)
            {
                var twin = sessionEntity.GetDateTimeOffset(col)?.UtcDateTime;
                if (twin.HasValue)
                    indexEntity[col] = EnsureUtc(twin.Value);
            }

            // Agent→backend HTTP latency projection (UpdateSessionNetworkLatencyAsync merges
            // these) — must be in this superset or a StartedAt-shift full upsert drops them.
            var avgApiLatencyMs = sessionEntity.GetDouble("AvgApiLatencyMs");
            if (avgApiLatencyMs.HasValue)
                indexEntity["AvgApiLatencyMs"] = avgApiLatencyMs.Value;

            var apiRequestCount = sessionEntity.GetInt32("ApiRequestCount");
            if (apiRequestCount.HasValue)
                indexEntity["ApiRequestCount"] = apiRequestCount.Value;

            // Connection-type projection (UpdateSessionConnectionTypeAsync merges this) —
            // must be in this superset or a StartedAt-shift full upsert drops it.
            var connectionType = sessionEntity.GetString("ConnectionType");
            if (!string.IsNullOrEmpty(connectionType))
                indexEntity["ConnectionType"] = connectionType;

            // Network of the location (UpdateSessionGeoAsync merges these) — the session search
            // reads it from the index, so a StartedAt-shift full upsert must keep it.
            foreach (var col in new[] { "GeoAsn", "GeoAsOrg" })
            {
                var val = sessionEntity.GetString(col);
                if (!string.IsNullOrEmpty(val))
                    indexEntity[col] = val;
            }

            // Block record (RecordSessionBlockAsync merges it): the session list renders the
            // Blocked pill from it, so a StartedAt-shift full upsert must keep it.
            foreach (var col in SessionBlockDateColumns)
            {
                var at = sessionEntity.GetDateTimeOffset(col)?.UtcDateTime;
                if (at.HasValue)
                    indexEntity[col] = EnsureUtc(at.Value);
            }
            foreach (var col in SessionBlockStringColumns)
            {
                var val = sessionEntity.GetString(col);
                if (!string.IsNullOrEmpty(val))
                    indexEntity[col] = val;
            }
            foreach (var col in SessionBlockCountColumns)
            {
                var val = sessionEntity.GetInt32(col);
                if (val.HasValue)
                    indexEntity[col] = val.Value;
            }

            return indexEntity;
        }

        /// <summary>
        /// Merges specific changed fields into the SessionsIndex entry.
        /// Used by Merge-mode update methods to keep the index in sync without full entity rewrite.
        /// </summary>
        private async Task MergeSessionIndexAsync(string tenantId, string indexRowKey, TableEntity fieldsToMerge)
        {
            if (string.IsNullOrEmpty(indexRowKey))
                return;

            try
            {
                var indexTableClient = _tableServiceClient.GetTableClient(Constants.TableNames.SessionsIndex);
                var indexUpdate = new TableEntity(tenantId, indexRowKey);

                foreach (var kvp in fieldsToMerge)
                {
                    if (kvp.Key == "odata.etag" || kvp.Key == "PartitionKey" || kvp.Key == "RowKey" || kvp.Key == "Timestamp")
                        continue;
                    // Primary-only columns (e.g. ServerTimeState) ride along in the session update
                    // but never reach the index.
                    if (SessionIndexFieldManifest.IsPrimaryOnly(kvp.Key))
                        continue;
                    indexUpdate[kvp.Key] = kvp.Value;
                }

                // Fail-soft drift guard: a merged field missing from the manifest (and thus
                // from BuildSessionIndexEntity) is silently dropped on the next StartedAt-shift
                // full rebuild — the recurring drift bug. Write it anyway, but surface the gap.
                var nonManifestKeys = SessionIndexFieldManifest.FindNonManifestKeys(indexUpdate);
                if (nonManifestKeys.Count > 0)
                {
                    _logger.LogWarning(
                        "SessionsIndex merge for {TenantId}/{IndexRowKey} writes field(s) outside SessionIndexFieldManifest: {Fields} — add them to the manifest + BuildSessionIndexEntity or a full rebuild will drop them",
                        tenantId, indexRowKey, string.Join(", ", nonManifestKeys));
                }

                await indexTableClient.UpdateEntityAsync(indexUpdate, ETag.All, TableUpdateMode.Merge);
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                // Benign race: the SessionsIndex row doesn't exist yet (merge runs before the full
                // upsert that creates it, e.g. a session predating the index dual-write / awaiting
                // backfill). The next full-upsert path rebuilds the row. Downgrade to Debug so it
                // doesn't pollute the exceptions table as a tracked error.
                _logger.LogDebug("Session index merge skipped (row not found yet) for {TenantId}/{IndexRowKey}", tenantId, indexRowKey);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to merge session index for {TenantId}/{IndexRowKey}", tenantId, indexRowKey);
            }
        }

        /// <summary>
        /// Upper bound for how far the earliest-event timestamp may sit BEFORE the session's
        /// current StartedAt and still be trusted as the new session anchor. Legitimate cases
        /// (events ingested before registration, agent bootstrapping mid-ESP and replaying
        /// accumulated IME log lines) are minutes to at most ~an hour. Anything beyond is a
        /// skewed source timestamp — session df1fcf47: ONE do_telemetry event whose OccurredUtc
        /// inherited a tz-shifted IME log line 8h in the past re-anchored StartedAt and inflated
        /// DurationSeconds from ~1h16m to 8h15m. The agent accepts source timestamps up to 24h
        /// old by design (replay timeline fidelity), so the session anchor needs its own,
        /// much tighter plausibility window.
        /// </summary>
        internal static readonly TimeSpan MaxStartedAtBackwardShift = TimeSpan.FromHours(2);

        /// <summary>
        /// Returns <paramref name="earliestEventTimestamp"/> when it is a plausible session
        /// anchor (missing anchor, forward-in-time, or backward within
        /// <see cref="MaxStartedAtBackwardShift"/>), null when the backward shift is implausible.
        /// Mutation sites MUST apply this before BOTH the StartedAt alignment and the
        /// SyncSessionIndexAsync call — the index derives its shift-vs-merge decision from the
        /// same comparison, so feeding it the unsanitized value would move the index RowKey
        /// while the session row keeps its anchor. The rejected event itself stays in the
        /// timeline; only the anchor refuses to follow it.
        /// </summary>
        private DateTime? SanitizeEarliestEventTimestamp(
            DateTime? earliestEventTimestamp, DateTime currentStartedAt, string sessionId)
        {
            if (!earliestEventTimestamp.HasValue || currentStartedAt == DateTime.MaxValue)
                return earliestEventTimestamp;

            var backwardShift = currentStartedAt - earliestEventTimestamp.Value;
            if (backwardShift <= MaxStartedAtBackwardShift)
                return earliestEventTimestamp;

            _logger.LogWarning(
                "Session {SessionId}: earliest event timestamp {EarliestEventTimestamp:o} is {ShiftHours:F1}h before StartedAt {StartedAt:o} — backward shift rejected as skewed source timestamp",
                sessionId, earliestEventTimestamp.Value, backwardShift.TotalHours, currentStartedAt);
            return null;
        }

        /// <summary>
        /// Centralizes the SessionsIndex dual-write decision shared by the session-mutation paths
        /// (UpdateSessionStatusAsync normal + ETag force-write, IncrementSessionEventCountAsync): when
        /// an earlier event shifted StartedAt the index RowKey (inverted ticks) changes, so rebuild the
        /// row via a full upsert (delete-old + create-new); otherwise merge just the changed fields,
        /// resolving the IndexRowKey from the already-read session entity with a StartedAt fallback.
        /// </summary>
        /// <param name="sessionEntity">the session row already read on the mutation path (source of IndexRowKey / StartedAt fallback).</param>
        /// <param name="mergeFields">the changed-field entity to merge when StartedAt did NOT shift.</param>
        /// <param name="currentStartedAt">the session's current StartedAt (pre-shift).</param>
        /// <param name="earliestEventTimestamp">earliest observed event time; a value &lt; currentStartedAt means StartedAt shifted.</param>
        private async Task SyncSessionIndexAsync(
            string tenantId,
            string sessionId,
            TableEntity sessionEntity,
            TableEntity mergeFields,
            DateTime currentStartedAt,
            DateTime? earliestEventTimestamp)
        {
            if (earliestEventTimestamp.HasValue && earliestEventTimestamp.Value < currentStartedAt)
            {
                // StartedAt shifted — recompute IndexRowKey via full upsert (delete-old + create-new).
                var sessionsClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);
                var fullEntity = (await sessionsClient.GetEntityAsync<TableEntity>(tenantId, sessionId)).Value;
                await UpsertSessionIndexAsync(fullEntity, earliestEventTimestamp.Value);
            }
            else
            {
                var indexRowKey = sessionEntity.GetString("IndexRowKey");

                // Fallback: if IndexRowKey was lost (e.g. StoreSessionAsync Replace race), compute it
                // from StartedAt + SessionId so the index still gets updated.
                if (string.IsNullOrEmpty(indexRowKey))
                {
                    var sessionStartedAt = sessionEntity.GetDateTimeOffset("StartedAt")?.UtcDateTime;
                    if (sessionStartedAt.HasValue)
                    {
                        indexRowKey = ComputeIndexRowKey(sessionStartedAt.Value, sessionId);
                        _logger.LogWarning("Session {SessionId}: IndexRowKey was null, computed fallback from StartedAt", sessionId);
                    }
                }

                await MergeSessionIndexAsync(tenantId, indexRowKey, mergeFields);
            }
        }

        /// <summary>
        /// Maps an index entity (from SessionsIndex table) to SessionSummary.
        /// The key difference from the primary-table mapping: SessionId comes from a stored property
        /// instead of RowKey (which contains the inverted-tick key in the index).
        /// </summary>
        // internal (not private) so SessionStatsProjectionEquivalenceTests can pin that a row
        // carrying only SessionStatsProjection maps to the same stat-relevant fields as a full row.
        internal SessionSummary MapIndexEntityToSessionSummary(TableEntity entity)
            => MapToSessionSummary(entity, entity.GetString("SessionId") ?? ExtractSessionIdFromIndexRowKey(entity.RowKey));

        // ===== SESSION MANAGEMENT METHODS =====

        /// <summary>
        /// Ensures a DateTime value has DateTimeKind.Utc before writing to Azure Table Storage.
        /// The Azure Data Tables SDK throws NotSupportedException for DateTime values with Kind=Local.
        /// This guards against timestamps that lost their UTC kind during JSON round-trips (e.g. agent spool).
        /// </summary>
        private static DateTime EnsureUtc(DateTime dt) => dt.Kind switch
        {
            DateTimeKind.Utc => dt,
            DateTimeKind.Local => dt.ToUniversalTime(),
            _ => DateTime.SpecifyKind(dt, DateTimeKind.Utc) // Unspecified: assume UTC
        };

        /// <summary>
        /// Azure Table Storage limits string properties to 64KB (32K UTF-16 chars). Events are
        /// truncated rather than chunked; the bound is shared with <see cref="TableStorageChunking"/>.
        /// </summary>
        private const int MaxTableStorageStringLength = TableStorageChunking.MaxPropertyChars;

        private string TruncateForTableStorage(string value, string propertyName, string eventId)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= MaxTableStorageStringLength)
                return value;

            _logger.LogWarning("Truncating {PropertyName} for event {EventId}: {OriginalLength} chars -> {MaxLength} chars",
                propertyName, eventId, value.Length, MaxTableStorageStringLength);

            return value.Substring(0, MaxTableStorageStringLength) + "... [truncated]";
        }

        /// <summary>
        /// The <see cref="AutopilotRegistration"/> columns. Declared before
        /// <see cref="RegistrationOwnedColumns"/>, which includes them (static initializers of one file
        /// run in textual order).
        /// </summary>
        internal static readonly string[] AutopilotRegistrationColumns =
        {
            "AutopilotDeviceId", "AutopilotGroupTag", "AutopilotPurchaseOrderId", "AutopilotDisplayName", "AutopilotUserAssigned",
        };

        /// <summary>
        /// Columns <see cref="StoreSessionAsync"/> writes under its own rules: taken from the
        /// registration, derived from the existing row (sticky flags, earliest StartedAt, preserved
        /// counters and verdict), or re-stamped from the fresh read (cascade lock, owner, server time,
        /// the terminal tuple only while the status is terminal). Every other Sessions column rides
        /// through the Replace from the fresh read (<see cref="CarriedColumns"/>), so a column a Merge
        /// writer adds later survives an agent restart by default. A column that must reset on
        /// re-registration belongs here, together with its rule in <see cref="StoreSessionAsync"/>.
        /// </summary>
        internal static readonly string[] RegistrationOwnedColumns = new[]
        {
            "SerialNumber", "Manufacturer", "Model", "DeviceName",
            "OsName", "OsBuild", "OsDisplayVersion", "OsEdition", "OsLanguage",
            "IsUserDriven", "AgentVersion",
            "IsPreProvisioned", "IsHybridJoin", "IsSelfDeployingProfile", "IsCloudPc", "EnrollmentType",
            "StartedAt", "Status", "CurrentPhase", "EventCount",
            "PlatformScriptCount", "RemediationScriptCount", "RebootCount",
            "CompletedAt", "FailureReason", "ReconcileReason", "DurationSeconds",
            "VerdictPath", "PriorStatus", "PriorVerdictPath", "ValidatedBy", "DeviceEndpoint", "EndpointFallbackReason",
            "LastEventAt", "ResumedAt", "StalledAt",
            "DiagnosticsBlobName", "DiagnosticsBlobDestination",
            "GeoCountry", "GeoRegion", "GeoCity", "GeoLoc", "ConnectionType",
            "IndexRowKey",
            "DeletionState", "PendingDeletionManifestId",
            SessionOwner.Columns.Kind, SessionOwner.Columns.Thumbprint, SessionOwner.Columns.DeviceId,
            SessionOwner.Columns.BootstrapCode, SessionOwner.Columns.Serial, SessionOwner.Columns.BoundAt,
            ServerTimeStateColumn, StartedAtServerColumn, ResumedAtServerColumn, CompletedAtServerColumn,
            "FailureSnapshotJson", "FailureSource", "AdminMarkedAction", "EspSoftFailure", "CompletionSource",
        }.Concat(AutopilotRegistrationColumns).ToArray();

        /// <summary>
        /// The declared Sessions columns (index manifest plus primary-only) that
        /// <see cref="StoreSessionAsync"/> does not own: copied verbatim from the fresh read into the
        /// Replace. Columns outside the manifest are not carried — the manifest is the column catalog.
        /// </summary>
        internal static readonly string[] CarriedColumns = SessionIndexFieldManifest.All
            .Concat(SessionIndexFieldManifest.PrimaryOnly)
            .Except(RegistrationOwnedColumns, StringComparer.Ordinal)
            .ToArray();

        /// <summary>
        /// Copies <see cref="CarriedColumns"/> from <paramref name="fresh"/> onto the Replace entity.
        /// Runs once per CAS attempt: the columns carried by the previous attempt are removed first, so
        /// a retry carries the values of its own fresh read, never a stale one.
        /// </summary>
        internal static void CarryUnownedColumns(TableEntity target, TableEntity? fresh, HashSet<string> carriedByLastAttempt)
        {
            foreach (var column in carriedByLastAttempt)
                target.Remove(column);
            carriedByLastAttempt.Clear();
            if (fresh == null)
                return;

            foreach (var column in CarriedColumns)
            {
                if (fresh.TryGetValue(column, out var value) && value is not null)
                {
                    target[column] = value;
                    carriedByLastAttempt.Add(column);
                }
            }
        }

        /// <summary>
        /// Writes the <see cref="AutopilotRegistrationColumns"/>: a registration read during this request
        /// replaces the stored set whole, so a group tag removed in Intune clears the column; without one
        /// (another validator admitted the device, or validation is off) the values of the fresh read stay.
        /// Runs once per CAS attempt, like <see cref="CarryUnownedColumns"/>.
        /// </summary>
        internal static void ApplyAutopilotRegistration(TableEntity target, AutopilotRegistration? registration, TableEntity? fresh)
        {
            foreach (var column in AutopilotRegistrationColumns)
                target.Remove(column);

            if (registration == null)
            {
                if (fresh == null)
                    return;
                foreach (var column in AutopilotRegistrationColumns)
                {
                    if (fresh.TryGetValue(column, out var value) && value is not null)
                        target[column] = value;
                }
                return;
            }

            if (!string.IsNullOrEmpty(registration.DeviceId))
                target["AutopilotDeviceId"] = registration.DeviceId;
            if (!string.IsNullOrEmpty(registration.GroupTag))
                target["AutopilotGroupTag"] = registration.GroupTag;
            if (!string.IsNullOrEmpty(registration.PurchaseOrderId))
                target["AutopilotPurchaseOrderId"] = registration.PurchaseOrderId;
            if (!string.IsNullOrEmpty(registration.DisplayName))
                target["AutopilotDisplayName"] = registration.DisplayName;
            target["AutopilotUserAssigned"] = registration.UserAssigned;
        }

        /// <summary>
        /// Stores a session registration. A re-registration rewrites the row with Replace: the
        /// <see cref="RegistrationOwnedColumns"/> follow their rules below, every other declared
        /// column is carried from the fresh read (<see cref="CarryUnownedColumns"/>).
        /// </summary>
        /// <param name="registration">Agent-supplied registration.</param>
        /// <param name="serverFacts">What the backend established about the device: the admitting validator, the Autopilot registration it read and the address the request arrived at.</param>
        /// <param name="ownerToStamp">
        /// SESSION-OWNER-BINDING: the device identity to bind the row to, decided by
        /// <c>SessionOwnershipPolicy</c> (fresh bind, legacy claim, rebind). Null preserves whatever
        /// owner the row already carries — the Replace below must never blank it.
        /// </param>
        public async Task<bool> StoreSessionAsync(SessionRegistration registration, SessionServerFacts serverFacts, SessionOwner? ownerToStamp = null)
        {
            SecurityValidator.EnsureValidGuid(registration.TenantId, "TenantId");
            SecurityValidator.EnsureValidGuid(registration.SessionId, "SessionId");

            try
            {
                // Ownership claim FIRST, before any Sessions/SessionsIndex write: the sessionId →
                // tenantId lookup is first-writer-wins. A registration whose sessionId is already
                // mapped to another tenant is refused here (SessionTenantConflictException → 409),
                // so no tenant can poison the cross-tenant resolver and no foreign-owned sessionId
                // ever gets a row in the caller's tenant. Not fail-soft: without the claim the
                // session must not exist.
                await ClaimSessionTenantLookupAsync(registration.SessionId, registration.TenantId);

                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);

                // If the agent restarts with the same session ID, preserve timeline/progress fields
                // from the existing session row instead of resetting them to "fresh start".
                DateTime startedAt = registration.StartedAt;
                int currentPhase = (int)EnrollmentPhase.Start;
                string status = SessionStatus.InProgress.ToString();
                int eventCount = 0;
                // Cumulative script counters are maintained incrementally by IncrementSessionEventCountAsync.
                // They MUST survive re-registration — the Replace below would otherwise zero them on every
                // agent restart, undercounting scripts run before the restart and drifting Sessions vs. SessionsIndex.
                int platformScriptCount = 0;
                int remediationScriptCount = 0;
                // RebootCount is a cumulative counter maintained by IncrementSessionEventCountAsync.
                // It MUST survive re-registration — and a reboot is the very thing that triggers a
                // fresh agent registration, so a Replace that zeroed it would lose the in-flight count
                // every time it matters most. (The terminal recount would still self-correct the final
                // value, but the live value must not regress mid-enrollment.)
                int rebootCount = 0;
                DateTime? completedAt = null;
                string failureReason = string.Empty;
                string reconcileReason = string.Empty;
                string validatedBy = string.Empty;
                string deviceEndpoint = string.Empty;
                string endpointFallbackReason = string.Empty;
                bool isPreProvisioned = registration.IsPreProvisioned;
                bool isHybridJoin = registration.IsHybridJoin;
                bool isSelfDeployingProfile = registration.IsSelfDeployingProfile;
                bool isCloudPc = registration.IsCloudPc;
                // Sticky-v2 (not plain preserve): EnrollmentRegistryDetector defaults to "v1"
                // whenever the AutopilotSettings key is momentarily unreadable, so a
                // re-registration after such a degraded read must not downgrade an
                // already-observed Device Preparation session back to v1.
                string enrollmentType = registration.EnrollmentType ?? "v1";
                DateTime? lastEventAt = null;
                int? durationSeconds = null;
                string? diagnosticsBlobName = null;
                string? diagnosticsBlobDestination = null;
                DateTime? resumedAt = null;
                DateTime? stalledAt = null;
                string geoCountry = string.Empty;
                string geoRegion = string.Empty;
                string geoCity = string.Empty;
                string geoLoc = string.Empty;
                string? connectionType = null;
                string? existingIndexRowKey = null;
                // PR3: cascade-delete state-machine columns. Re-registration MUST preserve
                // these — losing them would silently clear the lock and let the agent's writes
                // race the in-flight cascade. Empty/null is fine on first registration.
                string? existingDeletionState = null;
                string? existingPendingDeletionManifestId = null;
                // Verdict calibration: a fresh row's status comes from registration itself; a
                // re-registration preserves the path that produced the (non-terminal) status it
                // keeps, and the prior-verdict pair, so the Replace never blanks the attribution.
                string verdictPath = VerdictPaths.RegisterNew;
                string? priorStatus = null;
                string? priorVerdictPath = null;
                // SESSION-OWNER-BINDING: preserved verbatim through the Replace unless the caller
                // hands in a new owner (bind / claim / rebind). Ingest may stamp these via Merge
                // (UpdateSessionOwnerAsync) — the CAS re-read below re-applies the fresh values.
                SessionOwner? existingOwner = null;

                try
                {
                    var existing = await tableClient.GetEntityAsync<TableEntity>(registration.TenantId, registration.SessionId);
                    var existingEntity = existing.Value;
                    existingOwner = SessionOwnershipPolicy.FromRow(existingEntity);

                    var existingStartedAt = existingEntity.GetDateTimeOffset("StartedAt")?.UtcDateTime;
                    if (existingStartedAt.HasValue && existingStartedAt.Value < startedAt)
                        startedAt = existingStartedAt.Value;

                    currentPhase = existingEntity.GetInt32("CurrentPhase") ?? currentPhase;
                    status = existingEntity.GetString("Status") ?? status;
                    eventCount = existingEntity.GetInt32("EventCount") ?? eventCount;
                    platformScriptCount = existingEntity.GetInt32("PlatformScriptCount") ?? platformScriptCount;
                    remediationScriptCount = existingEntity.GetInt32("RemediationScriptCount") ?? remediationScriptCount;
                    rebootCount = existingEntity.GetInt32("RebootCount") ?? rebootCount;
                    completedAt = existingEntity.GetDateTimeOffset("CompletedAt")?.UtcDateTime;
                    failureReason = existingEntity.GetString("FailureReason") ?? string.Empty;
                    reconcileReason = existingEntity.GetString("ReconcileReason") ?? string.Empty;
                    validatedBy = existingEntity.GetString("ValidatedBy") ?? string.Empty;
                    deviceEndpoint = existingEntity.GetString("DeviceEndpoint") ?? string.Empty;
                    endpointFallbackReason = existingEntity.GetString("EndpointFallbackReason") ?? string.Empty;

                    // Preserve fields set by Merge-mode updates (SetSessionPreProvisionedAsync,
                    // UpdateSessionStatusAsync, UpdateSessionDiagnosticsBlobAsync) that would
                    // otherwise be lost by the UpsertEntity (Replace) below.
                    isPreProvisioned = existingEntity.GetBoolean("IsPreProvisioned") ?? isPreProvisioned;
                    isHybridJoin = existingEntity.GetBoolean("IsHybridJoin") ?? isHybridJoin;
                    // Sticky-true OR (not plain preserve): a re-registration after a boot where
                    // the Autopilot policy cache was momentarily unreadable must not pin the
                    // self-deploying marker to false forever — once observed true, it stays true.
                    isSelfDeployingProfile = (existingEntity.GetBoolean("IsSelfDeployingProfile") ?? false) || isSelfDeployingProfile;
                    // Same sticky-true OR: the W365 markers are read at boot; a transient
                    // registry/service hiccup on a later re-registration must not clear an
                    // already-observed Cloud PC fact.
                    isCloudPc = (existingEntity.GetBoolean("IsCloudPc") ?? false) || isCloudPc;
                    // Sticky-v2 (same contract as the booleans above): once observed "v2",
                    // the enrollment rail stays "v2".
                    if (string.Equals(existingEntity.GetString("EnrollmentType"), "v2", StringComparison.OrdinalIgnoreCase))
                        enrollmentType = "v2";
                    lastEventAt = existingEntity.GetDateTimeOffset("LastEventAt")?.UtcDateTime;
                    durationSeconds = existingEntity.GetInt32("DurationSeconds");
                    diagnosticsBlobName = existingEntity.GetString("DiagnosticsBlobName");
                    diagnosticsBlobDestination = existingEntity.GetString("DiagnosticsBlobDestination");
                    resumedAt = existingEntity.GetDateTimeOffset("ResumedAt")?.UtcDateTime;
                    stalledAt = existingEntity.GetDateTimeOffset("StalledAt")?.UtcDateTime;
                    geoCountry = existingEntity.GetString("GeoCountry") ?? string.Empty;
                    geoRegion = existingEntity.GetString("GeoRegion") ?? string.Empty;
                    geoCity = existingEntity.GetString("GeoCity") ?? string.Empty;
                    geoLoc = existingEntity.GetString("GeoLoc") ?? string.Empty;
                    connectionType = existingEntity.GetString("ConnectionType");
                    existingIndexRowKey = existingEntity.GetString("IndexRowKey");
                    existingDeletionState = existingEntity.GetString("DeletionState");
                    existingPendingDeletionManifestId = existingEntity.GetString("PendingDeletionManifestId");
                    verdictPath = existingEntity.GetString("VerdictPath") ?? verdictPath;
                    priorStatus = existingEntity.GetString("PriorStatus");
                    priorVerdictPath = existingEntity.GetString("PriorVerdictPath");

                    // Guard: never regress a terminal status (Succeeded/Failed) back to InProgress.
                    // StoreSessionAsync uses UpsertEntity (Replace mode) which overwrites all fields.
                    // If UpdateSessionStatusAsync set Status=Succeeded between this read and the write
                    // below (TOCTOU race), the Replace would silently revert the terminal status.
                    // Terminal states are authoritative and irreversible — preserve them unconditionally.
                    if (status == SessionStatus.Succeeded.ToString() || status == SessionStatus.Failed.ToString())
                    {
                        _logger.LogInformation($"Session {registration.SessionId} already in terminal state '{status}', preserving during re-registration");
                    }
                    // WhiteGlove resumption: if the existing session was in Pending state,
                    // this re-registration means the user has received the device and booted it.
                    // Transition back to InProgress for Part 2 of enrollment.
                    else if (status == SessionStatus.Pending.ToString())
                    {
                        _logger.LogInformation($"Session {registration.SessionId} resuming from Pending (WhiteGlove Part 2)");
                        status = SessionStatus.InProgress.ToString();
                        verdictPath = VerdictPaths.RegisterWhiteGloveResume;
                        // Store ResumedAt as fallback if whiteglove_resumed event hasn't set it yet
                        if (!resumedAt.HasValue)
                            resumedAt = registration.StartedAt;
                    }
                }
                catch (RequestFailedException ex) when (ex.Status == 404)
                {
                    // New session row - use defaults above.
                }

                // If events were ingested before session registration succeeded, align StartedAt
                // with the earliest event we already have for this session (plausibility-guarded:
                // a skewed source timestamp must not pre-poison the anchor at registration).
                var earliestEventTimestamp = SanitizeEarliestEventTimestamp(
                    await GetEarliestSessionEventTimestampAsync(registration.TenantId, registration.SessionId),
                    startedAt, registration.SessionId);
                if (earliestEventTimestamp.HasValue && earliestEventTimestamp.Value < startedAt)
                {
                    startedAt = earliestEventTimestamp.Value;
                }

                var entity = new TableEntity(registration.TenantId, registration.SessionId)
                {
                    ["SerialNumber"] = registration.SerialNumber ?? string.Empty,
                    ["Manufacturer"] = registration.Manufacturer ?? string.Empty,
                    ["Model"] = registration.Model ?? string.Empty,
                    ["DeviceName"] = registration.DeviceName ?? string.Empty,
                    ["OsName"] = registration.OsName ?? string.Empty,
                    ["OsBuild"] = registration.OsBuild ?? string.Empty,
                    ["OsDisplayVersion"] = registration.OsDisplayVersion ?? string.Empty,
                    ["OsEdition"] = registration.OsEdition ?? string.Empty,
                    ["OsLanguage"] = registration.OsLanguage ?? string.Empty,
                    ["IsUserDriven"] = registration.IsUserDriven,
                    ["IsPreProvisioned"] = isPreProvisioned,
                    ["IsHybridJoin"] = isHybridJoin,
                    ["IsSelfDeployingProfile"] = isSelfDeployingProfile,
                    ["IsCloudPc"] = isCloudPc,
                    ["StartedAt"] = EnsureUtc(startedAt),
                    ["AgentVersion"] = registration.AgentVersion ?? string.Empty,
                    ["EnrollmentType"] = enrollmentType,
                    ["CurrentPhase"] = currentPhase,
                    ["Status"] = status,
                    ["EventCount"] = eventCount,
                    ["PlatformScriptCount"] = platformScriptCount,
                    ["RemediationScriptCount"] = remediationScriptCount,
                    ["RebootCount"] = rebootCount
                };

                if (completedAt.HasValue)
                    entity["CompletedAt"] = EnsureUtc(completedAt.Value);

                if (!string.IsNullOrWhiteSpace(failureReason))
                    entity["FailureReason"] = failureReason;

                if (!string.IsNullOrWhiteSpace(reconcileReason))
                    entity["ReconcileReason"] = reconcileReason;

                entity["VerdictPath"] = verdictPath;
                if (!string.IsNullOrWhiteSpace(priorStatus))
                    entity["PriorStatus"] = priorStatus;
                if (!string.IsNullOrWhiteSpace(priorVerdictPath))
                    entity["PriorVerdictPath"] = priorVerdictPath;

                // Latest non-Unknown validation wins: a Bootstrap-registered session that later
                // re-registers under cert auth upgrades to the cert-path validator; an Unknown
                // result (device validation disabled for the tenant) preserves whatever an
                // earlier registration recorded.
                if (serverFacts.ValidatedBy != ValidatorType.Unknown)
                    validatedBy = serverFacts.ValidatedBy.ToString();
                if (!string.IsNullOrWhiteSpace(validatedBy))
                    entity["ValidatedBy"] = validatedBy;

                // The address of the latest registration wins: an agent that restarts and reaches
                // the backend through another address moves the value. A registration that names
                // none keeps what an earlier one recorded. The agent's reason for using its
                // fallback address belongs to the registration that named the address and moves
                // with it: a registration with an address and no reason removes the stored one.
                if (!string.IsNullOrWhiteSpace(serverFacts.DeviceEndpoint))
                {
                    deviceEndpoint = serverFacts.DeviceEndpoint;
                    endpointFallbackReason = registration.EndpointFallbackReason ?? string.Empty;
                }
                if (!string.IsNullOrWhiteSpace(deviceEndpoint))
                    entity["DeviceEndpoint"] = deviceEndpoint;
                if (!string.IsNullOrWhiteSpace(endpointFallbackReason))
                    entity["EndpointFallbackReason"] = endpointFallbackReason;

                if (lastEventAt.HasValue)
                    entity["LastEventAt"] = EnsureUtc(lastEventAt.Value);

                if (durationSeconds.HasValue)
                    entity["DurationSeconds"] = durationSeconds.Value;

                if (!string.IsNullOrWhiteSpace(diagnosticsBlobName))
                    entity["DiagnosticsBlobName"] = diagnosticsBlobName;

                if (!string.IsNullOrWhiteSpace(diagnosticsBlobDestination))
                    entity["DiagnosticsBlobDestination"] = diagnosticsBlobDestination;

                if (resumedAt.HasValue)
                    entity["ResumedAt"] = EnsureUtc(resumedAt.Value);

                if (stalledAt.HasValue)
                    entity["StalledAt"] = EnsureUtc(stalledAt.Value);

                if (!string.IsNullOrEmpty(geoCountry))
                    entity["GeoCountry"] = geoCountry;
                if (!string.IsNullOrEmpty(geoRegion))
                    entity["GeoRegion"] = geoRegion;
                if (!string.IsNullOrEmpty(geoCity))
                    entity["GeoCity"] = geoCity;
                if (!string.IsNullOrEmpty(geoLoc))
                    entity["GeoLoc"] = geoLoc;

                // Merge-mode field (UpdateSessionConnectionTypeAsync) — preserve through the
                // Replace; the agent re-emits network_interface_info after restart, but the
                // value must not be lost in the window until it does.
                if (!string.IsNullOrEmpty(connectionType))
                    entity["ConnectionType"] = connectionType;

                // Preserve IndexRowKey through the Replace so that:
                // 1. Concurrent UpdateSessionStatusAsync calls can find it (prevents index stale-status)
                // 2. UpsertSessionIndexAsync can detect and delete old index entries when startedAt shifts
                if (!string.IsNullOrEmpty(existingIndexRowKey))
                    entity["IndexRowKey"] = existingIndexRowKey;

                if (ownerToStamp != null)
                    SessionOwnershipPolicy.ApplyTo(entity, ownerToStamp);
                else if (existingOwner != null)
                    SessionOwnershipPolicy.ApplyTo(entity, existingOwner);

                // PR3 (codex round 2 follow-up): ETag-bound CAS write loop. The plain
                // UpsertEntity (Replace) had a TOCTOU race against the cascade-delete producer:
                // (T1) StoreSessionAsync reads row → DeletionState=None, captures preserved fields.
                // (T2) Producer concurrently CAS-es None → Preparing.
                // (T3) StoreSessionAsync writes Replace → silently clobbers DeletionState=Preparing.
                // ETag-bound UpdateEntity makes T3 fail with 412 instead, the loop re-reads the
                // fresh row (now DeletionState=Preparing), re-stamps the cascade-lock columns
                // onto our entity, and retries. The initial-read extract above is preserved as a
                // best-effort hint; the per-iteration fresh read is what actually wins the race.
                const int MaxStoreSessionCasAttempts = 5;
                var carriedByLastAttempt = new HashSet<string>(StringComparer.Ordinal);
                for (var casAttempt = 0; ; casAttempt++)
                {
                    Azure.ETag? freshEtag = null;
                    TableEntity? freshEntity = null;
                    try
                    {
                        // The whole row: the rules below re-stamp the cascade lock, the owner, the server
                        // time and a just-landed terminal tuple from it, and every column the registration
                        // does not own is carried from it (CarryUnownedColumns).
                        var freshResponse = await tableClient.GetEntityAsync<TableEntity>(
                            registration.TenantId, registration.SessionId);
                        freshEtag = freshResponse.Value.ETag;
                        freshEntity = freshResponse.Value;
                    }
                    catch (RequestFailedException ex) when (ex.Status == 404)
                    {
                        // Row was deleted between the initial extract above and now (cascade
                        // tombstone happened, or maintenance cleanup raced). Fall through to
                        // AddEntity — re-creates the row from registration data only.
                    }

                    // Stamp cascade-lock columns from the FRESH read so the Replace below
                    // doesn't silently clear them. This kicks in even when the initial read
                    // saw None and the producer transitioned to Preparing in between.
                    if (ownerToStamp == null && freshEntity != null)
                    {
                        var freshOwner = SessionOwnershipPolicy.FromRow(freshEntity);
                        if (freshOwner != null)
                            SessionOwnershipPolicy.ApplyTo(entity, freshOwner);
                    }

                    // Server-time tracker + twins: written only by ingest and the terminal reconcile,
                    // and the agent's first upload often races its registration (a WhiteGlove Part 2
                    // agent_started above all) — carry the FRESH values verbatim through the Replace.
                    foreach (var col in ServerTimeTwinColumns.Append(ServerTimeStateColumn))
                    {
                        if (freshEntity != null && freshEntity.TryGetValue(col, out var val) && val is not null)
                            entity[col] = val;
                        else
                            entity.Remove(col);
                    }

                    var freshDeletionState = freshEntity?.GetString("DeletionState");
                    var freshPendingDeletionManifestId = freshEntity?.GetString("PendingDeletionManifestId");
                    if (!string.IsNullOrEmpty(freshDeletionState))
                        entity["DeletionState"] = freshDeletionState;
                    else if (!string.IsNullOrEmpty(existingDeletionState))
                        entity["DeletionState"] = existingDeletionState;
                    if (!string.IsNullOrEmpty(freshPendingDeletionManifestId))
                        entity["PendingDeletionManifestId"] = freshPendingDeletionManifestId;
                    else if (!string.IsNullOrEmpty(existingPendingDeletionManifestId))
                        entity["PendingDeletionManifestId"] = existingPendingDeletionManifestId;

                    // Guard the fresh-read window against a just-landed terminal. The initial-read
                    // guard at the top only sees the status as of the FIRST read; a terminal verdict
                    // (Succeeded/Failed/Incomplete — e.g. maintenance setting Incomplete, or a late
                    // completion setting Succeeded) can land between that read and this ETag-bound
                    // Replace. Without this the Replace would silently regress the terminal back to the
                    // stale registration status (and lose its completion/failure tuple). Terminal states
                    // are authoritative and irreversible — re-stamp the fresh terminal tuple verbatim so
                    // re-registration can never revert them (parity with IsTerminalTransitionAllowed).
                    var freshStatus = freshEntity?.GetString("Status");
                    if (freshStatus == SessionStatus.Succeeded.ToString()
                        || freshStatus == SessionStatus.Failed.ToString()
                        || freshStatus == SessionStatus.Incomplete.ToString())
                    {
                        entity["Status"] = freshStatus;
                        foreach (var col in new[] { "CurrentPhase", "CompletedAt", "FailureReason", "ReconcileReason", "FailureSnapshotJson", "FailureSource", "AdminMarkedAction", "DurationSeconds", "EspSoftFailure", "CompletionSource", "VerdictPath", "PriorStatus", "PriorVerdictPath" })
                        {
                            if (freshEntity!.TryGetValue(col, out var val) && val is not null)
                                entity[col] = val;
                            else
                                entity.Remove(col); // absent on the fresh terminal row → don't carry a stale value through the Replace
                        }
                        _logger.LogInformation($"Session {registration.SessionId}: terminal '{freshStatus}' landed during re-registration, preserving it over the Replace");
                    }

                    CarryUnownedColumns(entity, freshEntity, carriedByLastAttempt);
                    ApplyAutopilotRegistration(entity, serverFacts.AutopilotRegistration, freshEntity);

                    try
                    {
                        if (freshEtag.HasValue)
                        {
                            await tableClient.UpdateEntityAsync(entity, freshEtag.Value, TableUpdateMode.Replace);
                        }
                        else
                        {
                            await tableClient.AddEntityAsync(entity);
                        }
                        break;
                    }
                    catch (RequestFailedException ex) when ((ex.Status == 412 || ex.Status == 409) && casAttempt < MaxStoreSessionCasAttempts - 1)
                    {
                        _metrics?.CasConflict("StoreSession", Constants.TableNames.Sessions, CasOutcome.Retried);
                        _logger.LogDebug(
                            "StoreSessionAsync ETag CAS conflict (status={Status}, attempt={Attempt}); retrying for tenant={TenantId} session={SessionId}",
                            ex.Status, casAttempt + 1, registration.TenantId, registration.SessionId);
                        continue;
                    }
                }

                // Dual-write: upsert into SessionsIndex for time-sorted listing
                await UpsertSessionIndexAsync(entity, startedAt);

                _logger.LogInformation($"Stored session {registration.SessionId}");
                return true;
            }
            catch (SessionTenantConflictException)
            {
                // Caller maps this to 409 — never swallow it into a generic "store failed".
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Failed to store session {registration.SessionId}");
                return false;
            }
        }

        // ===== EVENT MANAGEMENT METHODS =====

        /// <summary>
        /// Stores an event
        /// </summary>
        /// <summary>RowKey of an event row: device event time (ms) plus the agent sequence.</summary>
        private static string BuildEventRowKey(EnrollmentEvent evt)
            => $"{evt.Timestamp:yyyyMMddHHmmssfff}_{evt.Sequence:D10}";

        /// <summary>
        /// Projects an event onto its Events row. Shared by the single and the batched writer so
        /// the two can never drift. PartitionKey <c>{TenantId}_{SessionId}</c>, RowKey
        /// <see cref="BuildEventRowKey"/>.
        /// </summary>
        private TableEntity BuildEventEntity(EnrollmentEvent evt)
        {
            var entity = new TableEntity($"{evt.TenantId}_{evt.SessionId}", BuildEventRowKey(evt))
            {
                ["EventId"] = evt.EventId,
                ["SessionId"] = evt.SessionId,
                ["TenantId"] = evt.TenantId,
                // "Timestamp" is a reserved system property — supplied values are ignored
                // and any row rewrite (storage migration) resets it. The sanitized agent
                // event time therefore lives in its own column.
                [BusinessTimestamp.OccurredUtcColumn] = EnsureUtc(evt.Timestamp),
                ["EventType"] = evt.EventType ?? string.Empty,
                ["Severity"] = (int)evt.Severity,
                ["Source"] = evt.Source ?? string.Empty,
                ["Phase"] = (int)evt.Phase,
                ["Message"] = TruncateForTableStorage(evt.Message ?? string.Empty, "Message", evt.EventId),
                ["Sequence"] = evt.Sequence,
                ["DataJson"] = TruncateForTableStorage(
                    evt.Data != null && evt.Data.Count > 0
                        ? JsonConvert.SerializeObject(evt.Data)
                        : string.Empty,
                    "DataJson", evt.EventId),
                ["ReceivedAt"] = evt.ReceivedAt,
                ["TimestampClamped"] = evt.TimestampClamped
            };

            // P14: request-level device-clock send time; column stays unset for
            // events from agents that pre-date the X-Send-Time-Utc header.
            if (evt.SentAt.HasValue)
                entity["SentAt"] = EnsureUtc(evt.SentAt.Value);

            if (evt.OriginalTimestamp.HasValue)
                entity["OriginalTimestamp"] = EnsureUtc(evt.OriginalTimestamp.Value);

            // Codex follow-up #3: forward-link columns. Null when absent on the agent
            // payload (pre-#3 events, or events emitted outside the reducer pipeline);
            // skip the entity setter in that case so the column stays unset.
            if (evt.CausedByTransitionStepIndex.HasValue)
                entity["CausedByTransitionStepIndex"] = evt.CausedByTransitionStepIndex.Value;
            if (evt.CausedBySignalOrdinal.HasValue)
                entity["CausedBySignalOrdinal"] = evt.CausedBySignalOrdinal.Value;

            return entity;
        }

        public async Task<bool> StoreEventAsync(EnrollmentEvent evt)
        {
            SecurityValidator.EnsureValidGuid(evt.TenantId, "TenantId");
            SecurityValidator.EnsureValidGuid(evt.SessionId, "SessionId");

            try
            {
                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Events);

                await tableClient.UpsertEntityAsync(BuildEventEntity(evt));
                _logger.LogDebug($"Stored event {evt.EventId}");

                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Failed to store event {evt.EventId}");
                return false;
            }
        }

        /// <summary>
        /// Stores multiple events as batch transactions (Entity Group Transactions).
        /// All events must share the same PartitionKey (TenantId_SessionId).
        /// Azure Table Storage allows max 100 entities per transaction.
        /// Falls back to individual writes if a batch fails.
        /// </summary>
        /// <returns>List of successfully stored events</returns>
        public async Task<List<EnrollmentEvent>> StoreEventsBatchAsync(List<EnrollmentEvent> events)
        {
            if (events == null || events.Count == 0)
                return new List<EnrollmentEvent>();

            // Validate all events upfront
            foreach (var evt in events)
            {
                SecurityValidator.EnsureValidGuid(evt.TenantId, "TenantId");
                SecurityValidator.EnsureValidGuid(evt.SessionId, "SessionId");
            }

            var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Events);
            var storedEvents = new List<EnrollmentEvent>();

            // Group by PartitionKey (should be the same for all events in a request, but be safe)
            var groups = events.GroupBy(e => $"{e.TenantId}_{e.SessionId}");

            foreach (var group in groups)
            {
                // Dedup by RowKey within the partition. The RowKey is {Timestamp:ms}_{Sequence:D10};
                // two events sharing the same millisecond AND Sequence map to one row and would
                // collapse under UpsertReplace anyway — but Azure rejects the WHOLE transaction
                // with InvalidDuplicateRow if both appear in one batch. Keeping the last
                // occurrence (matches UpsertReplace last-wins) lets the batch succeed cleanly.
                var deduped = group
                    .GroupBy(BuildEventRowKey)
                    .Select(g => g.Last())
                    .ToList();

                // Byte-aware batching: 100 actions, 3.5 MB per transaction, 1 MB per entity.
                // An entity that can never fit throws TableEntityTooLargeException — permanent,
                // the ingest maps it to 413 so the agent isolates the item.
                var eventsByEntity = new Dictionary<TableEntity, EnrollmentEvent>(ReferenceEqualityComparer.Instance);
                foreach (var evt in deduped)
                    eventsByEntity[BuildEventEntity(evt)] = evt;

                foreach (var actions in TableTransactionBatcher.Split(eventsByEntity.Keys, TableTransactionActionType.UpsertReplace))
                {
                    var chunk = actions.Select(a => eventsByEntity[(TableEntity)a.Entity]).ToList();
                    try
                    {
                        await tableClient.SubmitTransactionAsync(actions);
                        storedEvents.AddRange(chunk);
                        _logger.LogDebug($"Batch stored {chunk.Count} events for partition {group.Key}");
                    }
                    catch (RequestFailedException ex) when (StorageErrors.IsTransient(ex) || StorageErrors.IsPayloadTooLarge(ex))
                    {
                        // Throttling / outage / oversize: per-row retries would only multiply the
                        // pressure (100 upserts × SDK retries against a partition that just said
                        // no). Propagate; the ingest answers 503 or 413 and the agent replays the
                        // batch — every row is an idempotent UpsertReplace.
                        _logger.LogWarning(ex,
                            "Batch write of {Count} events for {Partition} failed with status {Status} ({Code}) — propagating, no per-row fallback",
                            chunk.Count, group.Key, ex.Status, ex.ErrorCode);
                        throw;
                    }
                    catch (RequestFailedException ex)
                    {
                        // Data-shaped rejection (one bad row spoils the transaction): fall back to
                        // per-row writes so the good rows land and the bad one is isolated.
                        _logger.LogWarning(ex,
                            "Batch write of {Count} events for {Partition} rejected with status {Status} ({Code}) — falling back to individual writes",
                            chunk.Count, group.Key, ex.Status, ex.ErrorCode);

                        foreach (var evt in chunk)
                        {
                            if (await StoreEventAsync(evt))
                                storedEvents.Add(evt);
                        }
                    }
                }
            }

            // Update EventSessionIndex (side-table for orphan detection)
            // Fire-and-forget upsert — one write per ingest call, no read needed
            if (storedEvents.Count > 0)
            {
                try
                {
                    var firstEvent = storedEvents[0];
                    var indexClient = _tableServiceClient.GetTableClient(Constants.TableNames.EventSessionIndex);
                    var indexEntity = new TableEntity(firstEvent.TenantId, firstEvent.SessionId)
                    {
                        ["LastIngestAt"] = DateTimeOffset.UtcNow,
                        ["EventCount"] = storedEvents.Count // Will be overwritten on each upsert (not cumulative — acceptable for orphan detection)
                    };
                    await indexClient.UpsertEntityAsync(indexEntity, TableUpdateMode.Merge);
                }
                catch (Exception ex)
                {
                    // Non-critical — don't fail event ingestion if index update fails
                    _logger.LogWarning(ex, "Failed to update EventSessionIndex");
                }
            }

            return storedEvents;
        }

        /// <summary>
        /// Internal SessionsIndex scan with custom RowKey-based cursor. Used by both
        /// <see cref="GetSessionsAsync(string, int?)"/> (drain loop) and
        /// <see cref="GetSessionsPageAsync(string, int?, int, string?)"/> (single page).
        /// </summary>
        private async Task<(List<SessionSummary> Sessions, bool HasMore, string? NextCursor)> FetchSessionsPageInternalAsync(
            string tenantId, int maxResults, string? cursor, int? days, IEnumerable<string>? select = null)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));

            try
            {
                var indexTableClient = _tableServiceClient.GetTableClient(Constants.TableNames.SessionsIndex);

                // Build filter: PartitionKey scope + optional cursor for "Load More"
                var filter = $"PartitionKey eq '{tenantId}'";
                if (!string.IsNullOrEmpty(cursor))
                {
                    filter += $" and RowKey gt '{cursor}'";
                }

                // When days is specified, add RowKey upper bound to limit scan to date range.
                // Inverted-tick ordering: newer sessions have smaller RowKey values.
                // Sessions older than cutoff have RowKey >= cutoffRowKeyPrefix.
                if (days.HasValue)
                {
                    var cutoffRowKeyPrefix = ComputeCutoffRowKeyPrefix(days.Value);
                    filter += $" and RowKey lt '{cutoffRowKeyPrefix}'";
                }

                // Sentinel: fetch one extra row to detect HasMore in a single query.
                // The `days` cutoff is applied as a RowKey filter above — pagination
                // mechanics are independent of the date window so a tenant with more
                // than `maxResults` matching sessions remains fully reachable across
                // multiple calls (was: silently capped at 10k pre-fix).
                // select == null → full mirror row (every existing caller). The stats drain passes a
                // narrow projection so it doesn't materialize the ~40-column row just to tally statuses.
                var query = indexTableClient.QueryAsync<TableEntity>(
                    filter: filter,
                    maxPerPage: Math.Min(maxResults + 1, 1000),
                    select: select
                );

                var sessions = new List<SessionSummary>();
                await foreach (var entity in query)
                {
                    sessions.Add(MapIndexEntityToSessionSummary(entity));
                    if (sessions.Count > maxResults) break;
                }

                // If SessionsIndex is empty and no cursor, fall back to Sessions table (pre-migration).
                if (sessions.Count == 0 && string.IsNullOrEmpty(cursor))
                {
                    var fallback = await FetchSessionsFromPrimaryTableInternalAsync(tenantId, maxResults, days);
                    return (fallback.Sessions, fallback.HasMore, NextCursor: null);
                }

                var hasMore = sessions.Count > maxResults;
                if (hasMore)
                    sessions.RemoveAt(sessions.Count - 1);

                // Cursor = RowKey of the last returned item (opaque to caller).
                string? nextCursor = null;
                if (hasMore && sessions.Count > 0)
                {
                    var lastSession = sessions[sessions.Count - 1];
                    nextCursor = ComputeIndexRowKey(lastSession.StartedAt, lastSession.SessionId);
                }

                return (sessions, hasMore, nextCursor);
            }
            catch (Exception ex)
            {
                _logger.LogError("Failed to get sessions for tenant {TenantId}: {ExType}: {ExMessage}\n{StackTrace}",
                    tenantId, ex.GetType().Name, ex.Message, ex.StackTrace);
                return (new List<SessionSummary>(), false, null);
            }
        }

        /// <summary>
        /// Drains all sessions for a tenant — newest-first, no row cap. Internally
        /// loops <see cref="GetSessionsPageAsync"/> until the next-token is null.
        /// </summary>
        public async Task<List<SessionSummary>> GetSessionsAsync(string tenantId, int? days = null)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));

            var all = new List<SessionSummary>();
            string? token = null;
            do
            {
                var page = await GetSessionsPageAsync(tenantId, days, pageSize: 1000, continuation: token);
                all.AddRange(page.Items);
                token = page.NextRawToken;
            } while (!string.IsNullOrEmpty(token));
            return all;
        }

        /// <summary>
        /// Reads a single page of sessions. Builds on the internal RowKey-cursor
        /// scan so callers don't see the cursor mechanics — only the
        /// <see cref="RawPage{T}"/> envelope with the opaque <c>NextRawToken</c>.
        /// </summary>
        public async Task<RawPage<SessionSummary>> GetSessionsPageAsync(
            string tenantId, int? days, int pageSize, string? continuation)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));
            if (pageSize < 1) throw new ArgumentOutOfRangeException(nameof(pageSize));

            var page = await FetchSessionsPageInternalAsync(tenantId, pageSize, continuation, days);
            return new RawPage<SessionSummary>(page.Sessions, page.HasMore ? page.NextCursor : null);
        }

        /// <summary>
        /// Key-only existence probe: the tenant's SessionsIndex partition first, then the primary
        /// table (the page read's pre-migration fallback). No catch — a failed read must never
        /// answer "no sessions".
        /// </summary>
        public async Task<bool> HasAnySessionStrictAsync(string tenantId)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));

            var filter = $"PartitionKey eq '{tenantId}'";
            var keysOnly = new[] { "PartitionKey", "RowKey" };
            foreach (var table in new[] { Constants.TableNames.SessionsIndex, Constants.TableNames.Sessions })
            {
                var rows = _tableServiceClient.GetTableClient(table)
                    .QueryAsync<TableEntity>(filter: filter, maxPerPage: 1, select: keysOnly)
                    .GetAsyncEnumerator();
                await using (rows)
                {
                    if (await rows.MoveNextAsync())
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Cross-tenant paged variant of <see cref="GetAllSessionsAsync"/>.
        /// <paramref name="tenantIdFilter"/> optionally restricts to one tenant.
        /// </summary>
        /// <summary>
        /// True when a BOUNDED (delegated/MSP) caller asks for a single-tenant drill that is OUTSIDE its
        /// managed set. The middleware enforces the allow-list for a cross-tenant target, but NOT when
        /// ?tenantId= equals the caller's own JWT tenant (crossTenant=false short-circuits the delegated
        /// scoped-route check) — so the single-tenant drill in the repo must re-check the bound itself.
        /// </summary>
        private static bool DrillOutsideBound(IReadOnlyCollection<string>? allowedTenantIds, string? tenantIdFilter)
            => allowedTenantIds != null
                && !string.IsNullOrEmpty(tenantIdFilter)
                && !new HashSet<string>(allowedTenantIds, StringComparer.OrdinalIgnoreCase).Contains(tenantIdFilter!);

        public async Task<RawPage<SessionSummary>> GetAllSessionsPageAsync(
            string? tenantIdFilter, int? days, int pageSize, string? continuation,
            IReadOnlyCollection<string>? allowedTenantIds = null,
            IEnumerable<string>? select = null,
            IReadOnlyCollection<string>? hiddenTenantIds = null,
            CancellationToken cancellationToken = default)
        {
            if (pageSize < 1) throw new ArgumentOutOfRangeException(nameof(pageSize));

            // Bounded (delegated) single-tenant drill outside the managed set → empty, never the per-tenant scan.
            if (DrillOutsideBound(allowedTenantIds, tenantIdFilter))
                return new RawPage<SessionSummary>(new List<SessionSummary>(), null);

            // When tenantIdFilter is set and is a valid tenantId, route through
            // the per-tenant SessionsIndex scan — natively-ordered, cheaper.
            if (!string.IsNullOrEmpty(tenantIdFilter))
            {
                var tenantPage = await FetchSessionsPageInternalAsync(tenantIdFilter!, pageSize, continuation, days, select);
                return new RawPage<SessionSummary>(tenantPage.Sessions, tenantPage.HasMore ? tenantPage.NextCursor : null);
            }

            var page = await FetchAllSessionsPageInternalAsync(maxResults: pageSize, cursor: continuation, days: days, allowedTenantIds: allowedTenantIds, select: select, hiddenTenantIds: hiddenTenantIds, cancellationToken: cancellationToken);
            return new RawPage<SessionSummary>(page.Sessions, page.HasMore ? page.NextCursor : null);
        }

        /// <summary>
        /// Drains all sessions across all tenants — newest-first, no row cap.
        /// <paramref name="tenantIdFilter"/> optionally restricts to a single tenant
        /// (routed through the per-tenant index for efficiency).
        /// </summary>
        public async Task<List<SessionSummary>> GetAllSessionsAsync(string? tenantIdFilter = null, int? days = null, IReadOnlyCollection<string>? allowedTenantIds = null)
        {
            // Bounded (delegated) single-tenant drill outside the managed set → empty (covers stats too,
            // which funnel through here). See DrillOutsideBound.
            if (DrillOutsideBound(allowedTenantIds, tenantIdFilter))
                return new List<SessionSummary>();

            if (!string.IsNullOrEmpty(tenantIdFilter))
            {
                return await GetSessionsAsync(tenantIdFilter!, days);
            }

            var all = new List<SessionSummary>();
            string? token = null;
            do
            {
                var page = await GetAllSessionsPageAsync(tenantIdFilter: null, days, pageSize: 1000, continuation: token, allowedTenantIds: allowedTenantIds);
                all.AddRange(page.Items);
                token = page.NextRawToken;
            } while (!string.IsNullOrEmpty(token));
            return all;
        }

        /// <summary>
        /// Aggregates the per-tenant dashboard stats in a single SessionsIndex drain.
        /// Computed server-side so the cards don't depend on whatever the client has
        /// paginated into memory.
        /// </summary>
        // Columns AggregateSessionStats (and the ComputeEffectiveDuration it relies on for Succeeded
        // sessions) actually reads, plus PartitionKey/RowKey/SessionId for the TenantId map + page
        // cursor. Everything else on the ~40-column SessionsIndex mirror (FailureSnapshotJson, Os*,
        // Geo*, PendingActionsJson, …) is never consumed by the tally, so the stats drain skips it.
        // Crucially IsPreProvisioned/ResumedAt are omitted on purpose: they only feed the WhiteGlove
        // Part-2 duration branch, which is gated on status==InProgress, and the stats never read
        // DurationSeconds for InProgress sessions — so dropping them cannot change any reported value.
        // Equivalence is pinned by SessionStatsProjectionEquivalenceTests. Non-projected columns map
        // to null/default via the Safe*/`?? ` getters in MapToSessionSummary — no missing-column throw.
        // internal so the equivalence test derives its simulated projected row from this exact set
        // (any future column drop here is automatically reflected in the test's faithfulness).
        internal static readonly string[] SessionStatsProjection =
            { "PartitionKey", "RowKey", "SessionId", "Status", "StartedAt", "CompletedAt", "DurationSeconds" };

        public async Task<SessionStats> GetSessionStatsAsync(string tenantId, int days)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));
            if (days < 1) throw new ArgumentOutOfRangeException(nameof(days));

            // Stats are a pure status/duration tally, so drain the window with a projected
            // SessionsIndex scan instead of GetSessionsAsync's full-row materialization. Same
            // cursor/HasMore/fallback mechanics as the list drain (via FetchSessionsPageInternalAsync),
            // just a narrower column set — the returned partial summaries never leave this method.
            var sessions = new List<SessionSummary>();
            string? cursor = null;
            do
            {
                var page = await FetchSessionsPageInternalAsync(
                    tenantId, maxResults: 1000, cursor: cursor, days: days, select: SessionStatsProjection);
                sessions.AddRange(page.Sessions);
                cursor = page.HasMore ? page.NextCursor : null;
            } while (!string.IsNullOrEmpty(cursor));

            return AggregateSessionStats(sessions, days);
        }

        // Cross-tenant stats are recomputed for every dashboard refresh, and in GA aggregate mode
        // the dashboard refetches on ANY tenant's SignalR event — overlapping refreshes from several
        // tabs are the norm. One instance computes a given (days, bound) at most once per
        // SessionStatsCacheTtl; concurrent callers join the in-flight drain (single-flight).
        internal static readonly TimeSpan SessionStatsCacheTtl = TimeSpan.FromSeconds(30);
        private readonly SingleFlightCache<SessionStats> _sessionStatsCache = new();

        /// <summary>
        /// Cross-tenant variant. A single-tenant <paramref name="tenantIdFilter"/> routes through the
        /// per-tenant projected drain (<see cref="GetSessionStatsAsync"/>); the aggregate drains the
        /// window per tenant partition with the <see cref="SessionStatsProjection"/> — a RowKey
        /// key-range read per partition, no cross-tenant merge-sort — and is cached per instance for
        /// <see cref="SessionStatsCacheTtl"/>.
        /// </summary>
        public async Task<SessionStats> GetAllSessionStatsAsync(string? tenantIdFilter, int days, IReadOnlyCollection<string>? allowedTenantIds = null)
        {
            if (days < 1) throw new ArgumentOutOfRangeException(nameof(days));

            // Bounded (delegated) single-tenant drill outside the managed set → empty, never a scan.
            if (DrillOutsideBound(allowedTenantIds, tenantIdFilter))
                return AggregateSessionStats(new List<SessionSummary>(), days);

            if (!string.IsNullOrEmpty(tenantIdFilter))
                return await GetSessionStatsAsync(tenantIdFilter!, days);

            var cacheKey = $"{days}|{DescribeTenantBound(allowedTenantIds)}";
            return await _sessionStatsCache.GetOrAddAsync(cacheKey, SessionStatsCacheTtl,
                ct => ComputeAllSessionStatsAsync(days, allowedTenantIds, ct));
        }

        private async Task<SessionStats> ComputeAllSessionStatsAsync(int days, IReadOnlyCollection<string>? allowedTenantIds, CancellationToken cancellationToken)
        {
            // Keyed on the CONFIGURED list: on an empty config table (fresh install) an UNBOUNDED caller
            // keeps the legacy primary-table drain as its safety net, while a BOUNDED (delegated/MSP)
            // caller gets an empty tally — never the all-tenants scan. A non-empty config whose tenants
            // have no enrollment yet is an empty tally as well: the drain below runs over the enrolled
            // subset (ENROLLED TENANT SNAPSHOT in TableStorageService.cs), cut by the bound.
            if ((await GetTenantIdsCachedAsync()).Count == 0)
            {
                var sessions = allowedTenantIds != null
                    ? new List<SessionSummary>()
                    : await GetAllSessionsAsync(tenantIdFilter: null, days, allowedTenantIds: null);
                return AggregateSessionStats(sessions, days);
            }

            var tenantIds = ApplyTenantBound(await GetEnrolledTenantIdsCachedAsync(), allowedTenantIds);
            var rows = await DrainSessionsIndexWindowAsync(
                tenantIds, startUtc: DateTime.UtcNow.AddDays(-days), endUtc: null, SessionStatsProjection, cancellationToken);
            return AggregateSessionStats(rows, days);
        }

        /// <summary>Stable cache-key fragment for a delegated bound ("all" when unbounded).</summary>
        private static string DescribeTenantBound(IReadOnlyCollection<string>? allowedTenantIds)
            => allowedTenantIds == null
                ? "all"
                : string.Join(",", allowedTenantIds.Select(t => t.ToLowerInvariant()).OrderBy(t => t, StringComparer.Ordinal));

        /// <summary>
        /// Drains every SessionsIndex row of the given tenants whose StartedAt lies in
        /// [<paramref name="startUtc"/>, <paramref name="endUtc"/>) — one RowKey-bounded key-range
        /// read per tenant partition (inverted ticks: newer = smaller RowKey), fanned out with bounded
        /// concurrency, column-projected. No cross-tenant ordering and no paging: this is the
        /// aggregate primitive (stats, geo) where only the SET matters, so the merge-sort/cursor
        /// machinery of the paged list — which re-queried every tenant for each 1000-row page — is
        /// pure overhead here. Throws on storage failure; callers own the fallback semantics.
        /// </summary>
        internal async Task<List<SessionSummary>> DrainSessionsIndexWindowAsync(
            IReadOnlyCollection<string> tenantIds, DateTime? startUtc, DateTime? endUtc,
            string[]? select, CancellationToken cancellationToken)
        {
            var indexTableClient = _tableServiceClient.GetTableClient(Constants.TableNames.SessionsIndex);
            // StartedAt >= start  ⇔  RowKey <  InvertedTicks(start)   (same bound the paged list uses)
            // StartedAt <  end    ⇔  RowKey >= InvertedTicks(end)
            var upperExclusive = startUtc.HasValue ? RowKeyCodec.InvertedTicks(startUtc.Value) : null;
            var lowerInclusive = endUtc.HasValue ? RowKeyCodec.InvertedTicks(endUtc.Value) : null;

            return await BoundedFanOut.RunAsync(tenantIds, BoundedFanOut.CrossTenantConcurrency, async (tenantId, ct) =>
            {
                var filter = $"PartitionKey eq '{tenantId}'";
                if (lowerInclusive != null)
                    filter += $" and RowKey ge '{lowerInclusive}'";
                if (upperExclusive != null)
                    filter += $" and RowKey lt '{upperExclusive}'";

                var rows = new List<SessionSummary>();
                await foreach (var entity in indexTableClient.QueryAsync<TableEntity>(
                    filter: filter, maxPerPage: 1000, select: select, cancellationToken: ct))
                {
                    rows.Add(MapIndexEntityToSessionSummary(entity));
                }
                return rows;
            }, cancellationToken);
        }

        /// <summary>
        /// Pure aggregation pass over the windowed session list. Today-counters use
        /// UTC midnight as the boundary so every caller sees the same number regardless
        /// of browser timezone.
        /// </summary>
        internal static SessionStats AggregateSessionStats(IReadOnlyList<SessionSummary> sessions, int days)
        {
            var utcMidnight = DateTime.UtcNow.Date;

            var statuses = SessionStatusBuckets.Of(sessions);
            var succeededDurationSeconds = new List<double>();
            int totalToday = 0;
            int failedToday = 0;

            foreach (var s in sessions)
            {
                if (s.Status == SessionStatus.Succeeded && s.DurationSeconds is int d && d > 0)
                    succeededDurationSeconds.Add(d);

                if (s.StartedAt >= utcMidnight)
                {
                    totalToday++;
                    if (s.Status == SessionStatus.Failed) failedToday++;
                }
            }

            // Incomplete is terminal but no failure: reported on its own, kept out of the rate.
            int terminal = statuses.Succeeded + statuses.Failed;
            int successRatePct = terminal > 0
                ? (int)Math.Round((double)statuses.Succeeded / terminal * 100.0)
                : 0;
            succeededDurationSeconds.Sort(); // MetricsMath.Percentile expects ascending order
            int avgDurationMinutes = succeededDurationSeconds.Count > 0
                ? (int)Math.Round(succeededDurationSeconds.Average() / 60.0)
                : 0;

            return new SessionStats
            {
                Days = days,
                // Card label "Currently enrolling": only the agent's in-flight status. Pending (pre-provisioned,
                // waits for its user) often lingers for days or weeks and Stalled is silent, so neither belongs
                // on a card that implies live activity.
                ActiveCount = statuses.InProgress,
                TotalLastNDays = statuses.Total,
                SucceededLastNDays = statuses.Succeeded,
                FailedLastNDays = statuses.Failed,
                IncompleteLastNDays = statuses.Incomplete,
                PendingLastNDays = statuses.Pending,
                StalledLastNDays = statuses.Stalled,
                AwaitingUserLastNDays = statuses.AwaitingUser,
                OtherLastNDays = statuses.Other,
                SuccessRatePct = successRatePct,
                AvgDurationMinutes = avgDurationMinutes,
                MedianDurationMinutes = MetricsMath.SecondsToMinutes(MetricsMath.Percentile(succeededDurationSeconds, 50)),
                P90DurationMinutes = MetricsMath.SecondsToMinutes(MetricsMath.Percentile(succeededDurationSeconds, 90)),
                TotalToday = totalToday,
                FailedToday = failedToday,
                ComputedAt = DateTime.UtcNow,
            };
        }

        /// <summary>
        /// Fallback: queries the Sessions table directly (pre-migration, before SessionsIndex is populated).
        /// </summary>
        private async Task<(List<SessionSummary> Sessions, bool HasMore)> FetchSessionsFromPrimaryTableInternalAsync(
            string tenantId, int maxResults, int? days)
        {
            var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);
            var filter = $"PartitionKey eq '{tenantId}'";
            var safetyCap = days.HasValue ? 10000 : maxResults + 1;
            var query = tableClient.QueryAsync<TableEntity>(filter: filter, maxPerPage: Math.Min(safetyCap, 1000));

            var sessions = new List<SessionSummary>();
            await foreach (var entity in query)
            {
                sessions.Add(MapToSessionSummary(entity));
                if (sessions.Count >= safetyCap) break;
            }

            sessions = sessions.OrderByDescending(s => s.StartedAt).ToList();

            if (days.HasValue)
            {
                var cutoffDate = DateTime.UtcNow.AddDays(-days.Value);
                sessions = sessions.Where(s => s.StartedAt >= cutoffDate).ToList();
                return (sessions, false);
            }

            var hasMore = sessions.Count > maxResults;
            if (hasMore)
                sessions.RemoveAt(sessions.Count - 1);

            return (sessions, hasMore);
        }

        /// <summary>
        /// Internal cross-tenant scan with custom merge-cursor. Used by both
        /// <see cref="GetAllSessionsAsync(string?, int?)"/> (drain) and
        /// <see cref="GetAllSessionsPageAsync"/> (single page).
        /// </summary>
        private async Task<(List<SessionSummary> Sessions, bool HasMore, string? NextCursor)> FetchAllSessionsPageInternalAsync(
            int maxResults, string? cursor, int? days, IReadOnlyCollection<string>? allowedTenantIds = null,
            IEnumerable<string>? select = null, IReadOnlyCollection<string>? hiddenTenantIds = null,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var indexTableClient = _tableServiceClient.GetTableClient(Constants.TableNames.SessionsIndex);

                // Step 1: Tenant IDs from the per-instance snapshots (cached — this used to be a
                // TenantConfiguration re-scan for every 1000-row page of a drain). The fresh-install
                // fallback keys on the CONFIGURED list; the fan-out itself runs over the tenants with an
                // enrollment on record, the only ones that can hold index rows (ENROLLED TENANT SNAPSHOT
                // in TableStorageService.cs) — a configured set nobody enrolled in is an empty page.
                // Delegated ("MSP") bound: restrict the cross-tenant fan-out to the caller's managed subset.
                // This is the SAME per-tenant loop the Global Admin aggregate uses — only the tenant set
                // shrinks, so the merge/cursor/pagination below stay identical.
                var configuredTenantIds = await GetTenantIdsCachedAsync();

                if (configuredTenantIds.Count == 0 && string.IsNullOrEmpty(cursor))
                {
                    // Empty config table. A BOUNDED (delegated/MSP) request must NEVER fall back to the
                    // unbounded primary-table scan — "none of YOUR tenants" is an empty page, not ALL
                    // tenants (a managed tenant without a config row, or a casing mismatch, lands in the
                    // empty fan-out below for the same reason). The primary-table fallback is only the
                    // GA all-tenants safety net for a fresh/empty config.
                    if (allowedTenantIds != null)
                        return (new List<SessionSummary>(), false, null);

                    var fallback = await FetchAllSessionsFromPrimaryTableInternalAsync(maxResults, days);
                    var hiddenSet = HiddenTenantSet(hiddenTenantIds);
                    var visible = hiddenSet == null ? fallback.Sessions : fallback.Sessions.Where(s => !hiddenSet.Contains(s.TenantId)).ToList();
                    return (visible, fallback.HasMore, NextCursor: null);
                }

                // Hidden tenants leave before the fan-out, so the merge fills the page from the visible ones.
                var tenantIds = ApplyTenantBound(await GetEnrolledTenantIdsCachedAsync(), allowedTenantIds);
                if (HiddenTenantSet(hiddenTenantIds) is { } hidden)
                    tenantIds.RemoveAll(hidden.Contains);

                // Step 2: Per-tenant fan-out using RowKey ordering (inverted ticks → newest first).
                // Parse cursor into invertedTicks prefix for cross-tenant RowKey filtering.
                string? cursorRowKeyPrefix = null;
                string? cursorSessionId = null;
                if (!string.IsNullOrEmpty(cursor))
                {
                    var underscoreIdx = cursor.IndexOf('_');
                    if (underscoreIdx > 0)
                    {
                        cursorRowKeyPrefix = cursor.Substring(0, underscoreIdx);
                        cursorSessionId = cursor.Substring(underscoreIdx + 1);
                    }
                }

                // Per-tenant fetch budget: maxResults+1 is sufficient because the
                // outer merge-sort only ever surfaces top `maxResults` across all
                // tenants per page. The `days` cutoff is enforced via the RowKey
                // upper-bound filter below — pagination mechanics stay identical
                // whether or not a date window is present (was: 5k per tenant
                // hard cap when days set, silently truncating high-volume tenants).
                var fetchPerTenant = maxResults + 1;

                // Compute RowKey upper bound for date filtering
                string? cutoffRowKeyPrefix = days.HasValue
                    ? ComputeCutoffRowKeyPrefix(days.Value)
                    : null;

                // Parallel fan-out: one RowKey-bounded query per tenant, bounded concurrency.
                var allSessions = await BoundedFanOut.RunAsync(tenantIds, BoundedFanOut.CrossTenantConcurrency, async (tenantId, ct) =>
                {
                    var filter = $"PartitionKey eq '{tenantId}'";
                    if (cursorRowKeyPrefix != null)
                        filter += $" and RowKey ge '{cursorRowKeyPrefix}'";
                    if (cutoffRowKeyPrefix != null)
                        filter += $" and RowKey lt '{cutoffRowKeyPrefix}'";

                    var tenantSessions = new List<SessionSummary>();
                    await foreach (var entity in indexTableClient.QueryAsync<TableEntity>(
                        filter: filter, maxPerPage: Math.Min(fetchPerTenant, 1000), select: select, cancellationToken: ct))
                    {
                        tenantSessions.Add(MapIndexEntityToSessionSummary(entity));
                        if (tenantSessions.Count >= fetchPerTenant) break;
                    }
                    return tenantSessions;
                }, cancellationToken);

                // Step 3: Merge-sort across tenants by StartedAt descending
                allSessions = allSessions.OrderByDescending(s => s.StartedAt).ToList();

                // Step 4: Skip past the cursor session (handles cross-tenant duplicates at page boundary)
                if (cursorSessionId != null)
                {
                    var cursorIdx = allSessions.FindIndex(s => s.SessionId == cursorSessionId);
                    if (cursorIdx >= 0)
                        allSessions = allSessions.Skip(cursorIdx + 1).ToList();
                }

                var hasMore = allSessions.Count > maxResults;
                allSessions = allSessions.Take(maxResults).ToList();

                string? nextCursor = null;
                if (hasMore && allSessions.Count > 0)
                {
                    var lastSession = allSessions[allSessions.Count - 1];
                    nextCursor = ComputeIndexRowKey(lastSession.StartedAt, lastSession.SessionId);
                }

                return (allSessions, hasMore, nextCursor);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to get all sessions");
                return (new List<SessionSummary>(), false, null);
            }
        }

        /// <summary>
        /// Fallback: queries the Sessions table directly for global admin (pre-migration).
        /// </summary>
        private async Task<(List<SessionSummary> Sessions, bool HasMore)> FetchAllSessionsFromPrimaryTableInternalAsync(
            int maxResults, int? days)
        {
            var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);
            var safetyCap = days.HasValue ? 10000 : maxResults + 1;
            var query = tableClient.QueryAsync<TableEntity>(maxPerPage: Math.Min(safetyCap, 1000));

            var sessions = new List<SessionSummary>();
            await foreach (var entity in query)
            {
                sessions.Add(MapToSessionSummary(entity));
                if (sessions.Count >= safetyCap) break;
            }

            sessions = sessions.OrderByDescending(s => s.StartedAt).ToList();

            if (days.HasValue)
            {
                var cutoffDate = DateTime.UtcNow.AddDays(-days.Value);
                sessions = sessions.Where(s => s.StartedAt >= cutoffDate).ToList();
                return (sessions, false);
            }

            var hasMore = sessions.Count > maxResults;
            if (hasMore)
                sessions.RemoveAt(sessions.Count - 1);

            return (sessions, hasMore);
        }

        /// <summary>
        /// Gets a specific session
        /// </summary>
        public async Task<SessionSummary?> GetSessionAsync(string tenantId, string sessionId)
        {
            try
            {
                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);
                var entity = await tableClient.GetEntityAsync<TableEntity>(tenantId, sessionId);
                return MapToSessionSummary(entity.Value);
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Failed to get session {sessionId}");
                return null;
            }
        }

        /// <summary>
        /// The ingest slice of the session row, read projected to
        /// <see cref="SessionRowProjections.IngestSnapshot"/> (the signal-only upload's control
        /// signals). Null when the row is missing; fail-soft like <see cref="GetSessionAsync"/>.
        /// </summary>
        public async Task<SessionIngestSnapshot?> GetSessionIngestSnapshotAsync(string tenantId, string sessionId)
        {
            try
            {
                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);
                var entity = await tableClient.GetEntityIfExistsAsync<TableEntity>(tenantId, sessionId, select: SessionRowProjections.IngestSnapshot);
                return entity.HasValue ? MapToIngestSnapshot(entity.Value!) : null;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Failed to get the ingest snapshot of session {sessionId}");
                return null;
            }
        }

        /// <summary>
        /// Open (non-terminal) sessions of the same physical device within one tenant: Pending,
        /// InProgress, Stalled or AwaitingUser rows matching the SerialNumber. Server-side
        /// filtered partition query with a narrow projection — SerialNumber is not a key column,
        /// so this scans the tenant partition, which is acceptable for the once-per-registration
        /// supersede pass (misclassification audit 2026-07-16). Fail-soft: returns an empty list
        /// on storage errors so registration is never blocked.
        /// </summary>
        public async Task<List<SessionSummary>> GetOpenSessionsForDeviceAsync(string tenantId, string serialNumber)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));
            if (string.IsNullOrWhiteSpace(serialNumber))
                return new List<SessionSummary>();

            try
            {
                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);
                var filter = $"PartitionKey eq '{tenantId}' " +
                             $"and SerialNumber eq '{ODataSanitizer.EscapeValue(serialNumber)}' " +
                             $"and (Status eq 'Pending' or Status eq 'InProgress' or Status eq 'Stalled' or Status eq 'AwaitingUser')";
                var select = new[]
                {
                    "PartitionKey", "RowKey", "Status", "StartedAt", "ResumedAt", "LastEventAt",
                    "SerialNumber", "DeviceName", "IsPreProvisioned", "Model"
                };

                var sessions = new List<SessionSummary>();
                await foreach (var entity in tableClient.QueryAsync<TableEntity>(filter: filter, select: select))
                {
                    sessions.Add(MapToSessionSummary(entity));
                }
                return sessions;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Failed to get open sessions for device serial in tenant {tenantId}");
                return new List<SessionSummary>();
            }
        }

        /// <summary>RowKey of the single lookup row per session in <see cref="Constants.TableNames.SessionTenantLookup"/>.</summary>
        private const string SessionTenantLookupRowKey = "tenant";

        /// <summary>
        /// Resolves the tenantId owning a session. Point-read on the SessionTenantLookup table
        /// (PK=sessionId); sessions registered before the table existed fall back to the legacy
        /// cross-partition SessionsIndex scan and self-heal by writing the lookup row, so the
        /// scan cost is paid at most once per legacy session. Used for Global Admin cross-tenant
        /// session access when tenantId is unknown.
        /// </summary>
        public async Task<string?> ResolveSessionTenantIdAsync(string sessionId)
        {
            SecurityValidator.EnsureValidGuid(sessionId, nameof(sessionId));

            try
            {
                var lookupClient = _tableServiceClient.GetTableClient(Constants.TableNames.SessionTenantLookup);
                var response = await lookupClient.GetEntityAsync<TableEntity>(sessionId, SessionTenantLookupRowKey);
                var tenantId = response.Value.GetString("TenantId");
                if (!string.IsNullOrEmpty(tenantId))
                    return tenantId;
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                // Legacy session (pre-lookup-table) or already deleted — fall through to the scan.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "SessionTenantLookup point-read failed for {SessionId}, falling back to index scan", sessionId);
            }

            var scanned = await ScanSessionsIndexForTenantIdAsync(sessionId);
            if (scanned != null)
            {
                // Self-heal: next resolve for this legacy session is a point-read. Add-only —
                // a row that landed meanwhile (a registration claim) is the authority, never ours.
                await TryAddSessionTenantLookupAsync(sessionId, scanned);
            }
            return scanned;
        }

        /// <summary>
        /// Legacy fallback: finds the tenantId by scanning SessionsIndex cross-partition
        /// (SessionId is a non-key property there). Reserve for lookup-table misses.
        /// </summary>
        private async Task<string?> ScanSessionsIndexForTenantIdAsync(string sessionId)
        {
            try
            {
                var indexTableClient = _tableServiceClient.GetTableClient(Constants.TableNames.SessionsIndex);
                await foreach (var entity in indexTableClient.QueryAsync<TableEntity>(
                    filter: $"SessionId eq '{ODataSanitizer.EscapeValue(sessionId)}'",
                    maxPerPage: 1))
                {
                    return entity.PartitionKey;
                }
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Failed to find tenant for session {sessionId}");
                return null;
            }
        }

        private static TableEntity NewSessionTenantLookupRow(string sessionId, string tenantId)
            => new TableEntity(sessionId, SessionTenantLookupRowKey) { ["TenantId"] = tenantId };

        /// <summary>
        /// Claims the sessionId → tenantId lookup row for <paramref name="tenantId"/> (first-writer-wins).
        /// Create-only Add; on 409 the existing owner is read and must equal the caller's tenant
        /// (normal re-registration), otherwise <see cref="SessionTenantConflictException"/>.
        /// NOT fail-soft: a lost claim means a session without a trustworthy owner mapping, so
        /// storage errors propagate and the registration fails as a whole.
        /// </summary>
        private async Task ClaimSessionTenantLookupAsync(string sessionId, string tenantId)
        {
            var lookupClient = _tableServiceClient.GetTableClient(Constants.TableNames.SessionTenantLookup);

            // Two attempts cover the only benign race: the row is deleted (retention cascade)
            // between our 409 and the read-back — the second Add then simply succeeds.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    await lookupClient.AddEntityAsync(NewSessionTenantLookupRow(sessionId, tenantId));
                    return;
                }
                catch (RequestFailedException ex) when (ex.Status == 409)
                {
                    // Existing claim — re-registration by the owner, or a foreign tenant.
                }

                string? owner;
                try
                {
                    var existing = await lookupClient.GetEntityAsync<TableEntity>(sessionId, SessionTenantLookupRowKey);
                    owner = existing.Value.GetString("TenantId");
                }
                catch (RequestFailedException ex) when (ex.Status == 404)
                {
                    continue; // deleted in between — retry the Add
                }

                if (string.Equals(owner, tenantId, StringComparison.OrdinalIgnoreCase))
                    return;

                _logger.LogWarning(
                    "SessionTenantLookup claim refused: session {SessionId} is owned by tenant {OwningTenantId}, registration from tenant {RequestedTenantId} rejected",
                    sessionId, owner, tenantId);
                throw new SessionTenantConflictException(sessionId, tenantId, owner ?? string.Empty);
            }

            throw new InvalidOperationException($"SessionTenantLookup claim for session {sessionId} did not converge");
        }

        /// <summary>
        /// Self-heal write for legacy sessions (pre-lookup-table): Add-only, so it can never
        /// overwrite an existing claim; fail-soft because resolution still works via the scan.
        /// </summary>
        private async Task TryAddSessionTenantLookupAsync(string sessionId, string tenantId)
        {
            try
            {
                var lookupClient = _tableServiceClient.GetTableClient(Constants.TableNames.SessionTenantLookup);
                await lookupClient.AddEntityAsync(NewSessionTenantLookupRow(sessionId, tenantId));
            }
            catch (RequestFailedException ex) when (ex.Status == 409)
            {
                // Already claimed — the existing row is the authority.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to add SessionTenantLookup for {SessionId}", sessionId);
            }
        }

        /// <summary>
        /// Updates the session status and current phase.
        /// Uses Merge mode to write only changed fields, reducing ETag conflicts under concurrency.
        /// The caller (EventIngestProcessor) provides earliestEventTimestamp from the current batch;
        /// no redundant Events-table scan is performed here.
        /// Event count is maintained atomically by IncrementSessionEventCountAsync and is not
        /// recounted here — avoiding an expensive full-partition scan on every status change.
        /// </summary>
        /// <param name="completedAt">
        /// Authoritative completion timestamp from the triggering event (e.g. CompletionEvent.Timestamp).
        /// When null — admin-marked terminals, rule-engine, maintenance auto-fail — the writer falls
        /// back to the session's LastEventAt and only to UtcNow as a last resort, so DurationSeconds
        /// reflects when the session went silent rather than when the operator clicked the button.
        /// </param>
        /// <summary>
        /// Pure gate for the terminal/reconcile status rules (tasks/enrollment-status-reclassification.md).
        /// Returns whether a write to <paramref name="incoming"/> may proceed given the persisted
        /// <paramref name="existingStatus"/> string:
        /// <list type="bullet">
        /// <item>Succeeded may UPGRADE any non-Succeeded state (late completion reconcile); idempotent no-op if already Succeeded.</item>
        /// <item>Failed / Incomplete (silent-terminal verdicts) never overwrite an existing terminal (Succeeded/Failed/Incomplete).</item>
        /// <item>AwaitingUser never regresses an existing terminal.</item>
        /// <item>Stalled marks an active session that stopped progressing: only InProgress can stall. A stall report that
        /// arrives with or after a verdict (an offline batch carrying session_stalled and enrollment_complete, a sweep that
        /// lost the race against the completion) never overwrites it, nor an AwaitingUser or Pending session.</item>
        /// <item>InProgress and Pending are allowed here and governed by their own downstream guards.</item>
        /// </list>
        /// Static + pure so the reconcile matrix is unit-testable without Table Storage.
        /// </summary>
        internal static bool IsTerminalTransitionAllowed(string? existingStatus, SessionStatus incoming)
        {
            bool existingTerminal = existingStatus == SessionStatus.Succeeded.ToString()
                || existingStatus == SessionStatus.Failed.ToString()
                || existingStatus == SessionStatus.Incomplete.ToString();

            return incoming switch
            {
                SessionStatus.Succeeded => existingStatus != SessionStatus.Succeeded.ToString(),
                SessionStatus.Failed or SessionStatus.Incomplete => !existingTerminal,
                SessionStatus.AwaitingUser => !existingTerminal,
                SessionStatus.Stalled => existingStatus == SessionStatus.InProgress.ToString(),
                // Idempotency: the agent emits whiteglove_complete twice (raw Shell-Core event
                // + engine timeline event, ~1s apart). The second Pending write must not report
                // a "transition" — that fired duplicate Pre-Provisioning Completed webhooks.
                SessionStatus.Pending => existingStatus != SessionStatus.Pending.ToString(),
                _ => true,
            };
        }

        /// <summary>
        /// Computes the <c>ReconcileReason</c> to persist for a Succeeded transition — the
        /// operator-facing justification when the BACKEND (not the agent) declared the success.
        /// The reconcile hygiene clears FailureReason/FailureSnapshotJson on every Succeeded
        /// write, so without this field a sweep-reconciled session (session 294ab5b4) is
        /// indistinguishable from an agent-reported completion.
        /// <list type="bullet">
        /// <item>Admin-marked successes return null: attribution lives in AdminMarkedAction ("manual" badge).</item>
        /// <item>A caller-supplied reason (the maintenance sweep passes its classifier verdict) is persisted verbatim.</item>
        /// <item>A reason-less upgrade of a prior Failed/Incomplete/AwaitingUser verdict (late completion
        /// reconcile) synthesizes a text from the prior status.</item>
        /// <item>Normal agent completions (prior InProgress/Stalled/Pending, no reason) return null — the
        /// field stays absent.</item>
        /// </list>
        /// Static + pure so the matrix is unit-testable without Table Storage.
        /// </summary>
        internal static string? ComputeReconcileReason(string? existingStatus, string? reason, string? adminMarkedAction)
        {
            if (!string.IsNullOrEmpty(adminMarkedAction))
                return null;

            if (!string.IsNullOrEmpty(reason))
                return reason;

            bool priorWasBackendVerdictOrFailure = existingStatus == SessionStatus.Failed.ToString()
                || existingStatus == SessionStatus.Incomplete.ToString()
                || existingStatus == SessionStatus.AwaitingUser.ToString();
            return priorWasBackendVerdictOrFailure
                ? $"Late completion report received — upgraded prior '{existingStatus}' verdict"
                : null;
        }

        /// <summary>
        /// Decides whether a status write overrides a prior VERDICT and must therefore preserve
        /// it in <c>PriorStatus</c>/<c>PriorVerdictPath</c> — the correction stream the verdict
        /// calibration aggregate counts (admin mark, late agent completion upgrading a sweep
        /// Incomplete, retro-reclassification). Only a prior Succeeded/Failed/Incomplete/
        /// AwaitingUser counts as a verdict; a stall marker healing back to InProgress is not a
        /// correction. Same-status writes (AwaitingUser refresh) keep the original prior. Null =
        /// nothing to preserve. Static + pure so the matrix is unit-testable without Table Storage.
        /// </summary>
        internal static (string PriorStatus, string PriorVerdictPath)? ComputePriorVerdict(
            string? existingStatus, string? existingVerdictPath, SessionStatus incoming)
        {
            if (string.IsNullOrEmpty(existingStatus) || string.IsNullOrEmpty(existingVerdictPath))
                return null;
            if (existingStatus == incoming.ToString())
                return null;

            bool existingIsVerdict = existingStatus == SessionStatus.Succeeded.ToString()
                || existingStatus == SessionStatus.Failed.ToString()
                || existingStatus == SessionStatus.Incomplete.ToString()
                || existingStatus == SessionStatus.AwaitingUser.ToString();
            return existingIsVerdict ? (existingStatus!, existingVerdictPath!) : null;
        }

        /// <summary>
        /// Stamps <c>VerdictPath</c> (always — every status write declares its origin, unlike
        /// FailureSource which is Failed-only) and the prior-verdict pair when
        /// <see cref="ComputePriorVerdict"/> says the write overrides one. Shared by the normal and
        /// the ETag-exhaustion force path so both stay in lock-step.
        /// </summary>
        private static void ApplyVerdictPath(TableEntity update, TableEntity existing, SessionStatus status, string verdictPath)
        {
            update["VerdictPath"] = verdictPath;
            var prior = ComputePriorVerdict(existing.GetString("Status"), existing.GetString("VerdictPath"), status);
            if (prior.HasValue)
            {
                update["PriorStatus"] = prior.Value.PriorStatus;
                update["PriorVerdictPath"] = prior.Value.PriorVerdictPath;
            }
        }

        public async Task<bool> UpdateSessionStatusAsync(string tenantId, string sessionId, SessionStatus status, string verdictPath, EnrollmentPhase? currentPhase = null, string? failureReason = null, DateTime? completedAt = null, DateTime? earliestEventTimestamp = null, DateTime? latestEventTimestamp = null, bool? isPreProvisioned = null, bool? isUserDriven = null, DateTime? resumedAt = null, DateTime? stalledAt = null, bool clearStalledAt = false, bool clearFailureReason = false, string? failureSource = null, string? adminMarkedAction = null, string? failureSnapshotJson = null, bool allowTerminalReclassification = false, bool espSoftFailure = false, string? completionSource = null)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));
            SecurityValidator.EnsureValidGuid(sessionId, nameof(sessionId));
            if (string.IsNullOrWhiteSpace(verdictPath))
                throw new ArgumentException("Every status write must declare its VerdictPath (see VerdictPaths)", nameof(verdictPath));

            const int maxRetries = 5;
            int retryCount = 0;

            while (retryCount < maxRetries)
            {
                try
                {
                    var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);

                    // Read the existing entity to check idempotency guards and compute derived fields
                    var entity = await tableClient.GetEntityAsync<TableEntity>(tenantId, sessionId);
                    var session = entity.Value;

                    // Terminal / reconcile transition gate (tasks/enrollment-status-reclassification.md):
                    // a genuine completion (Succeeded) may UPGRADE a prior Failed/Incomplete/AwaitingUser
                    // verdict — a device that reached the desktop is enrolled regardless of an earlier timeout
                    // guess — but the silent-terminal verdicts (Failed/Incomplete) and AwaitingUser never
                    // overwrite an existing terminal. Non-terminal incoming statuses fall through to their
                    // own guards below.
                    var existingStatusStr = session.GetString("Status");
                    // allowTerminalReclassification (admin retro-reconcile ONLY, misclassification
                    // audit 2026-07-16): permits rewriting an existing terminal verdict — e.g. a
                    // legacy pre-classifier "Session timed out" Failed graduating to Incomplete.
                    // Hand-marked sessions stay untouchable (checked below), and an idempotent
                    // same-status write is still refused.
                    if (allowTerminalReclassification)
                    {
                        if (existingStatusStr == status.ToString())
                        {
                            _logger.LogInformation($"Session {sessionId}: reclassification to identical status '{status}' — no-op");
                            return false;
                        }
                        if (!string.IsNullOrEmpty(session.GetString("AdminMarkedAction")))
                        {
                            _logger.LogInformation($"Session {sessionId}: admin-marked terminal — reclassification refused");
                            return false;
                        }
                    }
                    else if (!IsTerminalTransitionAllowed(existingStatusStr, status))
                    {
                        _logger.LogInformation($"Session {sessionId}: transition '{existingStatusStr}' → '{status}' not allowed (terminal/reconcile guard), skipping");
                        return false;
                    }

                    // Preserve an administrator's explicit terminal decision: the late-completion reconcile
                    // (Succeeded upgrading a Failed/Incomplete row) must never silently override a session an
                    // admin marked terminal by hand (AdminMarkedAction is set only by the Mark*Session functions).
                    if (status == SessionStatus.Succeeded
                        && !string.IsNullOrEmpty(session.GetString("AdminMarkedAction"))
                        && (existingStatusStr == SessionStatus.Failed.ToString()
                            || existingStatusStr == SessionStatus.Incomplete.ToString()))
                    {
                        _logger.LogInformation($"Session {sessionId}: admin-marked terminal '{existingStatusStr}', not auto-reconciling to Succeeded");
                        return false;
                    }

                    // Build a Merge update with only the fields that actually change
                    var update = new TableEntity(tenantId, sessionId);

                    // Status transitions from EventIngestProcessor: Succeeded, Failed, Pending, Stalled,
                    // and InProgress (the last one only for healing a Stalled session back to active).
                    // Stalled comes only from InProgress (IsTerminalTransitionAllowed), so a Pending
                    // (WhiteGlove) session — long-lived on purpose, resumed by re-registration — never stalls.

                    // Guard: only allow InProgress transition if the current state is Stalled (healing).
                    // Other callers must not regress terminal or Pending state via this path.
                    if (status == SessionStatus.InProgress && existingStatusStr != SessionStatus.Stalled.ToString())
                    {
                        _logger.LogInformation($"Session {sessionId} is in state '{existingStatusStr}', not Stalled — InProgress heal no-op");
                        return false;
                    }

                    update["Status"] = status.ToString();
                    ApplyVerdictPath(update, session, status, verdictPath);

                    // Update current phase if provided.
                    if (currentPhase.HasValue)
                    {
                        update["CurrentPhase"] = (int)currentPhase.Value;
                    }

                    // Materialize the terminal phase regardless of the phase carried by the
                    // triggering event. The V2 DecisionEngine emits enrollment_complete /
                    // enrollment_failed with Phase=Unknown (feedback_phase_strategy forbids
                    // non-phase events from declaring a phase), which would otherwise leave
                    // CurrentPhase at -1 (or its previous in-flight value) on terminal sessions
                    // and break the Web UI PhaseTimeline. Backend is the right place to
                    // materialize the "terminal => Complete/Failed" invariant.
                    if (status == SessionStatus.Succeeded)
                    {
                        update["CurrentPhase"] = (int)EnrollmentPhase.Complete;
                        // Reconcile hygiene: a session that (re)reaches Succeeded carries no failure reason or
                        // snapshot — clear anything left from a prior Failed/Incomplete/AwaitingUser verdict so
                        // a late-completed device doesn't keep showing a stale "timed out" reason.
                        update["FailureReason"] = string.Empty;
                        update["FailureSnapshotJson"] = string.Empty;
                        // Transparency: when the backend (not the agent) declares the success — sweep
                        // reconcile or late-completion upgrade — the justification the hygiene above
                        // just wiped must survive somewhere operators can see it.
                        var reconcileReason = ComputeReconcileReason(existingStatusStr, failureReason, adminMarkedAction);
                        if (reconcileReason != null)
                            update["ReconcileReason"] = reconcileReason;

                        // Soft-failure marker (Continue-Anyway observation / advisory-defang):
                        // the session succeeded, but the ESP demonstrably gave up on at least
                        // one blocking item first. Rendered as the amber "completed with
                        // issues" badge. Only ever stamped alongside a Succeeded transition —
                        // absence means a clean success.
                        if (espSoftFailure)
                        {
                            update["EspSoftFailure"] = true;
                            if (!string.IsNullOrEmpty(completionSource))
                                update["CompletionSource"] = completionSource;
                        }
                    }
                    else if (status == SessionStatus.Failed)
                    {
                        update["CurrentPhase"] = (int)EnrollmentPhase.Failed;
                    }

                    // Align StartedAt with the earliest event timestamp provided by the caller
                    // (plausibility-guarded — one skewed event must not re-anchor the session).
                    var currentStartedAt = session.GetDateTimeOffset("StartedAt")?.UtcDateTime ?? DateTime.MaxValue;
                    var safeEarliestEventTimestamp = SanitizeEarliestEventTimestamp(earliestEventTimestamp, currentStartedAt, sessionId);
                    if (safeEarliestEventTimestamp.HasValue && safeEarliestEventTimestamp.Value < currentStartedAt)
                    {
                        update["StartedAt"] = EnsureUtc(safeEarliestEventTimestamp.Value);
                    }

                    // Set completion time if succeeded or failed
                    if (status == SessionStatus.Succeeded || status == SessionStatus.Failed)
                    {
                        var effectiveCompletedAt = EnsureUtc(ResolveCompletionTimestamp(
                            completedAt,
                            session.GetDateTimeOffset("LastEventAt")?.UtcDateTime,
                            DateTime.UtcNow));
                        update["CompletedAt"] = effectiveCompletedAt;

                        // Check if this is a WhiteGlove session with a stored Part 1 duration
                        var existingIsPreProvisioned = session.GetBoolean("IsPreProvisioned") ?? false;
                        var existingResumedAt = session.GetDateTimeOffset("ResumedAt")?.UtcDateTime;
                        var existingDurationSeconds = SafeGetInt32(session, "DurationSeconds");

                        if (existingIsPreProvisioned && existingResumedAt.HasValue && existingDurationSeconds.HasValue)
                        {
                            // WhiteGlove: combined duration = Part 1 (stored) + Part 2 (ResumedAt → completion)
                            // This excludes the pause between pre-provisioning and user enrollment.
                            var part2Seconds = (int)(effectiveCompletedAt - existingResumedAt.Value).TotalSeconds;
                            if (part2Seconds > 0)
                                update["DurationSeconds"] = existingDurationSeconds.Value + part2Seconds;
                        }
                        else
                        {
                            // Standard session (or WhiteGlove without stored Part 1 data — fallback):
                            // Read earliest event from Events table — authoritative source, immune to
                            // concurrent StartedAt update races. This is a single-row lookup (maxPerPage: 1)
                            // and only happens once per session lifecycle (at completion). Same
                            // plausibility guard as the anchor: one skewed stored event must not
                            // stretch the duration by hours.
                            var earliestStoredEvent = SanitizeEarliestEventTimestamp(
                                await GetEarliestSessionEventTimestampAsync(tenantId, sessionId), currentStartedAt, sessionId);
                            var durationStart = earliestStoredEvent ?? currentStartedAt;
                            if (safeEarliestEventTimestamp.HasValue && safeEarliestEventTimestamp.Value < durationStart)
                                durationStart = safeEarliestEventTimestamp.Value;

                            if (durationStart < effectiveCompletedAt)
                                update["DurationSeconds"] = (int)(effectiveCompletedAt - durationStart).TotalSeconds;
                        }
                        // EventCount/RebootCount are NOT reconciled here. The ingest path runs the
                        // authoritative recount (ReconcileSessionCountersAsync) as the LAST counter
                        // write — after IncrementSessionEventCountAsync — so it can't be re-inflated
                        // by the generic increment, and it also covers the already-terminal
                        // batch-replay case where this method early-returns. Reconciling here
                        // (before the increment, and only on the normal non-force path) would do
                        // neither.
                    }
                    // WhiteGlove Part 1 complete: compute and store Part 1 duration (earliest event → latest event).
                    // This value is used by the dashboard and serves as the authoritative Part 1 duration
                    // for future Part 2 combined-duration calculations.
                    else if (status == SessionStatus.Pending)
                    {
                        if (latestEventTimestamp.HasValue)
                        {
                            // Same plausibility guard as the completion path (session df1fcf47:
                            // this exact block computed the inflated 8h15m WG Part 1 duration).
                            var earliestStoredEvent = SanitizeEarliestEventTimestamp(
                                await GetEarliestSessionEventTimestampAsync(tenantId, sessionId), currentStartedAt, sessionId);
                            var durationStart = earliestStoredEvent ?? currentStartedAt;
                            if (safeEarliestEventTimestamp.HasValue && safeEarliestEventTimestamp.Value < durationStart)
                                durationStart = safeEarliestEventTimestamp.Value;

                            if (durationStart < latestEventTimestamp.Value)
                                update["DurationSeconds"] = (int)(latestEventTimestamp.Value - durationStart).TotalSeconds;
                        }
                    }
                    // Incomplete is terminal but not a completion — stamp a terminal timestamp so the
                    // session reads as closed, but do NOT compute DurationSeconds (a ~grace-length span
                    // would skew duration stats, and Incomplete is excluded from those anyway).
                    else if (status == SessionStatus.Incomplete)
                    {
                        update["CompletedAt"] = EnsureUtc(ResolveCompletionTimestamp(
                            completedAt,
                            session.GetDateTimeOffset("LastEventAt")?.UtcDateTime,
                            DateTime.UtcNow));
                    }

                    // Track the most recent event timestamp for excessive data sender detection
                    if (latestEventTimestamp.HasValue)
                    {
                        var currentLastEventAt = session.GetDateTimeOffset("LastEventAt")?.UtcDateTime;
                        if (!currentLastEventAt.HasValue || latestEventTimestamp.Value > currentLastEventAt.Value)
                            update["LastEventAt"] = EnsureUtc(latestEventTimestamp.Value);
                    }

                    // Set the reason string for the sweep-authored states. Failed keeps its failure
                    // reason; Incomplete and AwaitingUser carry the informational classification reason
                    // (same field reuse as the Stalled path below), so the UI can explain the state.
                    if ((status == SessionStatus.Failed || status == SessionStatus.Incomplete || status == SessionStatus.AwaitingUser)
                        && !string.IsNullOrEmpty(failureReason))
                    {
                        update["FailureReason"] = failureReason;
                    }

                    // Persist the failure-state snapshot when provided. Only the maintenance
                    // 5h-timeout path supplies this today (Hybrid User-Driven completion-gap
                    // fix, 2026-05-01); other terminal paths leave the field untouched, which
                    // is fine — null/empty means "no snapshot available" and the UI falls back
                    // to the existing FailureReason rendering.
                    if ((status == SessionStatus.Failed || status == SessionStatus.Incomplete || status == SessionStatus.AwaitingUser)
                        && !string.IsNullOrEmpty(failureSnapshotJson))
                    {
                        update["FailureSnapshotJson"] = failureSnapshotJson;
                    }

                    // Record the origin of a Failed status (agent / rule:<id> / manual). When the caller
                    // passes null we leave the existing value untouched — concurrent updates from different
                    // sources shouldn't stomp on each other's attribution.
                    if (status == SessionStatus.Failed && !string.IsNullOrEmpty(failureSource))
                    {
                        update["FailureSource"] = failureSource;
                    }
                    // Heal: clear attribution when the session is un-failed (e.g. back to InProgress).
                    if (clearFailureReason)
                    {
                        update["FailureSource"] = string.Empty;
                    }

                    // AdminMarkedAction marks an administrator-driven terminal override — set only by
                    // MarkSessionSucceededFunction / MarkSessionFailedFunction. This is the authoritative
                    // trigger for the AdminAction response-field sent to agents: an agent-reported
                    // terminal (status=Succeeded/Failed with this field null) does NOT fire AdminAction.
                    if (!string.IsNullOrEmpty(adminMarkedAction))
                    {
                        update["AdminMarkedAction"] = adminMarkedAction;
                    }

                    // Set IsPreProvisioned flag atomically with the status update (WhiteGlove)
                    if (isPreProvisioned.HasValue)
                    {
                        update["IsPreProvisioned"] = isPreProvisioned.Value;
                    }

                    // Set IsUserDriven flag atomically (WhiteGlove Part 1 → false, Part 2 → true)
                    if (isUserDriven.HasValue)
                    {
                        update["IsUserDriven"] = isUserDriven.Value;
                    }

                    // Store ResumedAt timestamp for WhiteGlove Part 2 (user enrollment start).
                    // Used to compute Duration 2 (user enrollment only) for Teams notifications.
                    if (resumedAt.HasValue)
                    {
                        update["ResumedAt"] = EnsureUtc(resumedAt.Value);
                    }

                    // Stalled-state bookkeeping: the agent emits session_stalled after 60 min idle,
                    // or the hourly session sweep sets the state for completely silent agents.
                    if (stalledAt.HasValue)
                    {
                        update["StalledAt"] = EnsureUtc(stalledAt.Value);
                        if (!string.IsNullOrEmpty(failureReason))
                            update["FailureReason"] = failureReason;
                    }

                    // Heal: clear StalledAt + Stalled-phase FailureReason when the session goes
                    // back to InProgress (a new real event proved the agent is alive again).
                    if (clearStalledAt)
                    {
                        update["StalledAt"] = (DateTime?)null;
                    }
                    if (clearFailureReason)
                    {
                        update["FailureReason"] = string.Empty;
                    }

                    // Merge mode: only the fields set above are written; all other fields remain untouched.
                    // This drastically reduces ETag conflicts when concurrent requests update different fields.
                    await tableClient.UpdateEntityAsync(update, session.ETag, TableUpdateMode.Merge);

                    // Dual-write: keep SessionsIndex in sync (StartedAt-shift → full upsert, else merge).
                    await SyncSessionIndexAsync(tenantId, sessionId, session, update, currentStartedAt, safeEarliestEventTimestamp);

                    _logger.LogInformation($"Updated session {sessionId} status to {status}");
                    return true;
                }
                catch (Azure.RequestFailedException ex) when (ex.Status == 412) // Precondition Failed (ETag conflict)
                {
                    retryCount++;
                    if (retryCount >= maxRetries)
                    {
                        // All ETag-based retries exhausted. Perform one final unconditional write
                        // to guarantee the status transition succeeds. This is safe because:
                        // 1. Merge mode only touches fields we explicitly set
                        // 2. We re-read and re-check the idempotency guard below
                        // 3. The fields we write are authoritative from this code path
                        _logger.LogWarning($"Session {sessionId}: ETag retries exhausted, attempting unconditional merge write for status={status}");

                        try
                        {
                            var forceTableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);
                            var freshEntity = await forceTableClient.GetEntityAsync<TableEntity>(tenantId, sessionId);
                            var freshSession = freshEntity.Value;

                            // Re-check the transition guard against the freshly-read status using the
                            // SAME pure predicate as the normal path (IsTerminalTransitionAllowed) — the
                            // old hard-coded Succeeded/Failed check predated Incomplete/AwaitingUser and
                            // would let an unconditional force-write regress a terminal that landed during
                            // our retries (e.g. an Incomplete verdict stomping a concurrently-written
                            // Succeeded/Failed, or a second Incomplete overwriting the first).
                            var freshStatusStr = freshSession.GetString("Status");
                            // Mirror the normal path's override semantics (admin retro-reconcile):
                            // same-status and admin-marked rows stay refused even under override.
                            if (allowTerminalReclassification)
                            {
                                if (freshStatusStr == status.ToString()
                                    || !string.IsNullOrEmpty(freshSession.GetString("AdminMarkedAction")))
                                {
                                    _logger.LogInformation($"Session {sessionId}: reclassification force write refused (same status or admin-marked)");
                                    return false;
                                }
                            }
                            else if (!IsTerminalTransitionAllowed(freshStatusStr, status))
                            {
                                _logger.LogInformation($"Session {sessionId}: transition '{freshStatusStr}' → '{status}' not allowed (terminal/reconcile guard), skipping force write");
                                return false;
                            }

                            // Preserve an administrator's explicit terminal decision — mirror the normal
                            // path: a late-completion reconcile (Succeeded upgrading Failed/Incomplete) must
                            // never silently override a session an admin marked terminal by hand.
                            if (status == SessionStatus.Succeeded
                                && !string.IsNullOrEmpty(freshSession.GetString("AdminMarkedAction"))
                                && (freshStatusStr == SessionStatus.Failed.ToString()
                                    || freshStatusStr == SessionStatus.Incomplete.ToString()))
                            {
                                _logger.LogInformation($"Session {sessionId}: admin-marked terminal '{freshStatusStr}', not auto-reconciling to Succeeded (force path)");
                                return false;
                            }

                            var forceUpdate = new TableEntity(tenantId, sessionId);

                            forceUpdate["Status"] = status.ToString();
                            ApplyVerdictPath(forceUpdate, freshSession, status, verdictPath);

                            if (currentPhase.HasValue)
                                forceUpdate["CurrentPhase"] = (int)currentPhase.Value;

                            // Codex follow-up (882fef64 PR3-PR5 review): mirror the
                            // terminal-phase override from the normal path (line ~1019). V2
                            // emits enrollment_complete / enrollment_failed with Phase=Unknown
                            // (per feedback_phase_strategy), so currentPhase.HasValue is false
                            // here. Without this override the force-update path leaves
                            // CurrentPhase at its prior (in-flight or -1) value forever
                            // when ETag retries are exhausted exactly at terminal transition.
                            if (status == SessionStatus.Succeeded)
                            {
                                forceUpdate["CurrentPhase"] = (int)EnrollmentPhase.Complete;
                                // Mirror the normal path: a (re)Succeeded session carries no failure
                                // reason/snapshot — clear anything left from a prior Failed/Incomplete/
                                // AwaitingUser verdict so a late-completed device shows no stale reason.
                                forceUpdate["FailureReason"] = string.Empty;
                                forceUpdate["FailureSnapshotJson"] = string.Empty;
                                // Mirror the normal path's backend-verdict transparency (computed against
                                // the FRESH status so the synthesized upgrade text names the right prior).
                                var forceReconcileReason = ComputeReconcileReason(freshStatusStr, failureReason, adminMarkedAction);
                                if (forceReconcileReason != null)
                                    forceUpdate["ReconcileReason"] = forceReconcileReason;
                                // Mirror the normal path's soft-failure marker.
                                if (espSoftFailure)
                                {
                                    forceUpdate["EspSoftFailure"] = true;
                                    if (!string.IsNullOrEmpty(completionSource))
                                        forceUpdate["CompletionSource"] = completionSource;
                                }
                            }
                            else if (status == SessionStatus.Failed)
                            {
                                forceUpdate["CurrentPhase"] = (int)EnrollmentPhase.Failed;
                            }

                            var freshStartedAt = freshSession.GetDateTimeOffset("StartedAt")?.UtcDateTime ?? DateTime.MaxValue;
                            // Re-sanitize against the FRESH anchor (mirror of the normal path's guard).
                            var safeForceEarliestEventTimestamp = SanitizeEarliestEventTimestamp(earliestEventTimestamp, freshStartedAt, sessionId);
                            if (safeForceEarliestEventTimestamp.HasValue && safeForceEarliestEventTimestamp.Value < freshStartedAt)
                                forceUpdate["StartedAt"] = EnsureUtc(safeForceEarliestEventTimestamp.Value);

                            if (status == SessionStatus.Succeeded || status == SessionStatus.Failed)
                            {
                                var effectiveCompletedAt = EnsureUtc(ResolveCompletionTimestamp(
                                    completedAt,
                                    freshSession.GetDateTimeOffset("LastEventAt")?.UtcDateTime,
                                    DateTime.UtcNow));
                                forceUpdate["CompletedAt"] = effectiveCompletedAt;

                                var freshIsPreProvisioned = freshSession.GetBoolean("IsPreProvisioned") ?? false;
                                var freshResumedAt = freshSession.GetDateTimeOffset("ResumedAt")?.UtcDateTime;
                                var freshDurationSeconds = SafeGetInt32(freshSession, "DurationSeconds");

                                if (freshIsPreProvisioned && freshResumedAt.HasValue && freshDurationSeconds.HasValue)
                                {
                                    // WhiteGlove: combined duration = Part 1 (stored) + Part 2 (ResumedAt → completion)
                                    var part2Seconds = (int)(effectiveCompletedAt - freshResumedAt.Value).TotalSeconds;
                                    if (part2Seconds > 0)
                                        forceUpdate["DurationSeconds"] = freshDurationSeconds.Value + part2Seconds;
                                }
                                else
                                {
                                    var earliestStoredEvent = SanitizeEarliestEventTimestamp(
                                        await GetEarliestSessionEventTimestampAsync(tenantId, sessionId), freshStartedAt, sessionId);
                                    var durationStart = earliestStoredEvent ?? freshStartedAt;
                                    if (safeForceEarliestEventTimestamp.HasValue && safeForceEarliestEventTimestamp.Value < durationStart)
                                        durationStart = safeForceEarliestEventTimestamp.Value;

                                    if (durationStart < effectiveCompletedAt)
                                        forceUpdate["DurationSeconds"] = (int)(effectiveCompletedAt - durationStart).TotalSeconds;
                                }
                            }
                            else if (status == SessionStatus.Pending)
                            {
                                if (latestEventTimestamp.HasValue)
                                {
                                    var earliestStoredEvent = SanitizeEarliestEventTimestamp(
                                        await GetEarliestSessionEventTimestampAsync(tenantId, sessionId), freshStartedAt, sessionId);
                                    var durationStart = earliestStoredEvent ?? freshStartedAt;
                                    if (safeForceEarliestEventTimestamp.HasValue && safeForceEarliestEventTimestamp.Value < durationStart)
                                        durationStart = safeForceEarliestEventTimestamp.Value;

                                    if (durationStart < latestEventTimestamp.Value)
                                        forceUpdate["DurationSeconds"] = (int)(latestEventTimestamp.Value - durationStart).TotalSeconds;
                                }
                            }
                            // Mirror the normal path: Incomplete is terminal but not a completion — stamp a
                            // terminal timestamp so the session reads as closed, but do NOT compute
                            // DurationSeconds (a ~grace-length span would skew stats, and Incomplete is
                            // excluded from those anyway). AwaitingUser is non-terminal → no CompletedAt.
                            else if (status == SessionStatus.Incomplete)
                            {
                                forceUpdate["CompletedAt"] = EnsureUtc(ResolveCompletionTimestamp(
                                    completedAt,
                                    freshSession.GetDateTimeOffset("LastEventAt")?.UtcDateTime,
                                    DateTime.UtcNow));
                            }

                            if (latestEventTimestamp.HasValue)
                            {
                                var freshLastEventAt = freshSession.GetDateTimeOffset("LastEventAt")?.UtcDateTime;
                                if (!freshLastEventAt.HasValue || latestEventTimestamp.Value > freshLastEventAt.Value)
                                    forceUpdate["LastEventAt"] = EnsureUtc(latestEventTimestamp.Value);
                            }

                            // Mirror the normal path: Incomplete/AwaitingUser carry the classification
                            // reason too (same field reuse as Failed), not just Failed — otherwise the
                            // force-merge fallback persists a reason-less Incomplete/AwaitingUser under
                            // ETag contention and the UI can't explain the state.
                            if ((status == SessionStatus.Failed || status == SessionStatus.Incomplete || status == SessionStatus.AwaitingUser)
                                && !string.IsNullOrEmpty(failureReason))
                                forceUpdate["FailureReason"] = failureReason;

                            // Mirror the FailureSnapshotJson from the regular path so the force-merge
                            // fallback never silently drops the snapshot — the maintenance timeout path
                            // supplies it for Incomplete/AwaitingUser as well, not only Failed.
                            if ((status == SessionStatus.Failed || status == SessionStatus.Incomplete || status == SessionStatus.AwaitingUser)
                                && !string.IsNullOrEmpty(failureSnapshotJson))
                                forceUpdate["FailureSnapshotJson"] = failureSnapshotJson;

                            // Mirror FailureSource (failure attribution: agent / rule:<id> / manual)
                            // from the regular path — otherwise the force-merge fallback silently
                            // drops the origin of a Failed status under ETag contention.
                            if (status == SessionStatus.Failed && !string.IsNullOrEmpty(failureSource))
                                forceUpdate["FailureSource"] = failureSource;

                            // Mirror AdminMarkedAction — the authoritative trigger for the
                            // AdminAction response-field sent to agents (set only by Mark
                            // Succeeded/Failed). Dropping it here would silently neutralize an
                            // administrator-driven terminal override exactly when ETag retries
                            // are exhausted at the terminal transition.
                            if (!string.IsNullOrEmpty(adminMarkedAction))
                                forceUpdate["AdminMarkedAction"] = adminMarkedAction;

                            if (isPreProvisioned.HasValue)
                                forceUpdate["IsPreProvisioned"] = isPreProvisioned.Value;

                            if (isUserDriven.HasValue)
                                forceUpdate["IsUserDriven"] = isUserDriven.Value;

                            if (resumedAt.HasValue)
                                forceUpdate["ResumedAt"] = EnsureUtc(resumedAt.Value);

                            // Mirror the stalled-state bookkeeping + heal from the normal path —
                            // otherwise the force-merge fallback drops a stall marker (or keeps a
                            // healed session visually stalled) exactly when ETag retries are
                            // exhausted at the stall/heal transition.
                            if (stalledAt.HasValue)
                            {
                                forceUpdate["StalledAt"] = EnsureUtc(stalledAt.Value);
                                if (!string.IsNullOrEmpty(failureReason))
                                    forceUpdate["FailureReason"] = failureReason;
                            }
                            if (clearStalledAt)
                                forceUpdate["StalledAt"] = (DateTime?)null;
                            if (clearFailureReason)
                                forceUpdate["FailureReason"] = string.Empty;

                            // Unconditional merge write — ETag.All bypasses concurrency check
                            await forceTableClient.UpdateEntityAsync(forceUpdate, ETag.All, TableUpdateMode.Merge);

                            // Dual-write: keep SessionsIndex in sync (StartedAt-shift → full upsert, else merge).
                            await SyncSessionIndexAsync(tenantId, sessionId, freshSession, forceUpdate, freshStartedAt, safeForceEarliestEventTimestamp);

                            _logger.LogInformation($"Force-updated session {sessionId} status to {status} (unconditional merge after ETag exhaustion)");
                            return true;
                        }
                        catch (Exception forceEx)
                        {
                            _logger.LogError(forceEx, $"Force-write also failed for session {sessionId} status update to {status}");
                            return false;
                        }
                    }

                    // Exponential backoff with jitter to decorrelate concurrent retries
                    var baseDelay = 50 * (int)Math.Pow(2, retryCount - 1);
                    await Task.Delay(baseDelay + Random.Shared.Next(0, baseDelay));
                    _logger.LogDebug($"Retrying session {sessionId} update (attempt {retryCount}/{maxRetries}) after ETag conflict");
                }
                catch (Azure.RequestFailedException ex) when (ex.Status == 429 || ex.Status == 503 || ex.Status == 408)
                {
                    // Transient Azure Table Storage errors — retry with backoff instead of
                    // immediately returning false. Without this, a single throttle (429) or
                    // service hiccup (503/408) during the WhiteGlove drain causes the entire
                    // status update to fail silently, leaving the session in a broken state.
                    retryCount++;
                    if (retryCount >= maxRetries)
                    {
                        _logger.LogError(ex, $"Session {sessionId}: transient error {ex.Status} persisted after {maxRetries} retries for status={status}");
                        return false;
                    }

                    var baseDelay = 100 * (int)Math.Pow(2, retryCount - 1);
                    await Task.Delay(baseDelay + Random.Shared.Next(0, baseDelay));
                    _logger.LogWarning($"Session {sessionId}: transient error {ex.Status}, retrying (attempt {retryCount}/{maxRetries})");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"Failed to update session {sessionId} status");
                    return false;
                }
            }

            return false;
        }

        /// <summary>
        /// Increments the session event count without touching status or phase fields.
        /// Uses Merge mode to safely handle concurrent updates.
        /// The caller provides earliestEventTimestamp from the current batch;
        /// no redundant Events-table scan is performed here.
        /// The read is projected to <see cref="SessionRowProjections.IngestSnapshot"/> (the hot
        /// path never pays for the whole row) and the post-merge values of that slice come back as
        /// a <see cref="SessionIngestSnapshot"/> so the ingest hot path can skip its follow-up read;
        /// null on missing row / exhausted retries / error.
        /// <para>
        /// Retry semantics: these read-modify-write increments are NOT idempotent under the
        /// agent's at-least-once retry (rows dedupe, counters double). EventCount and RebootCount
        /// are self-corrected at terminal transitions by <see cref="ReconcileSessionCountersAsync"/>;
        /// PlatformScriptCount/RemediationScriptCount stay increment-only — their drift is bounded
        /// (scripts per session are few) and no enforcement heuristic reads them.
        /// </para>
        /// <para>
        /// <paramref name="upload"/> (the batch's stored events) feeds the session's server-time
        /// tracker in the same write, see <see cref="StageServerTimeUpload"/>.
        /// </para>
        /// </summary>
        public async Task<SessionIngestSnapshot?> IncrementSessionEventCountAsync(string tenantId, string sessionId, int increment, DateTime? earliestEventTimestamp = null, DateTime? latestEventTimestamp = null, EnrollmentPhase? currentPhase = null, int platformScriptIncrement = 0, int remediationScriptIncrement = 0, int rebootIncrement = 0, IReadOnlyList<EnrollmentEvent>? upload = null)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));
            SecurityValidator.EnsureValidGuid(sessionId, nameof(sessionId));

            const int maxRetries = 5;
            int retryCount = 0;

            while (retryCount < maxRetries)
            {
                try
                {
                    var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);
                    var entityResponse = await tableClient.GetEntityIfExistsAsync<TableEntity>(tenantId, sessionId, select: SessionRowProjections.IngestSnapshot);
                    if (!entityResponse.HasValue)
                    {
                        _logger.LogWarning("Session {SessionId} not found when incrementing event count — session may have been cleaned up or not yet registered", sessionId);
                        return null;
                    }
                    var entity = entityResponse.Value!;
                    var currentCount = entity.GetInt32("EventCount") ?? 0;

                    var update = new TableEntity(tenantId, sessionId)
                    {
                        ["EventCount"] = currentCount + increment
                    };

                    // Update current phase if a phase-change event was in the batch
                    if (currentPhase.HasValue)
                    {
                        update["CurrentPhase"] = (int)currentPhase.Value;
                    }

                    // Align StartedAt with the earliest event timestamp provided by the caller
                    // (plausibility-guarded — one skewed event must not re-anchor the session).
                    var currentStartedAt = entity.GetDateTimeOffset("StartedAt")?.UtcDateTime ?? DateTime.MaxValue;
                    var safeEarliestEventTimestamp = SanitizeEarliestEventTimestamp(earliestEventTimestamp, currentStartedAt, sessionId);
                    if (safeEarliestEventTimestamp.HasValue && safeEarliestEventTimestamp.Value < currentStartedAt)
                    {
                        update["StartedAt"] = EnsureUtc(safeEarliestEventTimestamp.Value);
                    }

                    // Track the most recent event timestamp for excessive data sender detection
                    if (latestEventTimestamp.HasValue)
                    {
                        var currentLastEventAt = entity.GetDateTimeOffset("LastEventAt")?.UtcDateTime;
                        if (!currentLastEventAt.HasValue || latestEventTimestamp.Value > currentLastEventAt.Value)
                            update["LastEventAt"] = EnsureUtc(latestEventTimestamp.Value);
                    }

                    // Server-frame ingest stamp. Reaching this method means a batch was just
                    // received, so "now" on the SERVER clock is the honest answer to "when did we
                    // last hear from this agent". LastEventAt above cannot answer that — it carries
                    // the device's clock frame and its timezone skew. Written unconditionally (not
                    // guarded by latestEventTimestamp) because an empty-timestamp batch is still
                    // contact from the agent.
                    update["LastIngestAt"] = EnsureUtc(DateTime.UtcNow);

                    // Increment script execution counters
                    if (platformScriptIncrement > 0)
                    {
                        var current = entity.GetInt32("PlatformScriptCount") ?? 0;
                        update["PlatformScriptCount"] = current + platformScriptIncrement;
                    }
                    if (remediationScriptIncrement > 0)
                    {
                        var current = entity.GetInt32("RemediationScriptCount") ?? 0;
                        update["RemediationScriptCount"] = current + remediationScriptIncrement;
                    }

                    // Incremental reboot count (live value during enrollment). Callers pass
                    // rebootIncrement=0 on terminal batches: there the ingest path instead runs
                    // ReconcileSessionCountersAsync as the LAST counter write (authoritative
                    // distinct count from the Events table), which self-corrects any at-least-once
                    // double-count accumulated here.
                    if (rebootIncrement > 0)
                    {
                        var current = entity.GetInt32("RebootCount") ?? 0;
                        update["RebootCount"] = current + rebootIncrement;
                    }

                    StageServerTimeUpload(entity, update, upload, _logger);

                    await tableClient.UpdateEntityAsync(update, entity.ETag, TableUpdateMode.Merge);

                    // Dual-write: keep SessionsIndex in sync (StartedAt-shift → full upsert, else merge).
                    await SyncSessionIndexAsync(tenantId, sessionId, entity, update, currentStartedAt, safeEarliestEventTimestamp);

                    // Apply the merged fields onto the projected RMW read and map the ingest slice —
                    // the post-merge snapshot the caller would otherwise re-read.
                    foreach (var kvp in update)
                    {
                        if (kvp.Key is "PartitionKey" or "RowKey" or "Timestamp" or "odata.etag")
                            continue;
                        entity[kvp.Key] = kvp.Value;
                    }
                    return MapToIngestSnapshot(entity);
                }
                catch (Azure.RequestFailedException ex) when (ex.Status == 412)
                {
                    retryCount++;
                    _metrics?.CasConflict("IncrementSessionEventCount", Constants.TableNames.Sessions,
                        retryCount >= maxRetries ? CasOutcome.Exhausted : CasOutcome.Retried);
                    if (retryCount >= maxRetries)
                    {
                        _logger.LogWarning($"Failed to increment event count for session {sessionId} after {maxRetries} retries due to ETag conflicts");
                        return null;
                    }
                    // Exponential backoff with jitter to decorrelate concurrent retries
                    var baseDelay = 50 * (int)Math.Pow(2, retryCount - 1);
                    await Task.Delay(baseDelay + Random.Shared.Next(0, baseDelay));
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"Failed to increment event count for session {sessionId}");
                    return null;
                }
            }

            return null;
        }

        /// <summary>
        /// Feeds one ingest upload to the session's <see cref="ServerTime.Tracker"/> and stages the
        /// changed state and server-clock twins onto <paramref name="update"/> (the same merge as the
        /// counters, so no extra round trip). A tracker begins only with the session's first upload
        /// (nothing counted yet) and only when that upload carries agent_started: a session already
        /// under way — every session in flight when this build arrived — or one that starts
        /// otherwise is not followed live and gets its twins from the terminal reconcile. No-op once
        /// the session has a CompletedAt (the reconcile owns the twins from then on), for uploads
        /// without send time (agents before the X-Send-Time-Utc header) and for a state of another
        /// format. Fail-soft: a tracker failure stages nothing and never costs the counter write.
        /// </summary>
        internal static void StageServerTimeUpload(TableEntity session, TableEntity update, IReadOnlyList<EnrollmentEvent>? upload, ILogger logger)
        {
            if (upload == null || upload.Count == 0 || upload[0].SentAt == null)
                return;

            try
            {
                if (session.GetDateTimeOffset("CompletedAt").HasValue)
                    return;

                var stored = session.GetString(ServerTimeStateColumn);
                ServerTime.Tracker? tracker;
                if (string.IsNullOrEmpty(stored))
                {
                    if ((session.GetInt32("EventCount") ?? 0) != 0)
                        return; // under way before this upload: not followed live
                    tracker = new ServerTime.Tracker();
                }
                else
                {
                    tracker = ServerTime.Tracker.FromJson(stored);
                    if (tracker == null)
                        return; // another format: the build that wrote it owns it
                }

                tracker.Absorb(upload.Select(ServerTime.Event.From).ToList());
                if (tracker.Runs == 0)
                    return; // the first upload carried no agent_started: not followed live
                var json = tracker.ToJson();
                if (json == stored)
                    return;
                var startedAtServer = tracker.StartedAtServer;
                var resumedAtServer = tracker.ResumedAtServer;

                update[ServerTimeStateColumn] = json;
                StageServerTimeTwin(session, update, StartedAtServerColumn, startedAtServer);
                StageServerTimeTwin(session, update, ResumedAtServerColumn, resumedAtServer);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Session {SessionId}: server-time tracker failed on an upload — nothing staged", session.RowKey);
            }
        }

        /// <summary>
        /// Stages the server-clock twins the rule gives over the session's full event stream, once
        /// the session has its CompletedAt (until then ingest's tracker owns them). Returns whether
        /// a twin changed. The tracker and the rule determine the same quantities, so a twin the
        /// rule cannot determine (no send time) has no live value either and stays absent.
        /// </summary>
        internal static bool StageServerTimeTwins(TableEntity session, TableEntity update, IReadOnlyList<ServerTime.Event> events)
        {
            var completedAt = session.GetDateTimeOffset("CompletedAt")?.UtcDateTime;
            if (completedAt == null)
                return false;

            var rule = ServerTime.Compute(events, completedAt, session.GetBoolean("IsPreProvisioned") ?? false);
            var changed = StageServerTimeTwin(session, update, StartedAtServerColumn, rule.Start);
            changed |= StageServerTimeTwin(session, update, ResumedAtServerColumn, rule.Part2Start);
            changed |= StageServerTimeTwin(session, update, CompletedAtServerColumn, rule.End);
            return changed;
        }

        private static bool StageServerTimeTwin(TableEntity session, TableEntity update, string column, DateTime? value)
        {
            if (value == null || session.GetDateTimeOffset(column)?.UtcDateTime == value.Value)
                return false;
            update[column] = EnsureUtc(value.Value);
            return true;
        }

        /// <summary>
        /// Reconciles the stored <c>EventCount</c> and <c>RebootCount</c> with the authoritative
        /// row counts from the Events table. The ingest path calls this as the LAST counter write
        /// on terminal batches (after <see cref="IncrementSessionEventCountAsync"/>), so it always
        /// wins over the per-batch incremental values — self-correcting any at-least-once retry
        /// double-count (event rows have deterministic RowKeys and dedupe on UpsertReplace; the
        /// read-modify-write increments do not) and covering already-terminal batch replays (where
        /// <c>UpdateSessionStatusAsync</c> early-returns without touching the row). Fail-soft: if
        /// the authoritative counts can't be determined (storage error → null), the live values
        /// are left untouched rather than being zeroed. Idempotent: no-ops when the row is
        /// already correct. PlatformScriptCount/RemediationScriptCount stay increment-only (their
        /// drift is bounded and they feed no enforcement heuristics; EventCount does).
        /// The same scan feeds the server-clock twins once the session has its CompletedAt
        /// (<see cref="StageServerTimeTwins"/>): every terminal seam funnels through here.
        /// Returns the skew-scan samples collected during the authoritative count's partition
        /// scan (CmTraceSkewTripwire input), or null when the scan itself failed — the counter
        /// reconcile outcome does not affect the returned scan.
        /// </summary>
        public async Task<SessionSkewScan?> ReconcileSessionCountersAsync(string tenantId, string sessionId)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));
            SecurityValidator.EnsureValidGuid(sessionId, nameof(sessionId));

            var authoritative = await CountSessionEventRowsAsync(tenantId, sessionId);
            if (!authoritative.HasValue)
                return null; // storage error — keep the incremental live values, do not zero them

            var (totalEvents, rebootEvents, skewScan, serverTimeEvents) = authoritative.Value;

            const int maxRetries = 5;
            int retryCount = 0;

            while (retryCount < maxRetries)
            {
                try
                {
                    var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);
                    var entityResponse = await tableClient.GetEntityIfExistsAsync<TableEntity>(tenantId, sessionId);
                    if (!entityResponse.HasValue)
                        return skewScan;
                    var entity = entityResponse.Value!;

                    // No-op when already correct — avoids a needless write + index sync on the
                    // common terminal-batch replay (and on the normal path once the live values
                    // already matched the events).
                    var update = new TableEntity(tenantId, sessionId);
                    bool drifted = false;
                    if ((entity.GetInt32("EventCount") ?? 0) != totalEvents)
                    {
                        update["EventCount"] = totalEvents;
                        drifted = true;
                    }
                    if ((entity.GetInt32("RebootCount") ?? 0) != rebootEvents)
                    {
                        update["RebootCount"] = rebootEvents;
                        drifted = true;
                    }
                    // Server-clock twins from the same scan, once the session has its CompletedAt.
                    // Fail-soft: a rule failure never costs the counter reconcile.
                    try
                    {
                        if (serverTimeEvents != null && StageServerTimeTwins(entity, update, serverTimeEvents))
                            drifted = true;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Session {SessionId}: server-time twins not reconciled", sessionId);
                    }
                    if (!drifted)
                        return skewScan;

                    var currentStartedAt = entity.GetDateTimeOffset("StartedAt")?.UtcDateTime ?? DateTime.MaxValue;

                    await tableClient.UpdateEntityAsync(update, entity.ETag, TableUpdateMode.Merge);

                    // Dual-write: keep SessionsIndex in sync (merge — no StartedAt shift here).
                    await SyncSessionIndexAsync(tenantId, sessionId, entity, update, currentStartedAt, null);

                    return skewScan;
                }
                catch (Azure.RequestFailedException ex) when (ex.Status == 412)
                {
                    retryCount++;
                    _metrics?.CasConflict("ReconcileSessionCounters", Constants.TableNames.Sessions,
                        retryCount >= maxRetries ? CasOutcome.Exhausted : CasOutcome.Retried);
                    if (retryCount >= maxRetries)
                    {
                        _logger.LogWarning($"Failed to reconcile session counters for session {sessionId} after {maxRetries} retries due to ETag conflicts");
                        return skewScan;
                    }
                    var baseDelay = 50 * (int)Math.Pow(2, retryCount - 1);
                    await Task.Delay(baseDelay + Random.Shared.Next(0, baseDelay));
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"Failed to reconcile session counters for session {sessionId}");
                    return skewScan;
                }
            }

            return skewScan;
        }

        /// <summary>
        /// Gets all events for a specific session. Fail-soft: storage exceptions degrade to an
        /// empty list (read-only UI/metrics surfaces prefer a blank timeline over a 500) — which
        /// makes a read FAILURE indistinguishable from a genuinely empty session. Callers whose
        /// retry semantics depend on observing failures (queue workers) must use
        /// <see cref="GetSessionEventsStrictAsync"/> instead.
        /// </summary>
        public async Task<List<EnrollmentEvent>> GetSessionEventsAsync(string tenantId, string sessionId, int maxResults = 1000)
        {
            // Validate before the catch — malformed GUIDs are caller bugs and must not be
            // masked as "no events" (same behaviour as before the strict/soft split).
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));
            SecurityValidator.EnsureValidGuid(sessionId, nameof(sessionId));

            try
            {
                return await GetSessionEventsStrictAsync(tenantId, sessionId, maxResults);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Failed to get events for session {sessionId}");
                return new List<EnrollmentEvent>();
            }
        }

        /// <summary>
        /// Strict variant of <see cref="GetSessionEventsAsync"/>: storage exceptions PROPAGATE.
        /// Used on the queue-worker paths (rule analysis, vulnerability correlation) where a
        /// swallowed read failure would convert a retryable transient fault into silent data
        /// loss — the worker would delete its message after "analyzing" a truncated stream.
        /// A genuinely empty session still returns an empty list (successful query, zero rows).
        /// </summary>
        public async Task<List<EnrollmentEvent>> GetSessionEventsStrictAsync(string tenantId, string sessionId, int maxResults = 1000)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));
            SecurityValidator.EnsureValidGuid(sessionId, nameof(sessionId));

            var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Events);
            var events = new List<EnrollmentEvent>();

            // Events are stored with PartitionKey = "{TenantId}_{SessionId}"
            var partitionKey = $"{tenantId}_{sessionId}";

            var query = tableClient.QueryAsync<TableEntity>(
                filter: $"PartitionKey eq '{partitionKey}'",
                maxPerPage: AzureTablesPaginator.ServerPageSize(maxResults)
            );

            await foreach (var entity in query)
            {
                events.Add(MapToEnrollmentEvent(entity));
            }

            // Sort by Sequence ascending — the authoritative event order
            // (assigned atomically via Interlocked.Increment on the agent)
            return events.OrderBy(e => e.Sequence).ToList();
        }

        /// <summary>
        /// Reads a single page of session events. Honours the supplied <paramref name="pageSize"/>
        /// and resumes from <paramref name="continuation"/> when supplied. The returned page's
        /// items are sorted by Sequence ascending; the next-page cursor is null when this was
        /// the last page.
        /// </summary>
        public async Task<RawPage<EnrollmentEvent>> GetSessionEventsPageAsync(
            string tenantId, string sessionId, int pageSize, string? continuation)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));
            SecurityValidator.EnsureValidGuid(sessionId, nameof(sessionId));
            if (pageSize < 1) throw new ArgumentOutOfRangeException(nameof(pageSize), "pageSize must be >= 1");

            try
            {
                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Events);
                var partitionKey = $"{tenantId}_{sessionId}";

                var (entities, nextRawToken) = await AzureTablesPaginator.FetchPageAsync<TableEntity>(
                    client: tableClient,
                    filter: $"PartitionKey eq '{partitionKey}'",
                    pageSize: pageSize,
                    continuation: continuation);

                var events = new List<EnrollmentEvent>(entities.Count);
                foreach (var entity in entities)
                {
                    events.Add(MapToEnrollmentEvent(entity));
                }
                events.Sort((a, b) => a.Sequence.CompareTo(b.Sequence));

                return new RawPage<EnrollmentEvent>(events, nextRawToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to get events page for session {SessionId}", sessionId);
                return RawPage<EnrollmentEvent>.Empty;
            }
        }

        /// <inheritdoc cref="ISessionRepository.GetSessionEventsScanPageAsync"/>
        public async Task<RawPage<EnrollmentEvent>> GetSessionEventsScanPageAsync(
            string tenantId, string sessionId, Func<EnrollmentEvent, bool> keep, int pageSize, string? continuation)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));
            SecurityValidator.EnsureValidGuid(sessionId, nameof(sessionId));
            if (pageSize < 1) throw new ArgumentOutOfRangeException(nameof(pageSize), "pageSize must be >= 1");

            var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Events);
            var scan = await FilledPageScan.RunAsync(
                FilledPageScan.TableReader(tableClient, $"PartitionKey eq '{tenantId}_{sessionId}'"),
                FilledPageScan.PerRow<EnrollmentEvent>(entity =>
                {
                    var evt = MapToEnrollmentEvent(entity);
                    return keep(evt) ? evt : null;
                }),
                continuation,
                FilledPageScanOptions.ForList(pageSize, freeText: false));
            var page = scan.ToRawPage();
            return page.WithItems(page.Items.OrderBy(e => e.Sequence).ToList());
        }

        /// <summary>
        /// Gets events for a specific session filtered by event type (server-side OData filter).
        /// Much more efficient than GetSessionEventsAsync when only one event type is needed.
        /// </summary>
        public async Task<List<EnrollmentEvent>> GetSessionEventsByTypeAsync(string tenantId, string sessionId, string eventType, int maxResults = 200)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));
            SecurityValidator.EnsureValidGuid(sessionId, nameof(sessionId));

            try
            {
                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Events);
                var events = new List<EnrollmentEvent>();

                var partitionKey = $"{tenantId}_{sessionId}";
                var filter = $"PartitionKey eq '{ODataSanitizer.EscapeValue(partitionKey)}' and EventType eq '{ODataSanitizer.EscapeValue(eventType)}'";

                var query = tableClient.QueryAsync<TableEntity>(
                    filter: filter,
                    maxPerPage: AzureTablesPaginator.ServerPageSize(maxResults)
                );

                await foreach (var entity in query)
                {
                    events.Add(MapToEnrollmentEvent(entity));
                }

                return events.OrderBy(e => e.Sequence).ToList();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to get events by type {EventType} for session {SessionId}", eventType, sessionId);
                return new List<EnrollmentEvent>();
            }
        }

        // Columns the metrics aggregation paths (PlatformMetricsService, AgentEfficiencyMetricsService)
        // need from an event row: EventType routes the event to its aggregation, DataJson carries the
        // snapshot payload, Sequence pins the authoritative sort, and the timestamp trio feeds
        // ResolveEventTimestamp (OccurredUtc column → RowKey decode → system Timestamp) plus the
        // ReceivedAt side of the delivery-latency delta. Severity/Phase/Message/Source are never read
        // by the metrics math and map to defaults via MapToEnrollmentEvent's null-safe getters.
        internal static readonly string[] AgentMetricsEventProjection =
            { "PartitionKey", "RowKey", "EventType", "DataJson", "Sequence", "ReceivedAt", BusinessTimestamp.OccurredUtcColumn, "Timestamp" };

        /// <summary>
        /// Builds the OData filter for <see cref="GetSessionEventsByTypesAsync"/>: partition scope
        /// plus an or-chain over the event types. Internal so the composition (escaping, grouping)
        /// is unit-testable without a live table.
        /// </summary>
        internal static string BuildEventTypesFilter(string partitionKey, IReadOnlyCollection<string> eventTypes)
        {
            var typeClauses = string.Join(" or ", eventTypes.Select(t => $"EventType eq '{ODataSanitizer.EscapeValue(t)}'"));
            return $"PartitionKey eq '{ODataSanitizer.EscapeValue(partitionKey)}' and ({typeClauses})";
        }

        /// <summary>
        /// Multi-type sibling of <see cref="GetSessionEventsByTypeAsync"/>: one server-side query
        /// matching ANY of <paramref name="eventTypes"/>, with an optional column projection.
        /// <paramref name="maxResults"/> is a hard cap — the drain stops once reached (the
        /// single-type variant only uses it as the storage page size and drains every page).
        /// Fail-soft like the other event readers: storage errors log and return an empty list.
        /// </summary>
        public async Task<List<EnrollmentEvent>> GetSessionEventsByTypesAsync(
            string tenantId, string sessionId, IReadOnlyCollection<string> eventTypes,
            IEnumerable<string>? select = null, int maxResults = 2000)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));
            SecurityValidator.EnsureValidGuid(sessionId, nameof(sessionId));
            if (eventTypes == null || eventTypes.Count == 0)
                return new List<EnrollmentEvent>();

            try
            {
                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Events);
                var events = new List<EnrollmentEvent>();

                var filter = BuildEventTypesFilter($"{tenantId}_{sessionId}", eventTypes);

                var query = tableClient.QueryAsync<TableEntity>(
                    filter: filter,
                    maxPerPage: Math.Min(maxResults, 1000),
                    select: select
                );

                await foreach (var entity in query)
                {
                    events.Add(MapToEnrollmentEvent(entity));
                    if (events.Count >= maxResults) break;
                }

                return events.OrderBy(e => e.Sequence).ToList();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to get events by types for session {SessionId}", sessionId);
                return new List<EnrollmentEvent>();
            }
        }

        /// <summary>
        /// Literal-row variant of <see cref="GetSessionEventsPageAsync"/> backing the single-session
        /// path of <c>/api/raw/events</c>. Emits the raw <c>Events</c> rows verbatim (DataJson as the
        /// stored string, Severity/Phase as the stored ints, no error-code enrichment) instead of
        /// mapped <see cref="EnrollmentEvent"/> objects. Items are ordered by Sequence ascending —
        /// the same authoritative order the mapped path uses.
        /// </summary>
        public async Task<RawPage<IReadOnlyDictionary<string, object?>>> GetSessionEventsRawPageAsync(
            string tenantId, string sessionId, int pageSize, string? continuation)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));
            SecurityValidator.EnsureValidGuid(sessionId, nameof(sessionId));
            if (pageSize < 1) throw new ArgumentOutOfRangeException(nameof(pageSize), "pageSize must be >= 1");

            try
            {
                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Events);
                var partitionKey = $"{tenantId}_{sessionId}";

                var (entities, nextRawToken) = await AzureTablesPaginator.FetchPageAsync<TableEntity>(
                    client: tableClient,
                    filter: $"PartitionKey eq '{partitionKey}'",
                    pageSize: pageSize,
                    continuation: continuation);

                var rows = entities
                    .OrderBy(e => e.GetInt64("Sequence") ?? 0L)
                    .Select(e => (IReadOnlyDictionary<string, object?>)RawEntityProjection.ToDictionary(e))
                    .ToList();

                return new RawPage<IReadOnlyDictionary<string, object?>>(rows, nextRawToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to get raw events page for session {SessionId}", sessionId);
                return RawPage<IReadOnlyDictionary<string, object?>>.Empty;
            }
        }

        /// <summary>
        /// Literal-row variant of <see cref="GetSessionEventsByTypeAsync"/> backing the cross-session
        /// path of <c>/api/raw/events</c>. Returns raw <c>Events</c> rows of one event type for a
        /// session, ordered by Sequence ascending.
        /// </summary>
        public async Task<List<IReadOnlyDictionary<string, object?>>> GetSessionEventsRawByTypeAsync(
            string tenantId, string sessionId, string eventType, int maxResults = 200,
            DateTime? occurredAfterUtc = null, DateTime? occurredBeforeUtc = null)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));
            SecurityValidator.EnsureValidGuid(sessionId, nameof(sessionId));

            try
            {
                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Events);
                var rows = new List<(long Seq, IReadOnlyDictionary<string, object?> Row)>();

                var partitionKey = $"{tenantId}_{sessionId}";
                var filter = $"PartitionKey eq '{ODataSanitizer.EscapeValue(partitionKey)}' and EventType eq '{ODataSanitizer.EscapeValue(eventType)}'";
                // Date window pushed into the partition query as a RowKey range (the RowKey
                // prefix is the sanitized agent time) — index-backed, and a session outside the
                // window costs one empty round-trip instead of 200 rows of DataJson.
                if (occurredAfterUtc.HasValue)
                    filter += " and " + BusinessTimestamp.EventDateFromClause(occurredAfterUtc.Value);
                if (occurredBeforeUtc.HasValue)
                    filter += " and " + BusinessTimestamp.EventDateToClause(occurredBeforeUtc.Value);

                var query = tableClient.QueryAsync<TableEntity>(
                    filter: filter,
                    maxPerPage: AzureTablesPaginator.ServerPageSize(maxResults));

                await foreach (var entity in query)
                {
                    rows.Add((entity.GetInt64("Sequence") ?? 0L, RawEntityProjection.ToDictionary(entity)));
                }

                return rows.OrderBy(r => r.Seq).Select(r => r.Row).ToList();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to get raw events by type {EventType} for session {SessionId}", eventType, sessionId);
                return new List<IReadOnlyDictionary<string, object?>>();
            }
        }

        /// <summary>
        /// Stores the diagnostics blob name + destination on an existing session
        /// (Merge-mode, two-field update written together so the download path always
        /// sees a consistent (name, destination) pair). Destination encodes whether the
        /// blob lives in the customer's SAS-backed container or in the backend's hosted
        /// container — required so that a later tenant switch from one destination to
        /// the other doesn't break downloads for already-uploaded sessions.
        /// </summary>
        /// <summary>
        /// SESSION-OWNER-BINDING: Merge-stamps the owner columns onto an existing Sessions row from
        /// a path that does not replace the row (telemetry ingest: legacy claim, cert rotation,
        /// bootstrap→cert handoff). Primary-only columns — no SessionsIndex mirror (see
        /// <see cref="SessionIndexFieldManifest.PrimaryOnly"/>). Throws on storage failure; the
        /// observer catches (fail-soft) because the binding is observational in stage 1.
        /// </summary>
        public async Task UpdateSessionOwnerAsync(string tenantId, string sessionId, SessionOwner owner)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));
            SecurityValidator.EnsureValidGuid(sessionId, nameof(sessionId));

            var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);
            var update = new TableEntity(tenantId, sessionId);
            SessionOwnershipPolicy.ApplyTo(update, owner);
            // A Merge leaves columns it does not mention untouched; a Bootstrap→Cert handoff must
            // therefore null the other kind's columns explicitly so no stale short code stays.
            foreach (var col in SessionOwner.Columns.All)
            {
                if (!update.ContainsKey(col))
                    update[col] = null;
            }
            await tableClient.UpdateEntityAsync(update, ETag.All, TableUpdateMode.Merge);
        }

        public async Task UpdateSessionDiagnosticsBlobAsync(
            string tenantId, string sessionId, string blobName, string? destination = null)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));
            SecurityValidator.EnsureValidGuid(sessionId, nameof(sessionId));

            try
            {
                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);
                var entity = await tableClient.GetEntityAsync<TableEntity>(tenantId, sessionId);

                var update = new TableEntity(tenantId, sessionId)
                {
                    ["DiagnosticsBlobName"] = blobName
                };

                if (!string.IsNullOrWhiteSpace(destination))
                {
                    update["DiagnosticsBlobDestination"] = destination;
                }

                await tableClient.UpdateEntityAsync(update, entity.Value.ETag, Azure.Data.Tables.TableUpdateMode.Merge);

                // Dual-write: merge into SessionsIndex
                var indexRowKey = entity.Value.GetString("IndexRowKey");
                await MergeSessionIndexAsync(tenantId, indexRowKey, update);

                _logger.LogInformation(
                    "Stored diagnostics blob name for session {SessionId}: {BlobName} (destination={Destination})",
                    sessionId, blobName, destination ?? "(unchanged)");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, $"Failed to store diagnostics blob name for session {sessionId}");
            }
        }

        /// <summary>
        /// Sets the IsPreProvisioned flag (and optionally Status) on an existing session via
        /// unconditional Merge-mode write. Uses ETag.All to bypass optimistic-concurrency conflicts,
        /// making this suitable as a last-resort fallback when ETag-based updates have been exhausted.
        /// </summary>
        public async Task SetSessionPreProvisionedAsync(string tenantId, string sessionId, bool isPreProvisioned, SessionStatus? status = null, bool? isUserDriven = null, string? verdictPath = null)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));
            SecurityValidator.EnsureValidGuid(sessionId, nameof(sessionId));
            if (status.HasValue && string.IsNullOrWhiteSpace(verdictPath))
                throw new ArgumentException("A status write must declare its VerdictPath (see VerdictPaths)", nameof(verdictPath));

            var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);

            var update = new TableEntity(tenantId, sessionId)
            {
                ["IsPreProvisioned"] = isPreProvisioned
            };

            if (status.HasValue)
            {
                update["Status"] = status.Value.ToString();
                update["VerdictPath"] = verdictPath!;
            }

            if (isUserDriven.HasValue)
            {
                update["IsUserDriven"] = isUserDriven.Value;
            }

            await tableClient.UpdateEntityAsync(update, ETag.All, TableUpdateMode.Merge);

            // Dual-write: read IndexRowKey and merge into SessionsIndex
            try
            {
                var entity = await tableClient.GetEntityAsync<TableEntity>(tenantId, sessionId,
                    select: new[] { "IndexRowKey" });
                var indexRowKey = entity.Value.GetString("IndexRowKey");
                await MergeSessionIndexAsync(tenantId, indexRowKey, update);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to sync session index for SetPreProvisioned {SessionId}", sessionId);
            }

            _logger.LogInformation($"Set IsPreProvisioned={isPreProvisioned}, Status={status?.ToString() ?? "(unchanged)"}, IsUserDriven={isUserDriven?.ToString() ?? "(unchanged)"} for session {sessionId} (unconditional merge)");
        }

        /// <summary>
        /// Updates the session's geo-location fields via unconditional Merge-mode write.
        /// Only writes non-null values; skips if all values are null/empty or geo is already populated.
        /// The network columns (GeoAsn, GeoAsOrg) are written only when the agent sent them, so they
        /// stay absent on sessions of agents that predate them.
        /// Non-fatal: geo is supplementary data, failures are logged as warnings.
        /// </summary>
        public async Task UpdateSessionGeoAsync(string tenantId, string sessionId,
            string? country, string? region, string? city, string? loc, string? asn, string? asOrg)
        {
            if (string.IsNullOrEmpty(country) && string.IsNullOrEmpty(region) &&
                string.IsNullOrEmpty(city) && string.IsNullOrEmpty(loc))
                return;

            try
            {
                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);

                // Check if geo fields are already populated (avoid redundant writes)
                string? indexRowKey = null;
                try
                {
                    var existing = await tableClient.GetEntityAsync<TableEntity>(tenantId, sessionId);
                    var existingCountry = existing.Value.GetString("GeoCountry");
                    if (!string.IsNullOrEmpty(existingCountry))
                    {
                        _logger.LogDebug("Session {SessionId} already has geo data, skipping update", sessionId);
                        return;
                    }
                    indexRowKey = existing.Value.GetString("IndexRowKey");
                }
                catch (RequestFailedException ex) when (ex.Status == 404)
                {
                    return; // Session does not exist yet
                }

                var update = new TableEntity(tenantId, sessionId)
                {
                    ["GeoCountry"] = country ?? string.Empty,
                    ["GeoRegion"] = region ?? string.Empty,
                    ["GeoCity"] = city ?? string.Empty,
                    ["GeoLoc"] = loc ?? string.Empty
                };
                if (!string.IsNullOrEmpty(asn))
                    update["GeoAsn"] = asn;
                if (!string.IsNullOrEmpty(asOrg))
                    update["GeoAsOrg"] = asOrg;

                await tableClient.UpdateEntityAsync(update, ETag.All, TableUpdateMode.Merge);

                // Dual-write: merge into SessionsIndex
                await MergeSessionIndexAsync(tenantId, indexRowKey, update);

                _logger.LogDebug("Updated geo for session {SessionId}: {City}, {Region}, {Country}", sessionId, city, region, country);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to update geo for session {SessionId}", sessionId);
            }
        }

        /// <summary>
        /// Stores the IME agent version on an existing session (Merge-mode, single field update).
        /// Non-fatal: failures are logged as warnings and do not block ingest.
        /// <para>
        /// Uses <see cref="TableClient.UpdateEntityAsync(ITableEntity, ETag, TableUpdateMode, System.Threading.CancellationToken)"/>
        /// with <see cref="ETag.All"/>, not <c>UpsertEntityAsync</c>: a tombstoned Sessions row
        /// must stay tombstoned. The previous Upsert would silently recreate a partial Sessions
        /// row (PK/RK + ImeAgentVersion only) after the cascade-delete worker had removed it,
        /// breaking the manifest-snapshot invariant. 404 here means "row already gone" and is
        /// the correct no-op outcome.
        /// </para>
        /// </summary>
        public async Task<bool> UpdateSessionImeAgentVersionAsync(string tenantId, string sessionId, string version)
        {
            try
            {
                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);

                // One point read serves two purposes: the current version decides whether this
                // batch is a NEW sighting for the session (the agent re-sends ime_agent_version
                // per IME log pass, and a device could replay it at will — the global history's
                // SessionCount must not move for the same session twice), and IndexRowKey is
                // needed for the SessionsIndex mirror below. 404 → row absent → no-op.
                var current = await tableClient.GetEntityAsync<TableEntity>(
                    tenantId, sessionId, select: new[] { "IndexRowKey", "ImeAgentVersion" });
                if (string.Equals(current.Value.GetString("ImeAgentVersion"), version, StringComparison.Ordinal))
                    return false;

                var entity = new TableEntity(tenantId, sessionId)
                {
                    ["ImeAgentVersion"] = version
                };
                await tableClient.UpdateEntityAsync(entity, ETag.All, TableUpdateMode.Merge);

                // Mirror to SessionsIndex — ImeAgentVersion is a search-filterable index column
                // (search/MCP push an OData filter on it against the index), so it must be kept in
                // sync or the filter matches nothing and the listed value is always empty.
                var indexRowKey = current.Value.GetString("IndexRowKey");
                if (!string.IsNullOrEmpty(indexRowKey))
                {
                    await MergeSessionIndexAsync(tenantId, indexRowKey,
                        new TableEntity(tenantId, indexRowKey) { ["ImeAgentVersion"] = version });
                }
                return true;
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                _logger.LogDebug(
                    "UpdateSessionImeAgentVersion no-op: Sessions row {Tenant}/{Session} is absent (tombstoned or never registered)",
                    tenantId, sessionId);
                return false;
            }
            catch (Exception ex)
            {
                // Non-fatal — don't block ingest. Unknown outcome counts as a sighting: a
                // transient storage error must never silently drop a genuinely new version.
                _logger.LogWarning(ex, "Failed to update ImeAgentVersion for session {SessionId}", sessionId);
                return true;
            }
        }

        /// <summary>
        /// Stores the session-wide average agent→backend HTTP latency (Merge-mode, two fields).
        /// Derived from cumulative counters, so a plain last-write-wins overwrite is idempotent
        /// against batch replays and monotonically converges to the whole-session average.
        /// Same UpdateEntity-not-Upsert rationale as <see cref="UpdateSessionImeAgentVersionAsync"/>:
        /// a tombstoned Sessions row must stay tombstoned (404 → no-op).
        /// Non-fatal: failures are logged as warnings and do not block ingest.
        /// </summary>
        public async Task UpdateSessionNetworkLatencyAsync(string tenantId, string sessionId,
            double avgLatencyMs, int requestCount)
        {
            try
            {
                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);
                var update = new TableEntity(tenantId, sessionId)
                {
                    ["AvgApiLatencyMs"] = avgLatencyMs,
                    ["ApiRequestCount"] = requestCount
                };
                await tableClient.UpdateEntityAsync(update, ETag.All, TableUpdateMode.Merge);

                // Mirror to SessionsIndex — the index is a full denormalized mirror and serves the
                // session list / GA cross-tenant views where per-geo latency aggregation happens.
                var idxRef = await tableClient.GetEntityAsync<TableEntity>(
                    tenantId, sessionId, select: new[] { "IndexRowKey" });
                var indexRowKey = idxRef.Value.GetString("IndexRowKey");
                if (!string.IsNullOrEmpty(indexRowKey))
                {
                    await MergeSessionIndexAsync(tenantId, indexRowKey,
                        new TableEntity(tenantId, indexRowKey)
                        {
                            ["AvgApiLatencyMs"] = avgLatencyMs,
                            ["ApiRequestCount"] = requestCount
                        });
                }
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                _logger.LogDebug(
                    "UpdateSessionNetworkLatency no-op: Sessions row {Tenant}/{Session} is absent (tombstoned or never registered)",
                    tenantId, sessionId);
            }
            catch (Exception ex)
            {
                // Non-fatal — don't block ingest
                _logger.LogWarning(ex, "Failed to update network latency for session {SessionId}", sessionId);
            }
        }

        /// <summary>
        /// Stores the active network connection type ("WiFi"/"Ethernet") from the latest
        /// network_interface_info event (Merge-mode, single field, last-write-wins).
        /// Same UpdateEntity-not-Upsert rationale as <see cref="UpdateSessionNetworkLatencyAsync"/>:
        /// a tombstoned Sessions row must stay tombstoned (404 → no-op).
        /// Non-fatal: failures are logged as warnings and do not block ingest.
        /// </summary>
        public async Task UpdateSessionConnectionTypeAsync(string tenantId, string sessionId,
            string connectionType)
        {
            try
            {
                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);
                var update = new TableEntity(tenantId, sessionId)
                {
                    ["ConnectionType"] = connectionType
                };
                await tableClient.UpdateEntityAsync(update, ETag.All, TableUpdateMode.Merge);

                // Mirror to SessionsIndex — serves the session list and the cheap
                // connectionType= search filter (OData eq push-down on the index).
                var idxRef = await tableClient.GetEntityAsync<TableEntity>(
                    tenantId, sessionId, select: new[] { "IndexRowKey" });
                var indexRowKey = idxRef.Value.GetString("IndexRowKey");
                if (!string.IsNullOrEmpty(indexRowKey))
                {
                    await MergeSessionIndexAsync(tenantId, indexRowKey,
                        new TableEntity(tenantId, indexRowKey)
                        {
                            ["ConnectionType"] = connectionType
                        });
                }
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                _logger.LogDebug(
                    "UpdateSessionConnectionType no-op: Sessions row {Tenant}/{Session} is absent (tombstoned or never registered)",
                    tenantId, sessionId);
            }
            catch (Exception ex)
            {
                // Non-fatal — don't block ingest
                _logger.LogWarning(ex, "Failed to update connection type for session {SessionId}", sessionId);
            }
        }

        // ===== SESSION/EVENT MAPPING HELPERS =====

        /// <summary>
        /// Maps a TableEntity to EnrollmentEvent
        /// </summary>
        private EnrollmentEvent MapToEnrollmentEvent(TableEntity entity)
        {
            // Events table uses composite PartitionKey: "{TenantId}_{SessionId}".
            // Prefer the stored TenantId property; fall back to extracting from the composite key.
            var partitionKey = entity.PartitionKey ?? string.Empty;
            var tenantId = entity.GetString("TenantId");
            if (string.IsNullOrEmpty(tenantId) && partitionKey.Contains('_'))
            {
                var separatorIndex = partitionKey.IndexOf('_');
                tenantId = partitionKey.Substring(0, separatorIndex);
            }

            return new EnrollmentEvent
            {
                EventId = entity.GetString("EventId") ?? string.Empty,
                SessionId = entity.GetString("SessionId") ?? string.Empty,
                TenantId = tenantId ?? partitionKey,
                Timestamp = DateTime.SpecifyKind(ResolveEventTimestamp(entity), DateTimeKind.Utc),
                EventType = entity.GetString("EventType") ?? string.Empty,
                Severity = (EventSeverity)(entity.GetInt32("Severity") ?? 0),
                Source = entity.GetString("Source") ?? string.Empty,
                Phase = (EnrollmentPhase)(entity.GetInt32("Phase") ?? 0),
                Message = entity.GetString("Message") ?? string.Empty,
                Sequence = entity.GetInt64("Sequence") ?? 0,
                Data = DeserializeEventData(entity.GetString("DataJson")),
                RowKey = entity.RowKey,
                ReceivedAt = entity.GetDateTimeOffset("ReceivedAt")?.UtcDateTime,
                SentAt = entity.GetDateTimeOffset("SentAt")?.UtcDateTime,
                OriginalTimestamp = entity.GetDateTimeOffset("OriginalTimestamp")?.UtcDateTime,
                TimestampClamped = entity.GetBoolean("TimestampClamped") ?? false,
                // Codex follow-up #3 — forward-link columns (nullable for legacy rows).
                CausedByTransitionStepIndex = entity.GetInt64("CausedByTransitionStepIndex"),
                CausedBySignalOrdinal = entity.GetInt64("CausedBySignalOrdinal"),
            };
        }

        /// <summary>
        /// Maps a TableEntity from the primary Sessions table to SessionSummary.
        /// SessionId is the entity RowKey on the primary table.
        /// </summary>
        // internal (not private) so UsageMetricsProjectionEquivalenceTests can pin that a Sessions
        // row carrying only UsageMetricsSessionProjection maps to the same usage-relevant fields
        // as a full row.
        /// <summary>Stored Status (a string; "InProgress" when absent); Unknown, with a warning, when it does not parse.</summary>
        private SessionStatus ParseStoredStatus(TableEntity entity, string sessionId)
        {
            var statusString = entity.GetString("Status") ?? "InProgress";
            if (Enum.TryParse<SessionStatus>(statusString, ignoreCase: true, out var status))
                return status;
            _logger.LogWarning($"Failed to parse status '{statusString}' for session {sessionId}, defaulting to Unknown");
            return SessionStatus.Unknown;
        }

        /// <summary>
        /// The ingest slice of a Sessions row (<see cref="SessionIngestSnapshot"/>): read with
        /// <see cref="SessionRowProjections.IngestSnapshot"/>, mapped exactly as
        /// <see cref="MapToSessionSummary(TableEntity)"/> maps the same fields (pinned by
        /// SessionRowProjectionTests).
        /// </summary>
        internal SessionIngestSnapshot MapToIngestSnapshot(TableEntity entity)
        {
            var startedAt = SafeGetDateTime(entity, "StartedAt") ?? DateTime.UtcNow;
            var completedAt = SafeGetDateTime(entity, "CompletedAt");
            var status = ParseStoredStatus(entity, entity.RowKey);
            return new SessionIngestSnapshot(
                status,
                SafeGetInt32(entity, "CurrentPhase") ?? 0,
                entity.GetString("CurrentPhaseDetail") ?? string.Empty,
                entity.GetString("FailureReason") ?? string.Empty,
                SafeGetInt32(entity, "EventCount") ?? 0,
                ComputeEffectiveDuration(entity, status, startedAt, completedAt),
                completedAt,
                entity.GetString("DiagnosticsBlobName"),
                entity.GetBoolean("IsPreProvisioned") ?? false,
                entity.GetString("AdminMarkedAction"),
                entity.GetString("PendingActionsJson") ?? string.Empty,
                entity.GetString("AgentVersion") ?? string.Empty,
                entity.GetString("ImeAgentVersion") ?? string.Empty);
        }

        internal SessionSummary MapToSessionSummary(TableEntity entity)
            => MapToSessionSummary(entity, entity.RowKey);

        /// <summary>
        /// Core entity → SessionSummary mapper shared by the primary-table and SessionsIndex paths.
        /// The two tables only differ in how SessionId is sourced (RowKey vs. stored property), so
        /// callers pass the resolved <paramref name="sessionId"/> and everything else maps identically.
        /// </summary>
        private SessionSummary MapToSessionSummary(TableEntity entity, string sessionId)
        {
            // All typed getters (GetInt32, GetDateTime, etc.) throw InvalidOperationException
            // when a property exists but has a different type (e.g. legacy data stored as string
            // instead of int). Use safe helpers to handle type mismatches gracefully.
            var startedAt = SafeGetDateTime(entity, "StartedAt") ?? DateTime.UtcNow;
            var completedAt = SafeGetDateTime(entity, "CompletedAt");

            var status = ParseStoredStatus(entity, sessionId);

            // Block record: a later record (an operator's Kill over an event-limit block) merges over
            // an earlier one and cannot clear the columns it no longer uses — the counts belong to the
            // event limit only.
            var blockCause = entity.GetString("BlockCause");
            var isOperatorBlock = blockCause == SessionBlockCauses.Operator;

            return new SessionSummary
            {
                SessionId = sessionId,
                TenantId = entity.PartitionKey,
                SerialNumber = entity.GetString("SerialNumber") ?? string.Empty,
                DeviceName = entity.GetString("DeviceName") ?? string.Empty,
                Manufacturer = entity.GetString("Manufacturer") ?? string.Empty,
                Model = entity.GetString("Model") ?? string.Empty,
                StartedAt = startedAt,
                CompletedAt = completedAt,
                CurrentPhase = SafeGetInt32(entity, "CurrentPhase") ?? 0,
                CurrentPhaseDetail = entity.GetString("CurrentPhaseDetail") ?? string.Empty,
                Status = status,
                FailureReason = entity.GetString("FailureReason") ?? string.Empty,
                FailureSource = entity.GetString("FailureSource") ?? string.Empty,
                ReconcileReason = entity.GetString("ReconcileReason") ?? string.Empty,
                EspSoftFailure = entity.GetBoolean("EspSoftFailure") ?? false,
                CompletionSource = entity.GetString("CompletionSource") ?? string.Empty,
                AdminMarkedAction = entity.GetString("AdminMarkedAction"),
                VerdictPath = entity.GetString("VerdictPath"),
                PriorStatus = entity.GetString("PriorStatus"),
                PriorVerdictPath = entity.GetString("PriorVerdictPath"),
                ValidatedBy = entity.GetString("ValidatedBy") ?? string.Empty,
                DeviceEndpoint = entity.GetString("DeviceEndpoint"),
                EndpointFallbackReason = entity.GetString("EndpointFallbackReason"),
                AutopilotGroupTag = entity.GetString("AutopilotGroupTag"),
                AutopilotPurchaseOrderId = entity.GetString("AutopilotPurchaseOrderId"),
                AutopilotDisplayName = entity.GetString("AutopilotDisplayName"),
                AutopilotDeviceId = entity.GetString("AutopilotDeviceId"),
                AutopilotUserAssigned = entity.GetBoolean("AutopilotUserAssigned"),
                PendingActionsJson = entity.GetString("PendingActionsJson") ?? string.Empty,
                PendingActionsQueuedAt = SafeGetDateTime(entity, "PendingActionsQueuedAt"),
                EventCount = SafeGetInt32(entity, "EventCount") ?? 0,
                DurationSeconds = ComputeEffectiveDuration(entity, status, startedAt, completedAt),
                AvgApiLatencyMs = SafeGetDouble(entity, "AvgApiLatencyMs"),
                ApiRequestCount = SafeGetInt32(entity, "ApiRequestCount"),
                ConnectionType = entity.GetString("ConnectionType"),
                EnrollmentType = entity.GetString("EnrollmentType") ?? "v1",
                DiagnosticsBlobName = entity.GetString("DiagnosticsBlobName"),
                // Legacy rows that predate this field surface as null → download path treats
                // null as "CustomerSas" for back-compat.
                DiagnosticsBlobDestination = entity.GetString("DiagnosticsBlobDestination"),
                LastEventAt = SafeGetDateTime(entity, "LastEventAt"),
                LastIngestAt = SafeGetDateTime(entity, "LastIngestAt"),
                IsPreProvisioned = entity.GetBoolean("IsPreProvisioned") ?? false,
                IsHybridJoin = entity.GetBoolean("IsHybridJoin") ?? false,
                IsSelfDeployingProfile = entity.GetBoolean("IsSelfDeployingProfile") ?? false,
                IsCloudPc = entity.GetBoolean("IsCloudPc") ?? false,
                ResumedAt = SafeGetDateTime(entity, "ResumedAt"),
                StartedAtServer = SafeGetDateTime(entity, StartedAtServerColumn),
                ResumedAtServer = SafeGetDateTime(entity, ResumedAtServerColumn),
                CompletedAtServer = SafeGetDateTime(entity, CompletedAtServerColumn),
                StalledAt = SafeGetDateTime(entity, "StalledAt"),
                OsName = entity.GetString("OsName") ?? string.Empty,
                OsBuild = entity.GetString("OsBuild") ?? string.Empty,
                OsDisplayVersion = entity.GetString("OsDisplayVersion") ?? string.Empty,
                OsEdition = entity.GetString("OsEdition") ?? string.Empty,
                OsLanguage = entity.GetString("OsLanguage") ?? string.Empty,
                IsUserDriven = entity.GetBoolean("IsUserDriven") ?? false,
                AgentVersion = entity.GetString("AgentVersion") ?? string.Empty,
                ImeAgentVersion = entity.GetString("ImeAgentVersion") ?? string.Empty,
                GeoCountry = entity.GetString("GeoCountry") ?? string.Empty,
                GeoRegion = entity.GetString("GeoRegion") ?? string.Empty,
                GeoCity = entity.GetString("GeoCity") ?? string.Empty,
                GeoLoc = entity.GetString("GeoLoc") ?? string.Empty,
                GeoAsn = entity.GetString("GeoAsn") ?? string.Empty,
                GeoAsOrg = entity.GetString("GeoAsOrg") ?? string.Empty,
                PlatformScriptCount = SafeGetInt32(entity, "PlatformScriptCount") ?? 0,
                RemediationScriptCount = SafeGetInt32(entity, "RemediationScriptCount") ?? 0,
                RebootCount = SafeGetInt32(entity, "RebootCount") ?? 0,
                ExcessiveEventsAlerted = entity.GetBoolean("ExcessiveEventsAlerted") ?? false,
                BlockedAt = SafeGetDateTime(entity, "BlockedAt"),
                BlockAction = entity.GetString("BlockAction"),
                BlockedUntil = SafeGetDateTime(entity, "BlockedUntil"),
                BlockCause = blockCause,
                BlockEventCount = isOperatorBlock ? null : SafeGetInt32(entity, "BlockEventCount"),
                BlockEventThreshold = isOperatorBlock ? null : SafeGetInt32(entity, "BlockEventThreshold"),
                FailureSnapshotJson = entity.GetString("FailureSnapshotJson") ?? string.Empty,
                // PR3: cascade-delete state-machine columns. Empty/null on legacy rows is fine —
                // SessionDeletionGuard treats null/empty as "None" (no cascade in flight).
                DeletionState = entity.GetString("DeletionState") ?? string.Empty,
                PendingDeletionManifestId = entity.GetString("PendingDeletionManifestId"),
            };
        }

        /// <summary>
        /// Resolves the timestamp recorded as <c>CompletedAt</c> when a session transitions to
        /// Succeeded/Failed. Caller-supplied <paramref name="completedAt"/> wins (agent CompletionEvent);
        /// otherwise falls back to the last observed event time so admin-marked terminals,
        /// rule-engine, and maintenance auto-fail anchor on when the session actually went
        /// silent rather than on the click/tick time. Caller is responsible for normalizing the
        /// returned value to UTC kind via <c>EnsureUtc</c> before persisting.
        /// </summary>
        internal static DateTime ResolveCompletionTimestamp(DateTime? completedAt, DateTime? lastEventAt, DateTime nowUtc)
            => completedAt ?? lastEventAt ?? nowUtc;

        /// <summary>
        /// Computes the effective duration for dashboard display.
        /// For WhiteGlove Part 2 InProgress sessions: Part 1 stored duration + (now - ResumedAt).
        /// For completed/Pending sessions: uses stored DurationSeconds (set by UpdateSessionStatusAsync).
        /// For other InProgress sessions: falls back to wall-clock time from StartedAt.
        /// </summary>
        private int ComputeEffectiveDuration(TableEntity entity, SessionStatus status, DateTime startedAt, DateTime? completedAt)
        {
            var storedDuration = SafeGetInt32(entity, "DurationSeconds");
            var isPreProvisioned = entity.GetBoolean("IsPreProvisioned") ?? false;
            var resumedAt = SafeGetDateTime(entity, "ResumedAt");

            // WhiteGlove Part 2 in progress: Part 1 duration (stored) + running Part 2 time
            if (isPreProvisioned && resumedAt.HasValue && storedDuration.HasValue
                && status == SessionStatus.InProgress)
            {
                var part2Running = (int)(DateTime.UtcNow - resumedAt.Value).TotalSeconds;
                return storedDuration.Value + Math.Max(0, part2Running);
            }

            // All other cases: use stored value or compute fallback
            if (storedDuration.HasValue)
                return storedDuration.Value;

            if (completedAt.HasValue)
                return (int)(completedAt.Value - startedAt).TotalSeconds;

            return (int)(DateTime.UtcNow - startedAt).TotalSeconds;
        }

        /// <summary>
        /// Whether an event row may anchor the session (<see cref="Constants.EventSources.SessionAnchorIneligible"/>).
        /// Backfilled environment observations carry their ORIGINAL event time, up to 24h before
        /// the agent started; anchoring on them silently stretches StartedAt/DurationSeconds into
        /// pre-enrollment time (field case d0c5b672: a pre-agent clock correction, ~14 min; the 2h
        /// backward-shift guard only caps this). User decision 2026-08-21: the session anchor
        /// stays on real enrollment activity.
        /// </summary>
        internal static bool IsSessionAnchorEligible(TableEntity eventRow)
            => Constants.EventSources.IsSessionAnchorEligible(eventRow.GetString("Source"));

        /// <summary>
        /// Returns the earliest ANCHOR-ELIGIBLE event timestamp persisted for a session, if
        /// any. Events are written with RowKey "{Timestamp}_{Sequence}", so scanning the
        /// partition in order and taking the first eligible row (see
        /// <see cref="IsSessionAnchorEligible"/>) yields the earliest activity event.
        /// Resolution must NOT rely on the system Timestamp: it is reset by storage
        /// migrations, and this value feeds the StartedAt/Duration reconciliation — a
        /// migration-reset read would rewrite those session fields with the migration date.
        /// </summary>
        private async Task<DateTime?> GetEarliestSessionEventTimestampAsync(string tenantId, string sessionId)
        {
            try
            {
                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Events);
                var partitionKey = $"{tenantId}_{sessionId}";
                var query = tableClient.QueryAsync<TableEntity>(
                    filter: $"PartitionKey eq '{partitionKey}'",
                    maxPerPage: 25,
                    select: new[] { "RowKey", BusinessTimestamp.OccurredUtcColumn, "Timestamp", "Source" }
                );

                await foreach (var entity in query)
                {
                    if (!IsSessionAnchorEligible(entity))
                        continue; // environment observation, not enrollment activity — keep scanning

                    return ResolveEventTimestampOrNull(entity);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, $"Could not determine earliest event timestamp for session {sessionId}");
            }

            return null;
        }

        /// <summary>
        /// Business time of an event row: OccurredUtc column → agent time decoded from the
        /// "{yyyyMMddHHmmssfff}_{seq}" RowKey → system Timestamp (last resort — reset by any
        /// row rewrite, e.g. a storage migration; for migrated rows it holds the migration
        /// moment). Event rows are deliberately never backfilled, so the RowKey decode is the
        /// primary path for all pre-OccurredUtc rows.
        /// </summary>
        internal static DateTime ResolveEventTimestamp(TableEntity entity)
            => ResolveEventTimestampOrNull(entity) ?? DateTime.UtcNow;

        internal static DateTime? ResolveEventTimestampOrNull(TableEntity entity)
        {
            var occurred = BusinessTimestamp.GetUtcDateTime(entity, BusinessTimestamp.OccurredUtcColumn);
            if (occurred.HasValue)
                return occurred.Value;
            if (BusinessTimestamp.TryDecodeEventRowKeyPrefix(entity.RowKey, out var decoded))
                return decoded;
            return BusinessTimestamp.GetUtcDateTime(entity, "Timestamp");
        }

        /// <summary>
        /// Returns the authoritative (total, reboot) event-row counts for a session, or <c>null</c>
        /// if they could not be determined (storage error), plus the events the server-time rule
        /// reads (null past <see cref="MaxServerTimeEvents"/>). Events are written with UpsertReplace
        /// and a unique RowKey per event, so the number of stored rows equals the true distinct
        /// count — making this an idempotent, retry-immune authoritative count (used to reconcile
        /// EventCount + RebootCount at the terminal transition). Single partition scan with a
        /// slim projection so both counts cost one query. The CmTraceSkewTripwire's per-source
        /// timestamp-delta samples piggyback on the same enumeration (zero extra reads).
        /// </summary>
        private async Task<(int Total, int Reboots, SessionSkewScan Skew, List<ServerTime.Event>? ServerTimeEvents)?> CountSessionEventRowsAsync(string tenantId, string sessionId)
        {
            try
            {
                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Events);
                var partitionKey = $"{tenantId}_{sessionId}";
                var query = tableClient.QueryAsync<TableEntity>(
                    filter: $"PartitionKey eq '{partitionKey}'",
                    select: new[]
                    {
                        "RowKey", "EventType", "Source", "ReceivedAt", BusinessTimestamp.OccurredUtcColumn, "TimestampClamped",
                        "Sequence", "SentAt", "OriginalTimestamp",
                    }
                );

                int total = 0, reboots = 0, serverTimeRowsSkipped = 0;
                var skew = new SessionSkewScan();
                List<ServerTime.Event>? serverTimeEvents = new();
                await foreach (var entity in query)
                {
                    total++;
                    if (entity.GetString("EventType") == Constants.EventTypes.SystemRebootDetected)
                        reboots++;

                    // Server-time input: the rule reads only events uploaded with a send time. A
                    // column of an unexpected type skips the row, never the counter scan; past the
                    // backstop the twins stay as they are (null list).
                    if (serverTimeEvents != null)
                    {
                        try
                        {
                            var serverTimeEvent = ToServerTimeEvent(entity);
                            if (serverTimeEvent != null)
                                serverTimeEvents.Add(serverTimeEvent);
                        }
                        catch (InvalidOperationException)
                        {
                            serverTimeRowsSkipped++;
                        }
                        if (serverTimeEvents.Count > MaxServerTimeEvents)
                        {
                            _logger.LogWarning("Session {SessionId}: more than {Max} events with send time — server-time twins not reconciled", sessionId, MaxServerTimeEvents);
                            serverTimeEvents = null;
                        }
                    }

                    // Skew sample. Clamped events carry a server-substituted OccurredUtc
                    // (Δ ≈ 0) and would dilute the medians; legacy rows without ReceivedAt
                    // have no server frame at all — both are skipped, never zero-filled.
                    if (entity.GetBoolean("TimestampClamped") == true)
                        continue;
                    var receivedAt = entity.GetDateTimeOffset("ReceivedAt")?.UtcDateTime;
                    var occurredAt = ResolveEventTimestampOrNull(entity);
                    if (!receivedAt.HasValue || !occurredAt.HasValue)
                        continue;
                    // ReceivedAt travels with the sample: the detector windows on ingest eras
                    // and derives its distinct-batch counts from the same era-filtered set.
                    var isIme = string.Equals(entity.GetString("Source"), "ImeLogTracker", StringComparison.OrdinalIgnoreCase);
                    skew.Add(isIme, (receivedAt.Value - occurredAt.Value).TotalMinutes, receivedAt.Value);
                }
                if (serverTimeRowsSkipped > 0)
                    _logger.LogWarning("Session {SessionId}: {Count} event row(s) unreadable for the server-time twins and skipped", sessionId, serverTimeRowsSkipped);
                return (total, reboots, skew, serverTimeEvents);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, $"Could not count event rows for session {sessionId}");
                return null;
            }
        }

        /// <summary>
        /// An event row as the server-time rule reads it (device time: the original one when the
        /// backend clamped it), or null for a row uploaded without send time.
        /// </summary>
        internal static ServerTime.Event? ToServerTimeEvent(TableEntity row)
        {
            var sentAt = row.GetDateTimeOffset("SentAt")?.UtcDateTime;
            var receivedAt = row.GetDateTimeOffset("ReceivedAt")?.UtcDateTime;
            var time = row.GetBoolean("TimestampClamped") == true
                ? row.GetDateTimeOffset("OriginalTimestamp")?.UtcDateTime ?? ResolveEventTimestampOrNull(row)
                : ResolveEventTimestampOrNull(row);
            if (sentAt == null || receivedAt == null || time == null)
                return null;
            return new ServerTime.Event(
                row.GetInt64("Sequence") ?? 0, row.GetString("EventType"), row.GetString("Source"), time.Value, sentAt, receivedAt);
        }

        /// <summary>
        /// Bounded histogram of the <c>sourceOffsetOrigin</c> provenance values ("bias",
        /// "line-anchored", "reader-zone-fallback", retired "calibrated") over a session's
        /// IME-derived events. Only read on the CmTraceSkewTripwire suspicion path (≈ never),
        /// so the row cap bounds the worst case rather than tuning the common one. Fail-soft:
        /// storage errors return an empty map, which the caller treats as "not bias-dominated"
        /// — the tripwire fails open toward reporting.
        /// </summary>
        public async Task<Dictionary<string, int>> GetImeOffsetOriginHistogramAsync(string tenantId, string sessionId, int maxRows = 500)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));
            SecurityValidator.EnsureValidGuid(sessionId, nameof(sessionId));

            var histogram = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Events);
                var partitionKey = $"{tenantId}_{sessionId}";
                var query = tableClient.QueryAsync<TableEntity>(
                    filter: $"PartitionKey eq '{partitionKey}' and Source eq 'ImeLogTracker'",
                    select: new[] { "RowKey", "DataJson" });

                int rows = 0;
                await foreach (var entity in query)
                {
                    if (++rows > maxRows)
                        break;
                    var data = DeserializeEventData(entity.GetString("DataJson"));
                    if (data != null && data.TryGetValue("sourceOffsetOrigin", out var origin))
                    {
                        var key = origin?.ToString();
                        if (!string.IsNullOrEmpty(key))
                            histogram[key!] = histogram.TryGetValue(key!, out var count) ? count + 1 : 1;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, $"Could not read IME offset-origin histogram for session {sessionId}");
            }
            return histogram;
        }

        #region IME Version History

        /// <summary>
        /// Records an IME version sighting. If the version is new, inserts it with FirstSeenAt.
        /// If already known, updates LastSeenAt and increments SessionCount via Merge and
        /// returns the row's archive status/timestamp (read in the same point read as
        /// SessionCount) so the ingest path can decide on an installer-archive re-queue.
        /// <para>
        /// The version string is DEVICE-SUPPLIED and becomes the RowKey of a caller-independent
        /// GLOBAL partition that every tenant reads, so it is gated by
        /// <see cref="Ime.ImeMsiArchiver.IsPlausibleVersion"/> before anything is written
        /// (<see cref="ImeVersionSighting.Rejected"/>). The merge path additionally stamps
        /// <c>CorroboratedAt</c> on the first sighting from a tenant other than the one that
        /// inserted the row: together with the archiver's ProductVersion check this is what
        /// separates "one tenant's device claimed it" from "the fleet has it" for the tenant
        /// read side (<c>GetImeVersionHistoryFunction</c>).
        /// </para>
        /// </summary>
        public async Task<ImeVersionSighting> RecordImeVersionAsync(string version, string tenantId, string sessionId)
        {
            if (!Ime.ImeMsiArchiver.IsPlausibleVersion(version))
            {
                _logger.LogWarning(
                    "ImeVersionHistory: rejected implausible IME version {Version} reported by session {SessionId} (tenant {TenantId})",
                    version, sessionId, tenantId);
                return new ImeVersionSighting { Rejected = true };
            }

            var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.ImeVersionHistory);
            var now = DateTime.UtcNow;

            // Try insert first — succeeds only for genuinely new versions
            var newEntity = new TableEntity("Global", version)
            {
                ["FirstSeenAt"] = now,
                ["FirstSeenSessionId"] = sessionId,
                ["FirstSeenTenantId"] = tenantId,
                ["LastSeenAt"] = now,
                ["SessionCount"] = 1
            };

            try
            {
                await tableClient.AddEntityAsync(newEntity);
                return new ImeVersionSighting { IsNew = true }; // New version discovered
            }
            catch (RequestFailedException ex) when (ex.Status == 409)
            {
                // Version already known — update LastSeenAt and increment SessionCount
            }

            // Merge-update for known versions: bump LastSeenAt + SessionCount
            var sighting = new ImeVersionSighting { IsNew = false };
            try
            {
                var existing = await tableClient.GetEntityAsync<TableEntity>("Global", version,
                    select: new[] { "SessionCount", "MsiArchiveStatus", "MsiArchiveUpdatedAt", "FirstSeenTenantId", "CorroboratedAt" });
                var currentCount = existing.Value.GetInt32("SessionCount") ?? 0;
                sighting.MsiArchiveStatus = existing.Value.GetString("MsiArchiveStatus");
                sighting.MsiArchiveUpdatedAt = existing.Value.GetDateTime("MsiArchiveUpdatedAt");

                var mergeEntity = new TableEntity("Global", version)
                {
                    ["LastSeenAt"] = now,
                    ["SessionCount"] = currentCount + 1
                };

                // First sighting from a SECOND tenant → corroborated. The first-seen tenant's own
                // devices can report the version as often as they like without ever reaching this.
                var firstSeenTenantId = existing.Value.GetString("FirstSeenTenantId");
                if (existing.Value.GetDateTime("CorroboratedAt") is null
                    && !string.IsNullOrEmpty(firstSeenTenantId)
                    && !string.Equals(firstSeenTenantId, tenantId, StringComparison.OrdinalIgnoreCase))
                {
                    mergeEntity["CorroboratedAt"] = now;
                }

                await tableClient.UpsertEntityAsync(mergeEntity, TableUpdateMode.Merge);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to update ImeVersionHistory for version {Version}", version);
            }

            return sighting;
        }

        /// <summary>
        /// Returns all known IME versions ordered by FirstSeenAt descending.
        /// </summary>
        public async Task<List<ImeVersionHistoryEntry>> GetImeVersionHistoryAsync()
        {
            var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.ImeVersionHistory);
            var results = new List<ImeVersionHistoryEntry>();

            try
            {
                var query = tableClient.QueryAsync<TableEntity>(
                    filter: $"PartitionKey eq 'Global'");

                await foreach (var entity in query)
                {
                    results.Add(new ImeVersionHistoryEntry
                    {
                        Version = entity.RowKey,
                        FirstSeenAt = entity.GetDateTime("FirstSeenAt") ?? DateTime.MinValue,
                        FirstSeenSessionId = entity.GetString("FirstSeenSessionId") ?? string.Empty,
                        FirstSeenTenantId = entity.GetString("FirstSeenTenantId") ?? string.Empty,
                        LastSeenAt = entity.GetDateTime("LastSeenAt") ?? DateTime.MinValue,
                        SessionCount = entity.GetInt32("SessionCount") ?? 0,
                        CorroboratedAt = entity.GetDateTime("CorroboratedAt"),
                        MsiArchiveStatus = entity.GetString("MsiArchiveStatus"),
                        MsiArchiveUpdatedAt = entity.GetDateTime("MsiArchiveUpdatedAt"),
                        MsiArchiveBlobPath = entity.GetString("MsiArchiveBlobPath"),
                        MsiSha256 = entity.GetString("MsiSha256"),
                        MsiBytes = entity.GetInt64("MsiBytes"),
                        MsiSourceUrl = entity.GetString("MsiSourceUrl")
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to query ImeVersionHistory");
            }

            return results.OrderByDescending(e => e.FirstSeenAt).ToList();
        }

        /// <summary>
        /// Merges the installer-archiving outcome into the version's ImeVersionHistory row
        /// (same Merge idiom as the LastSeen update above). Fail-soft: the archive job
        /// already logged its own result; a lost status column must never fail the worker.
        /// </summary>
        public async Task UpdateImeVersionArchiveInfoAsync(
            string version, string status, string? blobPath, string? sha256, long? sizeBytes, string? sourceUrl)
        {
            if (string.IsNullOrEmpty(version) || string.IsNullOrEmpty(status)) return;

            try
            {
                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.ImeVersionHistory);
                var mergeEntity = new TableEntity("Global", version)
                {
                    ["MsiArchiveStatus"] = status,
                    ["MsiArchiveUpdatedAt"] = DateTime.UtcNow
                };
                if (!string.IsNullOrEmpty(blobPath)) mergeEntity["MsiArchiveBlobPath"] = blobPath;
                if (!string.IsNullOrEmpty(sha256)) mergeEntity["MsiSha256"] = sha256;
                if (sizeBytes.HasValue) mergeEntity["MsiBytes"] = sizeBytes.Value;
                if (!string.IsNullOrEmpty(sourceUrl)) mergeEntity["MsiSourceUrl"] = sourceUrl;

                await tableClient.UpsertEntityAsync(mergeEntity, TableUpdateMode.Merge);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Failed to update ImeVersionHistory archive info for version {Version} (status {Status})",
                    version, status);
            }
        }

        #endregion

        #region Excessive-Event Detection

        /// <summary>
        /// Status parse for the runaway-session rows. Deliberately stricter than
        /// <c>MapToSessionSummary</c>, which reads a missing column as InProgress for legacy rows:
        /// here a missing, empty, numeric or unknown value maps to <see cref="SessionStatus.Unknown"/>
        /// so the auto-block/kill gate fails closed and no device is blocked over a session that
        /// cannot be classified. The two explicit rejections exist because <c>Enum.TryParse</c> is
        /// lenient in ways that would open the gate: it maps the string "0" straight onto
        /// InProgress, and it ORs comma-separated names into a single unrelated member.
        /// </summary>
        internal static SessionStatus ParseStatusForAutoAction(string? statusString)
        {
            if (string.IsNullOrWhiteSpace(statusString)) return SessionStatus.Unknown;
            if (!char.IsLetter(statusString[0])) return SessionStatus.Unknown;
            if (statusString.Contains(',')) return SessionStatus.Unknown;
            return Enum.TryParse<SessionStatus>(statusString, ignoreCase: true, out var status)
                   && Enum.IsDefined(status)
                ? status
                : SessionStatus.Unknown;
        }

        /// <summary>
        /// Returns sessions in the given tenant that store more events, signals or decision transitions
        /// than the threshold. Projects only the fields needed for the idempotency check — avoids full entity read.
        /// Never throws: on failure returns an empty list (maintenance scan is best-effort).
        /// </summary>
        public async Task<List<RunawaySessionCandidate>> GetRunawaySessionCandidatesAsync(string tenantId, int threshold)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));

            var matches = new List<RunawaySessionCandidate>();
            try
            {
                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);
                var query = tableClient.QueryAsync<TableEntity>(
                    filter: $"PartitionKey eq '{tenantId}' and (EventCount gt {threshold}"
                        + $" or {SessionTelemetryLimiter.SignalCountColumn} gt {threshold} or {SessionTelemetryLimiter.TransitionCountColumn} gt {threshold})",
                    // SerialNumber + BlockCause added for the auto-block/kill
                    // path in MaintenanceService — lets us decide and execute in one round-trip
                    // per qualifying session, without a follow-up GetSessionAsync.
                    // Status is mandatory for that path: SessionStatus.InProgress is ordinal 0, so
                    // an unselected column would leave every row looking in-progress and the
                    // auto-action eligibility gate silently always-true.
                    select: new[]
                    {
                        "PartitionKey", "RowKey", "EventCount", "SerialNumber", "Status", "ExcessiveEventsAlerted", "BlockCause",
                        SessionTelemetryLimiter.SignalCountColumn, SessionTelemetryLimiter.TransitionCountColumn,
                    });

                await foreach (var entity in query)
                {
                    matches.Add(new RunawaySessionCandidate(
                        new SessionSummary
                        {
                            TenantId = entity.PartitionKey,
                            SessionId = entity.RowKey,
                            EventCount = SafeGetInt32(entity, "EventCount") ?? 0,
                            SerialNumber = entity.GetString("SerialNumber") ?? string.Empty,
                            Status = ParseStatusForAutoAction(entity.GetString("Status")),
                            ExcessiveEventsAlerted = entity.GetBoolean("ExcessiveEventsAlerted") ?? false,
                            BlockCause = entity.GetString("BlockCause")
                        },
                        SafeGetInt32(entity, SessionTelemetryLimiter.SignalCountColumn) ?? 0,
                        SafeGetInt32(entity, SessionTelemetryLimiter.TransitionCountColumn) ?? 0));
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to query sessions with more than {Threshold} rows for tenant {TenantId}", threshold, tenantId);
            }
            return matches;
        }

        /// <summary>
        /// Sets ExcessiveEventsAlerted=true on the session entity to make the ops-alert emission
        /// idempotent across maintenance runs. Best-effort Merge write; failures are logged only.
        /// </summary>
        public async Task MarkExcessiveEventsAlertedAsync(string tenantId, string sessionId)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));
            SecurityValidator.EnsureValidGuid(sessionId, nameof(sessionId));

            try
            {
                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);
                var update = new TableEntity(tenantId, sessionId)
                {
                    ["ExcessiveEventsAlerted"] = true
                };
                await tableClient.UpdateEntityAsync(update, ETag.All, TableUpdateMode.Merge);

                // Dual-write into SessionsIndex so dashboard queries see the flag without a separate read.
                try
                {
                    var entity = await tableClient.GetEntityAsync<TableEntity>(tenantId, sessionId,
                        select: new[] { "IndexRowKey" });
                    var indexRowKey = entity.Value.GetString("IndexRowKey");
                    await MergeSessionIndexAsync(tenantId, indexRowKey, update);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "SessionsIndex merge skipped for ExcessiveEventsAlerted on {SessionId}", sessionId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to mark session {SessionId} as ExcessiveEventsAlerted", sessionId);
            }
        }

        internal static readonly string[] SessionBlockDateColumns = { "BlockedAt", "BlockedUntil" };
        internal static readonly string[] SessionBlockStringColumns = { "BlockAction", "BlockCause" };
        internal static readonly string[] SessionBlockCountColumns = { "BlockEventCount", "BlockEventThreshold" };

        /// <summary>
        /// Merges the block record into the Sessions row and the SessionsIndex mirror. A later record
        /// merges over an earlier one; the columns it leaves out are ignored on read
        /// (<c>MapToSessionSummary</c>). Best-effort: failures are logged and reported as false.
        /// </summary>
        public async Task<bool> RecordSessionBlockAsync(string tenantId, string sessionId, SessionBlockRecord record)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));
            SecurityValidator.EnsureValidGuid(sessionId, nameof(sessionId));

            try
            {
                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);
                var update = new TableEntity(tenantId, sessionId)
                {
                    ["BlockedAt"] = EnsureUtc(record.BlockedAt),
                    ["BlockAction"] = record.Action,
                    ["BlockCause"] = record.Cause,
                };
                if (record.BlockedUntil.HasValue)
                    update["BlockedUntil"] = EnsureUtc(record.BlockedUntil.Value);
                if (record.EventCount.HasValue)
                    update["BlockEventCount"] = record.EventCount.Value;
                if (record.EventThreshold.HasValue)
                    update["BlockEventThreshold"] = record.EventThreshold.Value;
                await tableClient.UpdateEntityAsync(update, ETag.All, TableUpdateMode.Merge);

                // Dual-write into SessionsIndex so the session list sees the record without a separate read.
                try
                {
                    var entity = await tableClient.GetEntityAsync<TableEntity>(tenantId, sessionId,
                        select: new[] { "IndexRowKey" });
                    var indexRowKey = entity.Value.GetString("IndexRowKey");
                    await MergeSessionIndexAsync(tenantId, indexRowKey, update);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "SessionsIndex merge failed for the block record of {SessionId}", sessionId);
                }
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to record the block on session {SessionId}", sessionId);
                return false;
            }
        }

        #endregion
    }
}
