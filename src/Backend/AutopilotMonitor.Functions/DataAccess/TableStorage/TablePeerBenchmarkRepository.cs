using System.Text.Json;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Azure;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.DataAccess.TableStorage
{
    /// <summary>
    /// Table Storage implementation of <see cref="IPeerBenchmarkRepository"/>. Both current-state
    /// tables keep one partition per tenant: RK = group key with the group's figures as JSON, plus
    /// RK <see cref="TenantRowKey"/> for the figures that belong to no group. <c>PeerBenchmarkHistory</c>
    /// keeps one partition per tenant with typed columns, RK = "{yyyy-MM}|{kind}|{group}", and the month
    /// markers in partition <see cref="GlobalPartition"/> (RK = "{yyyy-MM}"). Every read throws on a
    /// storage failure.
    /// </summary>
    public class TablePeerBenchmarkRepository : IPeerBenchmarkRepository
    {
        internal const string TenantRowKey = "tenant";
        private const string JsonColumn = "Json";
        private const string KindColumn = "Kind";
        private const string OtherOrganizationsColumn = "OtherOrganizations";
        private const string ViewOnlyColumn = "ViewOnly";
        private const string NotComparedKind = "not_compared";

        /// <summary>Partition of the month markers; a tenant id is a GUID and never matches it.</summary>
        internal const string GlobalPartition = "global";
        internal const string OwnKind = "own";
        internal const string OthersKind = "others";
        private const string MonthKind = "month";
        private const string MonthEndColumn = "MonthEnd";
        private const string ComputedAtColumn = "ComputedAt";
        private const string GroupColumn = "Group";

        /// <summary>The session columns the computation reads; all of them are mirrored on SessionsIndex.</summary>
        internal static readonly string[] SessionProjection =
        {
            "PartitionKey", "RowKey", "SessionId", "StartedAt", "CompletedAt", "Status", "DurationSeconds",
            "Manufacturer", "Model", "SerialNumber", "EnrollmentType", "IsPreProvisioned", "IsSelfDeployingProfile",
            "IsHybridJoin", "IsCloudPc",
        };

        internal static readonly string[] BreakdownProjection =
        {
            "PartitionKey", "RowKey", "AttributionVersion", "UnattributedSeconds", "BlockingAppCount", "QualityFlags",
            "SegmentsJson", "OsUpdatesJson", "RealmJoinJson",
        };

        internal static readonly string[] AppInstallProjection =
        {
            "PartitionKey", "RowKey", "TenantId", "SessionId", "AppName", "Source", "Status", "TerminalState",
            "DurationSeconds", "StartedAt", "AppIdCollision",
        };

        private readonly TableStorageService _storage;
        private readonly TableClient _stats;
        private readonly TableClient _results;
        private readonly TableClient _history;

        public TablePeerBenchmarkRepository(TableStorageService storage)
        {
            _storage = storage;
            _stats = storage.GetTableClient(Constants.TableNames.PeerBenchmarkTenantStats);
            _results = storage.GetTableClient(Constants.TableNames.PeerBenchmarkResults);
            _history = storage.GetTableClient(Constants.TableNames.PeerBenchmarkHistory);
        }

        public async Task<List<SessionSummary>> GetSessionsSinceAsync(DateTime sinceUtc, CancellationToken cancellationToken)
        {
            var tenantIds = await _storage.GetEnrolledTenantIdsCachedAsync();
            return await _storage.DrainSessionsIndexWindowAsync(tenantIds, sinceUtc, null, SessionProjection, cancellationToken);
        }

        public async Task<List<SessionTimeBreakdown>> GetTimeBreakdownsSinceAsync(string tenantId, DateTime sinceUtc, CancellationToken cancellationToken)
        {
            // A breakdown is computed at its session's terminal transition or later, never before the
            // session started: filtering on ComputedAt keeps every breakdown of a session that started
            // at or after sinceUtc.
            var table = _storage.GetTableClient(Constants.TableNames.SessionTimeBreakdowns);
            var rows = new List<SessionTimeBreakdown>();
            await foreach (var entity in table.QueryAsync<TableEntity>(
                filter: TableClient.CreateQueryFilter($"PartitionKey eq {tenantId} and ComputedAt ge {sinceUtc}"),
                select: BreakdownProjection, cancellationToken: cancellationToken))
            {
                rows.Add(TableStorageService.MapToSessionTimeBreakdown(entity));
            }
            return rows;
        }

        public async Task<List<AppInstallSummary>> GetAppInstallsSinceAsync(string tenantId, DateTime sinceUtc, CancellationToken cancellationToken)
        {
            var table = _storage.GetTableClient(Constants.TableNames.AppInstallSummaries);
            var rows = new List<AppInstallSummary>();
            await foreach (var entity in table.QueryAsync<TableEntity>(
                filter: TableClient.CreateQueryFilter($"PartitionKey eq {tenantId} and StartedAt ge {sinceUtc}"),
                select: AppInstallProjection, cancellationToken: cancellationToken))
            {
                rows.Add(_storage.MapToAppInstallSummary(entity));
            }
            return rows;
        }

        public async Task<HashSet<string>> GetExcludedTenantIdsAsync(CancellationToken cancellationToken)
            => new HashSet<string>(
                await _storage.QueryTenantIdsWithConfigFlagAsync(nameof(TenantConfiguration.PeerBenchmarkExcluded), cancellationToken),
                StringComparer.OrdinalIgnoreCase);

        public async Task<HashSet<string>> GetViewOnlyTenantIdsAsync(CancellationToken cancellationToken)
            => new HashSet<string>(
                await _storage.QueryTenantIdsWithConfigFlagAsync(nameof(TenantConfiguration.PeerBenchmarkViewOnly), cancellationToken),
                StringComparer.OrdinalIgnoreCase);

        public Task SaveTenantStatsAsync(PeerBenchmarkTenantStats stats, CancellationToken cancellationToken)
        {
            var rows = new List<TableEntity> { TenantRow(stats.TenantId, stats.ComputedAtUtc, stats.VirtualMachineEnrollments, stats.ViewOnly) };
            rows.AddRange(stats.Groups.Select(g => JsonRow(stats.TenantId, g.Group, g, kind: null)));
            return ReplacePartitionAsync(_stats, stats.TenantId, rows, cancellationToken);
        }

        public async Task<List<PeerBenchmarkTenantStats>> GetAllTenantStatsAsync(CancellationToken cancellationToken)
        {
            var byTenant = new Dictionary<string, PeerBenchmarkTenantStats>(StringComparer.OrdinalIgnoreCase);
            await foreach (var entity in _stats.QueryAsync<TableEntity>(cancellationToken: cancellationToken))
            {
                if (!byTenant.TryGetValue(entity.PartitionKey, out var stats))
                    byTenant[entity.PartitionKey] = stats = new PeerBenchmarkTenantStats { TenantId = entity.PartitionKey };

                if (entity.RowKey == TenantRowKey)
                {
                    stats.ComputedAtUtc = entity.GetDateTimeOffset("ComputedAt")?.UtcDateTime ?? DateTime.MinValue;
                    stats.VirtualMachineEnrollments = entity.GetInt32("VirtualMachineEnrollments") ?? 0;
                    stats.ViewOnly = entity.GetBoolean(ViewOnlyColumn) ?? false;
                }
                else
                {
                    stats.Groups.Add(ReadJson<PeerBenchmarkGroupStats>(entity));
                }
            }
            return byTenant.Values.ToList();
        }

        public Task SaveResultAsync(PeerBenchmarkTenantResult result, CancellationToken cancellationToken)
        {
            var rows = new List<TableEntity> { TenantRow(result.TenantId, result.ComputedAtUtc, result.VirtualMachineEnrollments, result.ViewOnly) };
            rows.AddRange(result.Groups.Select(g => JsonRow(result.TenantId, g.Group, g, kind: null)));
            rows.AddRange(result.NotCompared.Select(n => JsonRow(result.TenantId, n.Group, n, NotComparedKind)));
            // The count stays beside the JSON, for the operator: the response is built from the JSON alone.
            foreach (var row in rows)
            {
                if (result.OtherOrganizations.TryGetValue(row.RowKey, out var others))
                    row[OtherOrganizationsColumn] = others;
            }
            return ReplacePartitionAsync(_results, result.TenantId, rows, cancellationToken);
        }

        public async Task<PeerBenchmarkTenantResult?> GetResultAsync(string tenantId, CancellationToken cancellationToken)
        {
            var result = new PeerBenchmarkTenantResult { TenantId = tenantId };
            var found = false;
            await foreach (var entity in _results.QueryAsync<TableEntity>(
                filter: TableClient.CreateQueryFilter($"PartitionKey eq {tenantId}"), cancellationToken: cancellationToken))
            {
                if (entity.RowKey == TenantRowKey)
                {
                    found = true;
                    result.ComputedAtUtc = entity.GetDateTimeOffset("ComputedAt")?.UtcDateTime ?? DateTime.MinValue;
                    result.VirtualMachineEnrollments = entity.GetInt32("VirtualMachineEnrollments") ?? 0;
                    result.ViewOnly = entity.GetBoolean(ViewOnlyColumn) ?? false;
                }
                else
                {
                    if (entity.GetString(KindColumn) == NotComparedKind)
                        result.NotCompared.Add(ReadJson<PeerBenchmarkNotCompared>(entity));
                    else
                        result.Groups.Add(ReadJson<PeerBenchmarkGroupResult>(entity));
                    if (entity.GetInt32(OtherOrganizationsColumn) is int others)
                        result.OtherOrganizations[entity.RowKey] = others;
                }
            }
            if (!found) return null;

            // Rows come back in key order; the stored order is the one step B decided.
            result.Groups = result.Groups.OrderByDescending(g => g.OwnSucceeded).ThenBy(g => Array.IndexOf(PeerBenchmarkGroups.All, g.Group)).ToList();
            result.NotCompared = result.NotCompared.OrderBy(n => Array.IndexOf(PeerBenchmarkGroups.All, n.Group)).ToList();
            return result;
        }

        public async Task<HashSet<string>> GetStoredTenantIdsAsync(CancellationToken cancellationToken)
        {
            var tenantIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var table in new[] { _stats, _results })
            {
                await foreach (var entity in table.QueryAsync<TableEntity>(
                    filter: TableClient.CreateQueryFilter($"RowKey eq {TenantRowKey}"),
                    select: new[] { "PartitionKey" }, cancellationToken: cancellationToken))
                {
                    tenantIds.Add(entity.PartitionKey);
                }
            }
            return tenantIds;
        }

        public async Task DeleteTenantAsync(string tenantId, CancellationToken cancellationToken)
        {
            await ReplacePartitionAsync(_stats, tenantId, new List<TableEntity>(), cancellationToken);
            await ReplacePartitionAsync(_results, tenantId, new List<TableEntity>(), cancellationToken);
        }

        // ── Finished months (PeerBenchmarkHistory) ──

        public async Task<HashSet<string>> GetFinishedMonthsAsync(CancellationToken cancellationToken)
        {
            var months = new HashSet<string>(StringComparer.Ordinal);
            await foreach (var entity in _history.QueryAsync<TableEntity>(
                filter: TableClient.CreateQueryFilter($"PartitionKey eq {GlobalPartition}"),
                select: new[] { "PartitionKey", "RowKey" }, cancellationToken: cancellationToken))
            {
                months.Add(entity.RowKey);
            }
            return months;
        }

        /// <summary>
        /// Writes an others row per point and an own row per point with an own side, and deletes the tenant's other rows
        /// of the month, in one transaction: a retried month leaves nothing of an earlier attempt behind. A month holds
        /// at most two rows per group, far below the 100 actions of a transaction.
        /// </summary>
        public async Task SaveMonthAsync(string tenantId, DateTime monthEndUtc, IReadOnlyList<PeerBenchmarkMonthPoint> points, CancellationToken cancellationToken)
        {
            var month = PeerBenchmarkMonths.KeyOfMonthEndingAt(monthEndUtc);
            var rows = new List<TableEntity>();
            foreach (var point in points)
            {
                // A point of another organization in this partition would show its own values to this one.
                if (!string.Equals(point.TenantId, tenantId, StringComparison.OrdinalIgnoreCase) || point.MonthEndUtc != monthEndUtc)
                    throw new ArgumentException($"Month point {point.TenantId}/{point.Group} does not belong to {tenantId} {month}.", nameof(points));
                rows.Add(OthersRow(tenantId, month, point));
                if (point.OwnSucceeded != null)
                    rows.Add(OwnRow(tenantId, month, point));
            }

            var keep = new HashSet<string>(rows.Select(r => r.RowKey), StringComparer.Ordinal);
            var actions = rows.Select(r => new TableTransactionAction(TableTransactionActionType.UpsertReplace, r)).ToList();
            // '}' sorts right after '|': the range holds every "{month}|…" key of the partition.
            var first = month + "|";
            var end = month + "}";
            await foreach (var existing in _history.QueryAsync<TableEntity>(
                filter: TableClient.CreateQueryFilter($"PartitionKey eq {tenantId} and RowKey ge {first} and RowKey lt {end}"),
                select: new[] { "PartitionKey", "RowKey" }, cancellationToken: cancellationToken))
            {
                if (!keep.Contains(existing.RowKey))
                    actions.Add(new TableTransactionAction(TableTransactionActionType.Delete, existing));
            }
            if (actions.Count > 0)
                await _history.SubmitTransactionAsync(actions, cancellationToken);
        }

        public async Task SaveMonthMarkerAsync(PeerBenchmarkMonthMarker marker, CancellationToken cancellationToken)
            => await _history.UpsertEntityAsync(new TableEntity(GlobalPartition, PeerBenchmarkMonths.KeyOfMonthEndingAt(marker.MonthEndUtc))
            {
                [KindColumn] = MonthKind,
                [MonthEndColumn] = Utc(marker.MonthEndUtc),
                [ComputedAtColumn] = Utc(marker.ComputedAtUtc),
                ["Organizations"] = marker.Organizations,
                ["Groups"] = string.Join(",", marker.Groups),
                ["OthersRows"] = marker.OthersRows,
                ["OwnRows"] = marker.OwnRows,
            }, TableUpdateMode.Replace, cancellationToken);

        public async Task<List<PeerBenchmarkMonthPoint>> GetMonthsAsync(string tenantId, CancellationToken cancellationToken)
        {
            var points = new Dictionary<string, PeerBenchmarkMonthPoint>(StringComparer.Ordinal);
            var ownRows = new List<TableEntity>();
            await foreach (var entity in _history.QueryAsync<TableEntity>(
                filter: TableClient.CreateQueryFilter($"PartitionKey eq {tenantId}"), cancellationToken: cancellationToken))
            {
                var kind = entity.GetString(KindColumn);
                if (kind == OthersKind)
                    points[MonthAndGroup(entity.RowKey)] = ReadOthers(tenantId, entity);
                else if (kind == OwnKind)
                    ownRows.Add(entity);
            }

            // An own row without its others row is no point: the month shows nothing without the other organizations.
            foreach (var entity in ownRows)
            {
                if (points.TryGetValue(MonthAndGroup(entity.RowKey), out var point))
                    ApplyOwn(point, entity);
            }

            return points.Values
                .OrderBy(p => p.MonthEndUtc).ThenBy(p => Array.IndexOf(PeerBenchmarkGroups.All, p.Group))
                .ToList();
        }

        public Task<int> DeleteMonthsAsync(string tenantId, CancellationToken cancellationToken)
            => DeleteHistoryRowsAsync(TableClient.CreateQueryFilter($"PartitionKey eq {tenantId}"), cancellationToken);

        public Task<int> DeleteOwnMonthsEndedBeforeAsync(string tenantId, DateTime cutoffUtc, CancellationToken cancellationToken)
            => DeleteHistoryRowsAsync(TableClient.CreateQueryFilter(
                $"PartitionKey eq {tenantId} and RowKey lt {PeerBenchmarkMonths.FirstKeyEndingAtOrAfter(cutoffUtc)} and Kind eq {OwnKind}"),
                cancellationToken);

        public Task<int> DeleteMonthsEndedBeforeAsync(DateTime cutoffUtc, CancellationToken cancellationToken)
            => DeleteHistoryRowsAsync(TableClient.CreateQueryFilter($"RowKey lt {PeerBenchmarkMonths.FirstKeyEndingAtOrAfter(cutoffUtc)}"),
                cancellationToken);

        /// <summary>One by one: a row another cleanup removed meanwhile counts as deleted, never as a failure.</summary>
        private async Task<int> DeleteHistoryRowsAsync(string filter, CancellationToken cancellationToken)
        {
            var deleted = 0;
            await foreach (var entity in _history.QueryAsync<TableEntity>(
                filter: filter, select: new[] { "PartitionKey", "RowKey" }, cancellationToken: cancellationToken))
            {
                await _history.DeleteEntityAsync(entity.PartitionKey, entity.RowKey, ETag.All, cancellationToken);
                deleted++;
            }
            return deleted;
        }

        private static TableEntity MonthRow(string tenantId, string month, string kind, PeerBenchmarkMonthPoint point)
            => new TableEntity(tenantId, $"{month}|{kind}|{point.Group}")
            {
                [KindColumn] = kind,
                [GroupColumn] = point.Group,
                [MonthEndColumn] = Utc(point.MonthEndUtc),
                [ComputedAtColumn] = Utc(point.ComputedAtUtc),
            };

        /// <summary>The other organizations' side; it carries nothing of the organization itself.</summary>
        private static TableEntity OthersRow(string tenantId, string month, PeerBenchmarkMonthPoint point)
        {
            var row = MonthRow(tenantId, month, OthersKind, point);
            row[OtherOrganizationsColumn] = point.OtherOrganizations;
            foreach (var (name, metric) in Figures(point))
            {
                if (metric == null) continue;
                row[name + "Typical"] = metric.Typical;
                row[name + "P25"] = metric.P25;
                row[name + "P75"] = metric.P75;
            }
            return row;
        }

        /// <summary>The organization's own side; the retention prune deletes exactly these rows.</summary>
        private static TableEntity OwnRow(string tenantId, string month, PeerBenchmarkMonthPoint point)
        {
            var row = MonthRow(tenantId, month, OwnKind, point);
            row[ViewOnlyColumn] = point.ViewOnly;
            row["Succeeded"] = point.OwnSucceeded ?? 0;
            row["Failed"] = point.OwnFailed ?? 0;
            foreach (var (name, metric) in Figures(point))
            {
                if (metric?.Own is double own)
                    row[name + "Own"] = own;
                if (metric?.BetterThanPct is double position)
                    row[name + "BetterThanPct"] = position;
            }
            return row;
        }

        private static PeerBenchmarkMonthPoint ReadOthers(string tenantId, TableEntity entity) => new()
        {
            TenantId = tenantId,
            Group = entity.GetString(GroupColumn) ?? string.Empty,
            MonthEndUtc = entity.GetDateTimeOffset(MonthEndColumn)?.UtcDateTime
                ?? throw new InvalidOperationException($"Peer benchmark month {entity.PartitionKey}/{entity.RowKey} has no {MonthEndColumn}."),
            ComputedAtUtc = entity.GetDateTimeOffset(ComputedAtColumn)?.UtcDateTime ?? DateTime.MinValue,
            OtherOrganizations = entity.GetInt32(OtherOrganizationsColumn) ?? 0,
            Duration = ReadQuantiles(entity, "Duration")
                ?? throw new InvalidOperationException($"Peer benchmark month {entity.PartitionKey}/{entity.RowKey} has no duration."),
            SuccessRate = ReadQuantiles(entity, "SuccessRate")
                ?? throw new InvalidOperationException($"Peer benchmark month {entity.PartitionKey}/{entity.RowKey} has no success rate."),
            FirstTimeRight = ReadQuantiles(entity, "FirstTimeRight"),
        };

        private static PeerBenchmarkTrendMetric? ReadQuantiles(TableEntity entity, string name)
        {
            if (entity.GetDouble(name + "Typical") is not double typical) return null;
            return new PeerBenchmarkTrendMetric
            {
                Typical = typical,
                P25 = entity.GetDouble(name + "P25")
                    ?? throw new InvalidOperationException($"Peer benchmark month {entity.PartitionKey}/{entity.RowKey} has no {name}P25."),
                P75 = entity.GetDouble(name + "P75")
                    ?? throw new InvalidOperationException($"Peer benchmark month {entity.PartitionKey}/{entity.RowKey} has no {name}P75."),
            };
        }

        private static void ApplyOwn(PeerBenchmarkMonthPoint point, TableEntity entity)
        {
            point.ViewOnly = entity.GetBoolean(ViewOnlyColumn) ?? false;
            point.OwnSucceeded = entity.GetInt32("Succeeded") ?? 0;
            point.OwnFailed = entity.GetInt32("Failed") ?? 0;
            foreach (var (name, metric) in Figures(point))
            {
                if (metric == null) continue;
                metric.Own = entity.GetDouble(name + "Own");
                metric.BetterThanPct = entity.GetDouble(name + "BetterThanPct");
            }
        }

        private static IEnumerable<(string Name, PeerBenchmarkTrendMetric? Metric)> Figures(PeerBenchmarkMonthPoint point)
        {
            yield return ("Duration", point.Duration);
            yield return ("SuccessRate", point.SuccessRate);
            yield return ("FirstTimeRight", point.FirstTimeRight);
        }

        /// <summary>"{month}|{kind}|{group}" → "{month}|{group}": the own and the others row of a point share it.</summary>
        private static string MonthAndGroup(string rowKey)
        {
            var parts = rowKey.Split('|');
            return parts.Length == 3 ? parts[0] + "|" + parts[2] : rowKey;
        }

        private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

        /// <summary>
        /// Writes <paramref name="rows"/> and deletes every other row of the partition in one transaction,
        /// so a reader sees either the old or the new figures. A partition holds at most one row per group
        /// plus the tenant row, far below the 100 actions of a transaction.
        /// </summary>
        private static async Task ReplacePartitionAsync(TableClient table, string tenantId, List<TableEntity> rows, CancellationToken cancellationToken)
        {
            var keep = new HashSet<string>(rows.Select(r => r.RowKey), StringComparer.Ordinal);
            var actions = rows.Select(r => new TableTransactionAction(TableTransactionActionType.UpsertReplace, r)).ToList();
            await foreach (var existing in table.QueryAsync<TableEntity>(
                filter: TableClient.CreateQueryFilter($"PartitionKey eq {tenantId}"),
                select: new[] { "PartitionKey", "RowKey" }, cancellationToken: cancellationToken))
            {
                if (!keep.Contains(existing.RowKey))
                    actions.Add(new TableTransactionAction(TableTransactionActionType.Delete, existing));
            }
            if (actions.Count > 0)
                await table.SubmitTransactionAsync(actions, cancellationToken);
        }

        /// <summary>
        /// The row of the figures that belong to no group. <paramref name="viewOnly"/> is the marker that keeps
        /// stats computed under view-only rules out of every other organization's comparison; it lives in this
        /// row, which each save writes in the same transaction as the group rows.
        /// </summary>
        private static TableEntity TenantRow(string tenantId, DateTime computedAtUtc, int virtualMachineEnrollments, bool viewOnly)
            => new TableEntity(tenantId, TenantRowKey)
            {
                ["ComputedAt"] = DateTime.SpecifyKind(computedAtUtc, DateTimeKind.Utc),
                ["VirtualMachineEnrollments"] = virtualMachineEnrollments,
                [ViewOnlyColumn] = viewOnly,
            };

        private static TableEntity JsonRow<T>(string tenantId, string group, T value, string? kind)
        {
            var entity = new TableEntity(tenantId, group);
            foreach (var column in TableStorageChunking.ChunkProperty(JsonColumn, JsonSerializer.Serialize(value)))
                entity[column.Key] = column.Value;
            if (kind != null)
                entity[KindColumn] = kind;
            return entity;
        }

        private static T ReadJson<T>(TableEntity entity)
        {
            var json = TableStorageChunking.ReassembleProperty(entity, JsonColumn)
                ?? throw new InvalidOperationException($"Peer benchmark row {entity.PartitionKey}/{entity.RowKey} has no {JsonColumn}.");
            return JsonSerializer.Deserialize<T>(json)
                ?? throw new InvalidOperationException($"Peer benchmark row {entity.PartitionKey}/{entity.RowKey} holds no value.");
        }
    }
}
