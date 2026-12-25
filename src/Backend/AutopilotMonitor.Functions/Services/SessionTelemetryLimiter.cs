using System;
using System.Linq;
using System.Threading.Tasks;
using Azure;
using Azure.Data.Tables;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Telemetry;
using AutopilotMonitor.Shared;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services
{
    /// <summary>What an upload brings: rows per table and the size of their payloads.</summary>
    public readonly record struct SessionTelemetryUpload(int Events, int Signals, int Transitions, long PayloadBytes);

    /// <summary>How many rows of an upload may be stored, counted from its start.</summary>
    public readonly record struct SessionTelemetryAdmission(int Events, int Signals, int Transitions);

    /// <summary>
    /// The ceiling on what one session may store. A device decides how much it uploads, and every row
    /// of a session is read again when the session is deleted, so without a ceiling one device sets
    /// the cost of a deletion. It is fixed, not configurable: the thresholds an operator sets
    /// (<c>ExcessiveEventCountThreshold</c>, the auto-action) are far below it and stop honest runaways.
    /// <para>
    /// The counters live on the Sessions row and are written BEFORE the rows are stored, so a caller
    /// that drops the connection or uploads in parallel is counted all the same. A replayed upload
    /// counts again; the distance to real sessions (the largest have about 5,000 rows per table)
    /// leaves room for that. <c>EventCount</c>, which the event pipeline raises after storing, counts
    /// too: it covers what a session stored before this counter existed.
    /// </para>
    /// </summary>
    public class SessionTelemetryLimiter
    {
        /// <summary>Rows per session in each of Events, Signals and DecisionTransitions.</summary>
        public const int MaxRowsPerTable = 20_000;

        /// <summary>Payload bytes per session over the three tables; exceeded by at most one upload.</summary>
        public const long MaxPayloadBytes = 256L * 1024 * 1024;

        public const string AdmittedEventCountColumn = "AdmittedEventCount";
        public const string SignalCountColumn = "SignalCount";
        public const string TransitionCountColumn = "TransitionCount";
        public const string PayloadBytesColumn = "TelemetryBytes";

        /// <summary>When the first row was refused; its write decides who reports the ceiling.</summary>
        public const string CeilingReachedAtColumn = "TelemetryCeilingAt";

        /// <summary>What the limiter reads off the Sessions row; part of the ingest guard's projection.</summary>
        public static readonly string[] Columns =
        {
            "EventCount", AdmittedEventCountColumn, SignalCountColumn, TransitionCountColumn, PayloadBytesColumn, CeilingReachedAtColumn,
        };

        private readonly TableStorageService _storage;
        private readonly OpsEventService _opsEvents;
        private readonly StorageMetrics? _metrics;
        private readonly ILogger<SessionTelemetryLimiter> _logger;

        public SessionTelemetryLimiter(
            TableStorageService storage, OpsEventService opsEvents, ILogger<SessionTelemetryLimiter> logger, StorageMetrics? metrics = null)
        {
            _storage = storage;
            _opsEvents = opsEvents;
            _logger = logger;
            _metrics = metrics;
        }

        /// <summary>
        /// Counts <paramref name="upload"/> on the Sessions row and returns what of it may be stored.
        /// <paramref name="sessionRow"/> is the row the ingest guard has just read; it is read again
        /// only when someone else wrote it in between. Null when the count could not be written
        /// against other writers: the caller must not store anything and has the agent try later.
        /// </summary>
        public virtual async Task<SessionTelemetryAdmission?> AdmitAsync(
            string tenantId, string sessionId, TableEntity sessionRow, SessionTelemetryUpload upload)
        {
            var table = _storage.GetTableClient(Constants.TableNames.Sessions);
            TableEntity? row = sessionRow;
            SessionTelemetryAdmission? admission = null;
            var firstRefusal = false;

            await TableCasRetry.RunAsync(async () =>
            {
                row ??= (await table.GetEntityAsync<TableEntity>(tenantId, sessionId, Columns).ConfigureAwait(false)).Value;
                var current = row;
                row = null;

                var (admitted, update) = Decide(current, upload, DateTime.UtcNow);
                if (update != null)
                {
                    update.PartitionKey = tenantId;
                    update.RowKey = sessionId;
                    await table.UpdateEntityAsync(update, current.ETag, TableUpdateMode.Merge).ConfigureAwait(false);
                }
                firstRefusal = update?.ContainsKey(CeilingReachedAtColumn) == true;
                admission = admitted;
                return update != null;
            }, "AdmitSessionTelemetry", Constants.TableNames.Sessions, $"{tenantId}/{sessionId}", _metrics, _logger).ConfigureAwait(false);

            if (admission is { } result
                && (result.Events < upload.Events || result.Signals < upload.Signals || result.Transitions < upload.Transitions))
            {
                _logger.LogWarning(
                    "Session {SessionId} (tenant {TenantId}) is at its telemetry ceiling: stored {Events}/{AllEvents} events, {Signals}/{AllSignals} signals, {Transitions}/{AllTransitions} transitions of this upload",
                    sessionId, tenantId, result.Events, upload.Events, result.Signals, upload.Signals, result.Transitions, upload.Transitions);
                if (firstRefusal)
                    await _opsEvents.RecordSessionTelemetryCeilingReachedAsync(tenantId, sessionId, MaxRowsPerTable, MaxPayloadBytes).ConfigureAwait(false);
            }
            return admission;
        }

        /// <summary>
        /// The rule: what of the upload fits, and the columns to merge. No write is needed when nothing
        /// fits and the ceiling is on record, so a device that keeps uploading costs no more writes.
        /// </summary>
        internal static (SessionTelemetryAdmission Admitted, TableEntity? Update) Decide(
            TableEntity sessionRow, SessionTelemetryUpload upload, DateTime nowUtc)
        {
            var events = Math.Max(sessionRow.GetInt32("EventCount") ?? 0, sessionRow.GetInt32(AdmittedEventCountColumn) ?? 0);
            var signals = sessionRow.GetInt32(SignalCountColumn) ?? 0;
            var transitions = sessionRow.GetInt32(TransitionCountColumn) ?? 0;
            var bytes = sessionRow.GetInt64(PayloadBytesColumn) ?? 0;

            var room = bytes < MaxPayloadBytes;
            int Fit(int stored, int offered) => room ? Math.Clamp(MaxRowsPerTable - stored, 0, offered) : 0;
            var admitted = new SessionTelemetryAdmission(
                Fit(events, upload.Events), Fit(signals, upload.Signals), Fit(transitions, upload.Transitions));

            var anyAdmitted = admitted.Events + admitted.Signals + admitted.Transitions > 0;
            var refused = admitted != new SessionTelemetryAdmission(upload.Events, upload.Signals, upload.Transitions);
            var reportRefusal = refused && sessionRow.GetDateTimeOffset(CeilingReachedAtColumn) == null;
            if (!anyAdmitted && !reportRefusal) return (admitted, null);

            var update = new TableEntity();
            if (anyAdmitted) update[PayloadBytesColumn] = bytes + upload.PayloadBytes;
            if (admitted.Events > 0) update[AdmittedEventCountColumn] = events + admitted.Events;
            if (admitted.Signals > 0) update[SignalCountColumn] = signals + admitted.Signals;
            if (admitted.Transitions > 0) update[TransitionCountColumn] = transitions + admitted.Transitions;
            if (reportRefusal) update[CeilingReachedAtColumn] = nowUtc;
            return (admitted, update);
        }
    }
}
