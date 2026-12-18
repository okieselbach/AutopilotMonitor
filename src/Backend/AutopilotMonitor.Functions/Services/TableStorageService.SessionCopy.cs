using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Data.Tables;
using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services.SessionCopy;
using AutopilotMonitor.Shared;

namespace AutopilotMonitor.Functions.Services
{
    /// <summary>
    /// Insert primitives of the session copy (<see cref="ISessionCopyStore"/>). Insert only: a copy never overwrites,
    /// so an existing row is a conflict the caller sees, not something replaced.
    /// </summary>
    public partial class TableStorageService : ISessionCopyStore
    {
        /// <summary>Batches in flight per table; a copy is one request, not a bulk load.</summary>
        private const int SessionCopyBatchParallelism = 8;

        public async Task<TableEntity?> GetSoftwareInventoryRowAsync(
            string tenantId, string vendor, string name, string version, CancellationToken ct = default)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));
            var rowKey = BuildSoftwareInventoryRowKey(vendor, name, version);
            if (string.IsNullOrWhiteSpace(rowKey) || rowKey == "::")
                return null;
            return await GetEntityOrNullAsync(Constants.TableNames.SoftwareInventory, tenantId, rowKey, ct).ConfigureAwait(false);
        }

        public async Task InsertEntityAsync(string tableName, TableEntity entity, CancellationToken ct = default)
        {
            if (entity == null) throw new ArgumentNullException(nameof(entity));
            await _tableServiceClient.GetTableClient(tableName).AddEntityAsync(entity, ct).ConfigureAwait(false);
        }

        public async Task InsertEntitiesAsync(
            string tableName, IReadOnlyList<TableEntity> entities, Action<IReadOnlyList<TableEntity>> beforeBatch,
            CancellationToken ct = default)
        {
            if (entities == null) throw new ArgumentNullException(nameof(entities));
            if (beforeBatch == null) throw new ArgumentNullException(nameof(beforeBatch));
            if (entities.Count == 0)
                return;

            var client = _tableServiceClient.GetTableClient(tableName);
            var batches = entities
                .GroupBy(e => e.PartitionKey, StringComparer.Ordinal)
                .SelectMany(g => TableTransactionBatcher.Split(g, TableTransactionActionType.Add))
                .ToList();

            // The first failure stops the batches not yet sent; the ones in flight finish or fail on their own. A
            // stopped batch ends canceled, so the awaited failure is always the batch that failed.
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var slots = new SemaphoreSlim(SessionCopyBatchParallelism);
            var gate = new object();
            await Task.WhenAll(batches.Select(async actions =>
            {
                await slots.WaitAsync(stop.Token).ConfigureAwait(false);
                try
                {
                    stop.Token.ThrowIfCancellationRequested();
                    lock (gate)
                        beforeBatch(actions.Select(a => (TableEntity)a.Entity).ToList());
                    await client.SubmitTransactionAsync(actions, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    stop.Cancel();
                    throw;
                }
                finally
                {
                    slots.Release();
                }
            })).ConfigureAwait(false);
        }
    }
}
