using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Shared.Models.Deletion;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.Services.SessionCopy
{
    /// <summary>
    /// The SoftwareInventory rows behind a session's software keys in its tenant: the counters the session raised. The
    /// copy reads them to raise the target's counters with the source's display data, the export ships them so a
    /// local import can do the same.
    /// </summary>
    internal static class SoftwareInventoryRows
    {
        private const int ReadParallelism = 16;

        /// <summary>The row of every key by its row key; a key without a row is left out.</summary>
        public static async Task<Dictionary<string, TableEntity>> ReadAsync(
            ISessionCopyStore store, string tenantId, IEnumerable<DeletionDecrementKey> keys, CancellationToken ct)
        {
            var byRowKey = new Dictionary<string, DeletionDecrementKey>(StringComparer.Ordinal);
            foreach (var key in keys)
            {
                byRowKey.TryAdd(TableStorageService.BuildSoftwareInventoryRowKey(
                    key.Vendor ?? string.Empty, key.Name ?? string.Empty, key.Version ?? string.Empty), key);
            }

            var found = await BoundedFanOut.RunAsync(byRowKey.Keys, ReadParallelism, async (rowKey, token) =>
            {
                var key = byRowKey[rowKey];
                var row = await store.GetSoftwareInventoryRowAsync(
                    tenantId, key.Vendor ?? string.Empty, key.Name ?? string.Empty, key.Version ?? string.Empty, token).ConfigureAwait(false);
                return row == null
                    ? new List<KeyValuePair<string, TableEntity>>()
                    : new List<KeyValuePair<string, TableEntity>> { new(rowKey, row) };
            }, ct).ConfigureAwait(false);
            return found.ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
        }
    }
}
