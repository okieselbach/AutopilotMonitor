using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Shared.Models.Deletion;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.Services.SessionCopy
{
    /// <summary>
    /// The storage a session copy writes through. Production implementation: the <c>TableStorageService</c> partial
    /// <c>TableStorageService.SessionCopy.cs</c>; tests wrap it to inject a failure.
    /// </summary>
    public interface ISessionCopyStore
    {
        Task<TableEntity?> GetEntityOrNullAsync(string tableName, string partitionKey, string rowKey, CancellationToken cancellationToken = default);

        /// <summary>The software inventory row of one key in a tenant, or null.</summary>
        Task<TableEntity?> GetSoftwareInventoryRowAsync(string tenantId, string vendor, string name, string version, CancellationToken ct = default);

        /// <summary>Inserts one row; an existing row fails with 409 and is left as it is.</summary>
        Task InsertEntityAsync(string tableName, TableEntity entity, CancellationToken ct = default);

        /// <summary>
        /// Inserts rows in entity-group transactions per partition. <paramref name="beforeBatch"/> sees every batch
        /// before it is sent, so a caller can remove whatever a failed or unanswered batch may have written. Throws on
        /// the first failed batch; an existing row fails its batch.
        /// </summary>
        Task InsertEntitiesAsync(string tableName, IReadOnlyList<TableEntity> entities, Action<IReadOnlyList<TableEntity>> beforeBatch, CancellationToken ct = default);

        Task IncrementSoftwareInventoryEntryAsync(string tenantId, SoftwareInventoryItem item, string sessionId, CancellationToken ct = default);

        Task DecrementSoftwareInventoryEntryAsync(string tenantId, string normalizedVendor, string normalizedName, string normalizedVersion, CancellationToken ct = default);

        Task<DeletionBatchResult> DeleteByExactKeysInBatchesAsync(string tableName, IReadOnlyList<(string Pk, string Rk)> keys, CancellationToken cancellationToken = default);
    }
}
