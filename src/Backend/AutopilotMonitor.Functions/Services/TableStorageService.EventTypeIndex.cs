using System.Diagnostics;
using Azure;
using Azure.Data.Tables;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services
{
    /// <summary>
    /// EventTypeIndex: "which sessions have an event of type X". PartitionKey = {tenantId}_{eventType},
    /// RowKey = {inverted ticks of the session's start}_{sessionId}, one row per session and type.
    /// <para>
    /// An event from before the start moves the start back, and with it the key. A row left under the old
    /// key names the session a second time, so its events are read and counted twice. Three things keep it
    /// to one row: the ingest writes the index after the batch has settled the start; whoever moves the
    /// start moves the rows along (<see cref="MoveEventTypeIndexRowsAsync"/>, called where the SessionsIndex
    /// row moves); and a writer that still used the old start sees that on its second read and moves its own
    /// rows. What a stopped instance leaves behind is merged by <see cref="ReconcileEventTypeIndexAsync"/>.
    /// </para>
    /// Both rows of a move lie in one partition: it is a single transaction, so there is never no row.
    /// </summary>
    public partial class TableStorageService
    {
        private const int EventIndexAttempts = 3;
        private const int EventIndexMoveParallelism = 8;

        /// <summary>Upserts the session's index row of every event type in the batch.</summary>
        public async Task UpsertEventTypeIndexBatchAsync(string tenantId, string sessionId, IEnumerable<EnrollmentEvent> events)
        {
            try
            {
                var groups = events.GroupBy(e => e.EventType).ToList();
                if (groups.Count == 0) return;

                var index = _tableServiceClient.GetTableClient(Constants.TableNames.EventTypeIndex);
                var startedAt = await ReadSessionStartAsync(tenantId, sessionId) ?? groups.SelectMany(g => g).Min(e => e.Timestamp);
                var rowKey = ComputeIndexRowKey(startedAt, sessionId);

                foreach (var group in groups)
                    await UpsertEventTypeIndexRowAsync(index, tenantId, sessionId, group.Key, rowKey, EventIndexFacts.Of(group));

                // The start can move while the rows are written: the next batch follows within a second and nobody
                // waits for this write. Its mover did not see these rows yet, so they move here.
                for (var attempt = 0; attempt < EventIndexAttempts; attempt++)
                {
                    if (await ReadSessionStartAsync(tenantId, sessionId) is not { } current) break;
                    var currentRowKey = ComputeIndexRowKey(current, sessionId);
                    if (currentRowKey == rowKey) break;
                    foreach (var group in groups)
                        await MoveEventTypeIndexRowAsync(index, tenantId, sessionId, group.Key, rowKey, currentRowKey);
                    rowKey = currentRowKey;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to upsert EventTypeIndex for session {SessionId}", sessionId);
            }
        }

        /// <summary>
        /// Moves the session's index rows from the key of its former start to the key of the new one. The types come
        /// from the session's stored events: a start moves within the first uploads, when there are few. A failure is
        /// logged, never thrown; the rows it leaves are merged by the weekly reconciliation.
        /// </summary>
        private async Task MoveEventTypeIndexRowsAsync(string tenantId, string sessionId, string fromRowKey, string toRowKey)
        {
            try
            {
                var eventTypes = new HashSet<string>(StringComparer.Ordinal);
                await foreach (var row in _tableServiceClient.GetTableClient(Constants.TableNames.Events).QueryAsync<TableEntity>(
                    filter: $"PartitionKey eq '{tenantId}_{sessionId}'", maxPerPage: 1000, select: new[] { "EventType" }))
                {
                    if (row.GetString("EventType") is { Length: > 0 } eventType) eventTypes.Add(eventType);
                }

                var index = _tableServiceClient.GetTableClient(Constants.TableNames.EventTypeIndex);
                await Parallel.ForEachAsync(eventTypes, new ParallelOptions { MaxDegreeOfParallelism = EventIndexMoveParallelism },
                    async (eventType, _) => await MoveEventTypeIndexRowAsync(index, tenantId, sessionId, eventType, fromRowKey, toRowKey));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to move the EventTypeIndex rows of session {SessionId} to its new start", sessionId);
            }
        }

        private async Task<DateTime?> ReadSessionStartAsync(string tenantId, string sessionId)
        {
            var session = await _tableServiceClient.GetTableClient(Constants.TableNames.Sessions)
                .GetEntityIfExistsAsync<TableEntity>(tenantId, sessionId, select: new[] { "StartedAt" });
            return session.HasValue ? session.Value!.GetDateTimeOffset("StartedAt")?.UtcDateTime : null;
        }

        private static TableEntity EventTypeIndexRow(string tenantId, string sessionId, string eventType, string rowKey, EventIndexFacts facts)
        {
            var row = facts.ToChange($"{tenantId}_{eventType}", rowKey);
            row["SessionId"] = sessionId;
            row["TenantId"] = tenantId;
            row["EventType"] = eventType;
            return row;
        }

        private static async Task UpsertEventTypeIndexRowAsync(
            TableClient index, string tenantId, string sessionId, string eventType, string rowKey, EventIndexFacts facts)
        {
            for (var attempt = 1; ; attempt++)
            {
                var existing = await index.GetEntityIfExistsAsync<TableEntity>($"{tenantId}_{eventType}", rowKey);
                var row = EventTypeIndexRow(tenantId, sessionId, eventType, rowKey,
                    existing.HasValue ? EventIndexFacts.Of(existing.Value!).With(facts) : facts);
                try
                {
                    if (existing.HasValue) await index.UpdateEntityAsync(row, existing.Value!.ETag, TableUpdateMode.Replace);
                    else await index.AddEntityAsync(row);
                    return;
                }
                catch (RequestFailedException ex) when (IsRowConflict(ex) && attempt < EventIndexAttempts)
                {
                    // Another writer was faster: read its row and merge again.
                }
            }
        }

        private static async Task MoveEventTypeIndexRowAsync(
            TableClient index, string tenantId, string sessionId, string eventType, string fromRowKey, string toRowKey)
        {
            var partitionKey = $"{tenantId}_{eventType}";
            for (var attempt = 1; ; attempt++)
            {
                var stale = await index.GetEntityIfExistsAsync<TableEntity>(partitionKey, fromRowKey);
                if (!stale.HasValue) return;
                var target = await index.GetEntityIfExistsAsync<TableEntity>(partitionKey, toRowKey);

                var facts = EventIndexFacts.Of(stale.Value!);
                var row = EventTypeIndexRow(tenantId, sessionId, eventType, toRowKey,
                    target.HasValue ? EventIndexFacts.Of(target.Value!).With(facts) : facts);
                var move = new[]
                {
                    target.HasValue
                        ? new TableTransactionAction(TableTransactionActionType.UpdateReplace, row, target.Value!.ETag)
                        : new TableTransactionAction(TableTransactionActionType.Add, row),
                    new TableTransactionAction(TableTransactionActionType.Delete, stale.Value!, stale.Value!.ETag),
                };
                try
                {
                    await index.SubmitTransactionAsync(move);
                    return;
                }
                catch (RequestFailedException ex) when (IsRowConflict(ex) && attempt < EventIndexAttempts)
                {
                    // One of the rows changed, or somebody else has moved it already.
                }
            }
        }

        private static bool IsRowConflict(RequestFailedException ex) => ex.Status is 404 or 409 or 412;

        /// <summary>
        /// Reads the whole index once for the weekly reconciliation: the sessions it names, and the sessions it names
        /// twice under one event type, whose rows it merges into the one with the earliest start (a start only moves
        /// back, so that is the key the writer uses). A session written after <paramref name="writtenBefore"/> is left
        /// alone, and merging stops after <paramref name="mergeBudget"/>; both are found again by the next run.
        /// Duplicates of a session that started after <paramref name="newSince"/> count as new. An older session that
        /// goes on (a pre-provisioned device unpacked weeks later) can still meet a row from before rows moved along.
        /// </summary>
        public async Task<EventTypeIndexReconcile> ReconcileEventTypeIndexAsync(
            DateTime writtenBefore, DateTime? newSince, TimeSpan mergeBudget, CancellationToken ct = default)
        {
            var index = _tableServiceClient.GetTableClient(Constants.TableNames.EventTypeIndex);
            var result = new EventTypeIndexReconcile();
            var newSinceKey = newSince is { } since ? RowKeyCodec.InvertedTicks(since) : null;
            var merging = new Stopwatch();
            // A table scan returns whole partitions in order, so the rows of one session and type meet in here.
            var partition = new Dictionary<string, List<TableEntity>>(StringComparer.OrdinalIgnoreCase);
            string? partitionKey = null;

            async Task ClosePartitionAsync()
            {
                var duplicates = partition.Values.Where(rows => rows.Count > 1).ToList();
                partition.Clear();
                if (duplicates.Count == 0) return;

                var due = new List<List<TableEntity>>();
                foreach (var rows in duplicates)
                {
                    result.DuplicateRows += rows.Count - 1;
                    var lastWrite = rows.Max(r => r.Timestamp!.Value.UtcDateTime);
                    if (newSinceKey != null && rows.All(r => string.CompareOrdinal(r.RowKey, 0, newSinceKey, 0, newSinceKey.Length) <= 0))
                        result.NewDuplicateRows += rows.Count - 1;
                    if (lastWrite <= writtenBefore) due.Add(rows);
                }
                if (merging.Elapsed >= mergeBudget)
                {
                    result.BudgetExhausted |= due.Count > 0;
                    return;
                }
                merging.Start();
                result.MergedRows += await MergeDuplicateIndexRowsAsync(index, due, ct);
                merging.Stop();
            }

            await foreach (var row in index.QueryAsync<TableEntity>(maxPerPage: 1000,
                // Timestamp must be named in a projection; the ETag always travels with the row.
                select: new[] { "PartitionKey", "RowKey", "Timestamp", "SessionId", "TenantId", "MaxSeverity", "Sources" }, cancellationToken: ct))
            {
                if (!string.Equals(row.PartitionKey, partitionKey, StringComparison.Ordinal))
                {
                    await ClosePartitionAsync();
                    partitionKey = row.PartitionKey;
                }

                var sessionId = row.GetString("SessionId");
                if (string.IsNullOrEmpty(sessionId)) continue; // the readers skip such rows as well

                // Rows older than the TenantId column: PartitionKey is {tenantId}_{eventType} and a tenant id
                // (a GUID) never contains an underscore.
                var cut = row.PartitionKey.IndexOf('_');
                var tenantId = row.GetString("TenantId") is { Length: > 0 } column ? column : cut > 0 ? row.PartitionKey[..cut] : null;
                if (tenantId == null) continue;

                result.SessionKeys.Add((tenantId, sessionId));
                if (partition.TryGetValue(sessionId, out var rows)) rows.Add(row);
                else partition[sessionId] = new List<TableEntity>(1) { row };
            }
            await ClosePartitionAsync();
            return result;
        }

        /// <summary>Merges each session's rows of one partition into its last key (the earliest start) and returns how many rows went.</summary>
        private async Task<int> MergeDuplicateIndexRowsAsync(TableClient index, List<List<TableEntity>> sessions, CancellationToken ct)
        {
            var merges = sessions.Select(rows =>
            {
                rows.Sort((a, b) => string.CompareOrdinal(b.RowKey, a.RowKey));
                var kept = EventIndexFacts.Of(rows[0]);
                var all = rows.Skip(1).Aggregate(kept, (facts, row) => facts.With(EventIndexFacts.Of(row)));
                var actions = rows.Skip(1).Select(r => new TableTransactionAction(TableTransactionActionType.Delete, r, r.ETag)).ToList();
                // The kept row is written also when it says everything already: its ETag is what proves it is still there.
                actions.Insert(0, new TableTransactionAction(
                    TableTransactionActionType.UpdateMerge, all.ToChange(rows[0].PartitionKey, rows[0].RowKey), rows[0].ETag));
                return actions;
            }).ToList();

            var merged = 0;
            var batch = new List<List<TableTransactionAction>>();
            async Task SubmitAsync()
            {
                if (batch.Count == 0) return;
                merged += await SubmitMergesAsync(index, batch, ct) ?? 0;
                batch.Clear();
            }
            foreach (var merge in merges)
            {
                if (batch.Sum(m => m.Count) + merge.Count > BatchActionLimit) await SubmitAsync();
                if (merge.Count <= BatchActionLimit)
                {
                    batch.Add(merge);
                    continue;
                }
                // More rows than one transaction takes (every batch of an unknown session once had a key of its own).
                // The first part carries what all of them say; the others only delete, so none runs without it.
                foreach (var part in merge.Chunk(BatchActionLimit))
                {
                    if (await SubmitMergesAsync(index, new List<List<TableTransactionAction>> { part.ToList() }, ct) is not { } gone) break;
                    merged += gone;
                }
            }
            await SubmitAsync();
            return merged;
        }

        /// <summary>Submits the merges as one transaction and returns how many rows went; null when a single one failed.</summary>
        private async Task<int?> SubmitMergesAsync(TableClient index, List<List<TableTransactionAction>> merges, CancellationToken ct)
        {
            try
            {
                await index.SubmitTransactionAsync(merges.SelectMany(m => m), ct);
                return merges.Sum(m => m.Count(a => a.ActionType == TableTransactionActionType.Delete));
            }
            catch (RequestFailedException ex) when (merges.Count > 1 && IsRowConflict(ex))
            {
                // One changed row fails the whole transaction: the other sessions go one by one.
                var merged = 0;
                foreach (var merge in merges)
                    merged += await SubmitMergesAsync(index, new List<List<TableTransactionAction>> { merge }, ct) ?? 0;
                return merged;
            }
            catch (RequestFailedException ex)
            {
                _logger.LogWarning(ex, "Merging duplicate EventTypeIndex rows in {PartitionKey} failed; the next run finds them again",
                    merges[0][0].Entity.PartitionKey);
                return null;
            }
        }

        /// <summary>What an index row says about the session's events of its type, and how two rows become one.</summary>
        private sealed record EventIndexFacts(int MaxSeverity, IReadOnlyCollection<string> Sources)
        {
            /// <summary>Below every severity: a row without the column never wins a merge.</summary>
            private const int NoSeverity = -2;

            public static EventIndexFacts Of(IEnumerable<EnrollmentEvent> events) => new(
                (int)events.Max(e => e.Severity),
                events.Select(e => e.Source).Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).ToList());

            public static EventIndexFacts Of(TableEntity row) => new(
                row.GetInt32("MaxSeverity") ?? NoSeverity,
                (row.GetString("Sources") ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

            public EventIndexFacts With(EventIndexFacts other)
                => new(Math.Max(MaxSeverity, other.MaxSeverity), Sources.Concat(other.Sources).ToList());

            /// <summary>The columns two rows can differ in.</summary>
            public TableEntity ToChange(string partitionKey, string rowKey) => new(partitionKey, rowKey)
            {
                ["MaxSeverity"] = MaxSeverity,
                ["MaxSeverityName"] = ((EventSeverity)MaxSeverity).ToString(),
                ["Sources"] = string.Join(",", Sources.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.OrdinalIgnoreCase)),
            };
        }
    }
}
