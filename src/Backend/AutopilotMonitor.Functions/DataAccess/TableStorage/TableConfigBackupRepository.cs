using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.DataAccess.TableStorage
{
    /// <summary>
    /// Table-storage backend for <see cref="IConfigBackupRepository"/>.
    /// Fail-loud — callers decide whether a snapshot failure is soft (legacy save hook)
    /// or hard (transactional patch/revert, which must not write without a backup).
    /// </summary>
    public sealed class TableConfigBackupRepository : IConfigBackupRepository
    {
        private readonly TableClient _tableClient;

        public TableConfigBackupRepository(
            TableStorageService storage)
        {
            _tableClient = storage.GetTableClient(Constants.TableNames.ConfigurationBackups);
        }

        public Task UpsertAsync(ConfigBackupEntry entry, CancellationToken ct = default)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            if (string.IsNullOrEmpty(entry.PartitionKey)) throw new ArgumentException("PartitionKey required", nameof(entry));
            if (string.IsNullOrEmpty(entry.RowKey)) throw new ArgumentException("RowKey required", nameof(entry));
            return _tableClient.UpsertEntityAsync(Store(entry), TableUpdateMode.Replace, ct);
        }

        public async Task<List<ConfigBackupEntry>> ListByPartitionAsync(
            string partitionKey, int max = 25, CancellationToken ct = default)
        {
            if (max < 1) throw new ArgumentOutOfRangeException(nameof(max));

            var results = new List<ConfigBackupEntry>();
            var filter = $"PartitionKey eq '{Escape(partitionKey)}'";
            await foreach (var e in _tableClient.QueryAsync<TableEntity>(filter, cancellationToken: ct))
            {
                // Reverse-ticks RowKey → Azure's RowKey-ascending order IS newest-first.
                results.Add(Map(e));
                if (results.Count >= max) break;
            }
            return results;
        }

        public async Task<ConfigBackupEntry?> TryGetAsync(
            string partitionKey, string backupId, CancellationToken ct = default)
        {
            try
            {
                var response = await _tableClient.GetEntityAsync<TableEntity>(partitionKey, backupId, cancellationToken: ct);
                return Map(response.Value);
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return null;
            }
        }

        public async Task<int> PruneAsync(string partitionKey, int keep, CancellationToken ct = default)
        {
            if (keep < 1) throw new ArgumentOutOfRangeException(nameof(keep));

            var filter = $"PartitionKey eq '{Escape(partitionKey)}'";
            var seen = 0;
            var deleted = 0;
            await foreach (var entity in _tableClient.QueryAsync<TableEntity>(
                filter, select: new[] { "PartitionKey", "RowKey" }, cancellationToken: ct))
            {
                seen++;
                if (seen <= keep) continue;
                if (await DeleteAsync(entity, ct)) deleted++;
            }
            return deleted;
        }

        public async Task<int> PruneAllAsync(int keep, DateTime cutoffUtc, CancellationToken ct = default)
        {
            if (keep < 1) throw new ArgumentOutOfRangeException(nameof(keep));

            // Reverse-ticks RowKey: a snapshot older than the cutoff has the larger key. The scan
            // returns each partition in one run, newest first.
            var cutoffKey = RowKeyCodec.InvertedTicks(cutoffUtc);
            string? partition = null;
            var seen = 0;
            var deleted = 0;
            await foreach (var entity in _tableClient.QueryAsync<TableEntity>(
                (string?)null, select: new[] { "PartitionKey", "RowKey" }, cancellationToken: ct))
            {
                if (entity.PartitionKey != partition)
                {
                    partition = entity.PartitionKey;
                    seen = 0;
                }
                seen++;
                if (seen <= keep && string.CompareOrdinal(entity.RowKey, cutoffKey) <= 0) continue;
                if (await DeleteAsync(entity, ct)) deleted++;
            }
            return deleted;
        }

        /// <summary>False when a concurrent prune already removed the row.</summary>
        private async Task<bool> DeleteAsync(TableEntity entity, CancellationToken ct)
        {
            try
            {
                await _tableClient.DeleteEntityAsync(entity.PartitionKey, entity.RowKey, ETag.All, ct);
                return true;
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return false;
            }
        }

        /// <summary>
        /// Reverse-ticks + short guid: newest sorts first, concurrent writers within the
        /// same tick cannot collide. The value is the public backupId.
        /// </summary>
        public static string BuildRowKey(DateTime utcNow)
            => $"{RowKeyCodec.InvertedTicks(utcNow)}_{Guid.NewGuid():N}"[..28];

        private static string Escape(string s) => s.Replace("'", "''");

        private static TableEntity Store(ConfigBackupEntry e) => new(e.PartitionKey, e.RowKey)
        {
            ["TenantId"] = e.TenantId,
            ["EntityJson"] = e.EntityJson,
            ["ChangedBy"] = e.ChangedBy,
            ["Source"] = e.Source,
            ["Reason"] = e.Reason,
            ["DiffJson"] = e.DiffJson,
            ["BackupTakenAt"] = e.BackupTakenAt,
        };

        private static ConfigBackupEntry Map(TableEntity e) => new()
        {
            PartitionKey = e.PartitionKey,
            RowKey = e.RowKey,
            TenantId = e.GetString("TenantId") ?? string.Empty,
            EntityJson = e.GetString("EntityJson") ?? string.Empty,
            ChangedBy = e.GetString("ChangedBy") ?? "system",
            Source = e.GetString("Source") ?? "unknown",
            Reason = e.GetString("Reason"),
            DiffJson = e.GetString("DiffJson"),
            BackupTakenAt = e.GetDateTime("BackupTakenAt") ?? default,
        };
    }
}
