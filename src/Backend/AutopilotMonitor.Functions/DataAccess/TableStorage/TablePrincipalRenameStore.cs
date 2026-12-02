using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.PrincipalRename;
using AutopilotMonitor.Shared;
using Azure;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.DataAccess.TableStorage
{
    /// <summary>
    /// Table Storage implementation of <see cref="IPrincipalRenameStore"/>: whole rows as <see cref="TableEntity"/>, and
    /// the status codes the move protocol decides on (404, 409, 412) mapped to <see cref="RowWriteResult"/>. Every other
    /// failure propagates.
    /// </summary>
    public sealed class TablePrincipalRenameStore : IPrincipalRenameStore
    {
        private readonly Func<RenameTable, TableClient> _tables;

        public TablePrincipalRenameStore(TableStorageService storage)
            : this(table => storage.GetTableClient(TableName(table)))
        {
        }

        /// <summary>Test seam: the storage-semantics tests point the store at emulator tables of their own.</summary>
        internal TablePrincipalRenameStore(Func<RenameTable, TableClient> tables)
        {
            _tables = tables;
        }

        internal static string TableName(RenameTable table) => table switch
        {
            RenameTable.IdentityBindings => Constants.TableNames.AdminIdentityBindings,
            RenameTable.GlobalAdmins => Constants.TableNames.GlobalAdmins,
            RenameTable.McpUsers => Constants.TableNames.McpUsers,
            RenameTable.TenantAdmins => Constants.TableNames.TenantAdmins,
            RenameTable.DelegatedAdmins => Constants.TableNames.DelegatedAdmins,
            RenameTable.TenantGroupAssignments => Constants.TableNames.TenantGroupAssignments,
            _ =>throw new ArgumentOutOfRangeException(nameof(table), table, null),
        };

        public Task<IReadOnlyList<TableEntity>> FindBindingAnchorsAsync(string tenantId, string objectId)
            => QueryAsync(RenameTable.IdentityBindings, TableClient.CreateQueryFilter(
                $"PartitionKey eq {AdminIdentityBindingEntity.Partition} and TenantId eq {Normalize(tenantId)} and ObjectId eq {Normalize(objectId)}"));

        public Task<IReadOnlyList<TableEntity>> FindMemberAnchorsAsync(string tenantId, string objectId)
            => QueryAsync(RenameTable.TenantAdmins, TableClient.CreateQueryFilter(
                $"PartitionKey eq {Normalize(tenantId)} and ObjectId eq {Normalize(objectId)}"));

        public Task<IReadOnlyList<TableEntity>> FindEvidenceAsync(string tenantId, string objectId)
        {
            // A prefix as a key range: '}' is the character after the '|' that ends the prefix.
            var prefix = RenameEvidence.Prefix(tenantId, objectId);
            var end = prefix[..^1] + "}";
            return QueryAsync(RenameTable.IdentityBindings, TableClient.CreateQueryFilter(
                $"PartitionKey eq {RenameEvidence.Partition} and RowKey ge {prefix} and RowKey lt {end}"));
        }

        public async Task RecordEvidenceAsync(TableEntity evidence)
        {
            if (evidence.PartitionKey != RenameEvidence.Partition)
                throw new ArgumentException("Not an evidence row.", nameof(evidence));
            await _tables(RenameTable.IdentityBindings).UpsertEntityAsync(evidence, TableUpdateMode.Replace);
        }

        public async Task<TableEntity?> GetAsync(RenameTable table, string partitionKey, string rowKey)
        {
            var response = await _tables(table).GetEntityIfExistsAsync<TableEntity>(partitionKey, rowKey);
            return response.HasValue ? response.Value : null;
        }

        public Task<IReadOnlyList<TableEntity>> GetPartitionAsync(RenameTable table, string partitionKey)
            => QueryAsync(table, TableClient.CreateQueryFilter($"PartitionKey eq {partitionKey}"));

        public async Task<RowWriteResult> InsertAsync(RenameTable table, TableEntity row)
        {
            try
            {
                Stored(row, await _tables(table).AddEntityAsync(row));
                return RowWriteResult.Done;
            }
            catch (RequestFailedException ex) when (ex.Status == 409)
            {
                return RowWriteResult.Exists;
            }
        }

        public async Task<RowWriteResult> DeleteAsync(RenameTable table, TableEntity row)
        {
            var ifMatch = ReadETag(row);
            try
            {
                // The SDK reports a missing row as a 404 response rather than an exception.
                var response = await _tables(table).DeleteEntityAsync(row.PartitionKey, row.RowKey, ifMatch);
                return response.Status == 404 ? RowWriteResult.Gone : RowWriteResult.Done;
            }
            catch (RequestFailedException ex) when (ex.Status is 404 or 412)
            {
                return ex.Status == 404 ? RowWriteResult.Gone : RowWriteResult.Changed;
            }
        }

        public async Task<RowWriteResult> MergeAsync(RenameTable table, TableEntity row)
        {
            var ifMatch = ReadETag(row);
            try
            {
                Stored(row, await _tables(table).UpdateEntityAsync(row, ifMatch, TableUpdateMode.Merge));
                return RowWriteResult.Done;
            }
            catch (RequestFailedException ex) when (ex.Status is 404 or 412)
            {
                return ex.Status == 404 ? RowWriteResult.Gone : RowWriteResult.Changed;
            }
        }

        public async Task<RowWriteResult> MoveWithinPartitionAsync(RenameTable table, TableEntity source, TableEntity target)
        {
            var ifMatch = ReadETag(source);
            if (!string.Equals(source.PartitionKey, target.PartitionKey, StringComparison.Ordinal))
                throw new ArgumentException("A transaction cannot span partitions.", nameof(target));

            try
            {
                var responses = await _tables(table).SubmitTransactionAsync(new[]
                {
                    new TableTransactionAction(TableTransactionActionType.Delete, source, ifMatch),
                    new TableTransactionAction(TableTransactionActionType.Add, target),
                });
                Stored(target, responses.Value[1]);
                return RowWriteResult.Done;
            }
            // Each status can only come from one of the two actions: 404 and 412 from the conditional delete,
            // 409 from the insert. The transaction left both rows as they were.
            catch (RequestFailedException ex) when (ex.Status is 404 or 409 or 412)
            {
                return ex.Status switch
                {
                    404 => RowWriteResult.Gone,
                    409 => RowWriteResult.Exists,
                    _ => RowWriteResult.Changed,
                };
            }
        }

        private async Task<IReadOnlyList<TableEntity>> QueryAsync(RenameTable table, string filter)
        {
            var rows = new List<TableEntity>();
            await foreach (var row in _tables(table).QueryAsync<TableEntity>(filter))
                rows.Add(row);
            return rows;
        }

        // The version the service answered with becomes the row's ETag. Without one it is cleared: nobody may record
        // evidence for a version it does not know, and the write itself has landed.
        private static void Stored(TableEntity row, Response response)
        {
            if (response.Headers.ETag is { } etag)
                row.ETag = etag;
            else
                RenameRows.ForgetVersion(row);
        }

        // A default ETag would make the SDK delete or update unconditionally, and with it a revoke between read and
        // write would silently lose. Every conditional write therefore needs the ETag the row was read with.
        private static ETag ReadETag(TableEntity row)
        {
            if (row.ETag == default || row.ETag == ETag.All)
                throw new ArgumentException("A conditional write needs the ETag the row was read with.", nameof(row));
            return row.ETag;
        }

        private static string Normalize(string value) => value.Trim().ToLowerInvariant();
    }
}
