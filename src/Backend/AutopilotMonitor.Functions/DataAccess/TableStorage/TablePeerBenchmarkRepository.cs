using System.Text.Json;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.DataAccess.TableStorage
{
    /// <summary>
    /// Table Storage implementation of <see cref="IPeerBenchmarkRepository"/>. Both peer benchmark
    /// tables keep one partition per tenant: RK = group key with the group's figures as JSON, plus
    /// RK <see cref="TenantRowKey"/> for the figures that belong to no group. Every read throws on a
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

        public TablePeerBenchmarkRepository(TableStorageService storage)
        {
            _storage = storage;
            _stats = storage.GetTableClient(Constants.TableNames.PeerBenchmarkTenantStats);
            _results = storage.GetTableClient(Constants.TableNames.PeerBenchmarkResults);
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
