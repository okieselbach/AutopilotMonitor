using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Functions.Services.PrincipalRename;
using AutopilotMonitor.Functions.Tests.Storage;
using Azure;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.Tests.PrincipalRename;

/// <summary>
/// One rename store per test: the in-memory double, or the real store on emulator tables of its own
/// (<see cref="AzuriteTables"/>), behind an <see cref="InterceptingRenameStore"/>. Seeding, revoking and changing rows go
/// to the store underneath, unconditionally, the way an admin's write lands between the code's read and its write.
/// </summary>
internal sealed class RenameStoreFixture : IAsyncDisposable
{
    private readonly IPrincipalRenameStore _inner;
    private readonly InMemoryRenameStore? _memory;
    private readonly AzuriteTables? _tables;

    private RenameStoreFixture(IPrincipalRenameStore inner, InMemoryRenameStore? memory, AzuriteTables? tables)
    {
        Store = new InterceptingRenameStore(inner);
        _inner = inner;
        _memory = memory;
        _tables = tables;
    }

    public InterceptingRenameStore Store { get; }

    public static async Task<RenameStoreFixture> CreateAsync(string kind)
    {
        if (kind == Azurite.Memory)
        {
            var memory = new InMemoryRenameStore();
            return new RenameStoreFixture(memory, memory, null);
        }

        var tables = await AzuriteTables.CreateAsync(Enum.GetNames<RenameTable>());
        return new RenameStoreFixture(new TablePrincipalRenameStore(table => tables[table.ToString()]), null, tables);
    }

    public async Task SeedAsync(RenameTable table, TableEntity row)
    {
        if (_memory != null)
            _memory.Seed(table, row);
        else
            await _tables![table.ToString()].UpsertEntityAsync(row, TableUpdateMode.Replace);
    }

    /// <summary>An admin deletes the row (a revoke).</summary>
    public async Task RemoveAsync(RenameTable table, string partitionKey, string rowKey)
    {
        if (_memory != null)
            _memory.Remove(table, partitionKey, rowKey);
        else
            await _tables![table.ToString()].DeleteEntityAsync(partitionKey, rowKey, ETag.All);
    }

    /// <summary>An admin edits one column of the row; its ETag changes.</summary>
    public async Task ChangeAsync(RenameTable table, string partitionKey, string rowKey, string column, object value)
    {
        if (_memory != null)
        {
            _memory.Change(table, partitionKey, rowKey, column, value);
            return;
        }
        var patch = new TableEntity(partitionKey, rowKey) { [column] = value };
        await _tables![table.ToString()].UpdateEntityAsync(patch, ETag.All, TableUpdateMode.Merge);
    }

    /// <summary>
    /// Records, as the account's own sign-in would, that it holds the row in the version stored now (D-458); like a seed,
    /// past the intercepting store.
    /// </summary>
    public async Task HoldAsync(RenameTable table, string partitionKey, string rowKey, string tenantId, string objectId)
    {
        var row = await _inner.GetAsync(table, partitionKey, rowKey)
            ?? throw new InvalidOperationException($"No {table} row {partitionKey}/{rowKey} to hold.");
        await _inner.RecordEvidenceAsync(RenameEvidence.For(tenantId, objectId, table, row, DateTimeOffset.UtcNow));
    }

    /// <summary>Whether the account holds evidence for exactly the version of the row stored now.</summary>
    public async Task<bool> IsHeldAsync(RenameTable table, string partitionKey, string rowKey, string tenantId, string objectId)
    {
        var row = await _inner.GetAsync(table, partitionKey, rowKey);
        var evidence = (await _inner.FindEvidenceAsync(tenantId, objectId)).ToDictionary(e => e.RowKey, StringComparer.Ordinal);
        return row != null && RenameEvidence.Proves(evidence, tenantId, objectId, table, row, recordedSinceUtc: null);
    }

    /// <summary>Every evidence row, read past the intercepting store.</summary>
    public Task<IReadOnlyList<TableEntity>> EvidenceAsync() => _inner.GetPartitionAsync(RenameTable.IdentityBindings, RenameEvidence.Partition);

    public Task<TableEntity?> GetAsync(RenameTable table, string partitionKey, string rowKey)
        => Store.GetAsync(table, partitionKey, rowKey);

    public async ValueTask DisposeAsync()
    {
        if (_tables != null)
            await _tables.DisposeAsync();
    }
}
