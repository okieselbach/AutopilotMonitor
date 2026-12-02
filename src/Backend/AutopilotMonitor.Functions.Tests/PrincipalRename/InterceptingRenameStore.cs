using AutopilotMonitor.Functions.Services.PrincipalRename;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.Tests.PrincipalRename;

/// <summary>One write about to reach the store, handed to <see cref="InterceptingRenameStore.BeforeWrite"/>.</summary>
internal sealed record StoreWrite(string Operation, RenameTable Table, string PartitionKey, string RowKey);

/// <summary>
/// Wraps a store (in memory or on Azurite) and runs <see cref="BeforeWrite"/> before every write, so a test can revoke
/// or change a row in exactly that window, or make the write fail like an instance that dies there. Reads pass through.
/// </summary>
internal sealed class InterceptingRenameStore : IPrincipalRenameStore
{
    private readonly IPrincipalRenameStore _inner;
    private readonly object _gate = new();

    public InterceptingRenameStore(IPrincipalRenameStore inner) => _inner = inner;

    /// <summary>Runs before each write; it may change the store underneath (a concurrent revoke) or throw (a crash).</summary>
    public Func<StoreWrite, Task>? BeforeWrite { get; set; }

    /// <summary>Runs before every read; a test pauses a run here to let another one act in between.</summary>
    public Func<Task>? BeforeRead { get; set; }

    /// <summary>Runs on the row a write wrote (the target of a move) once the store answered; a test can change what came back.</summary>
    public Action<TableEntity>? AfterWrite { get; set; }

    /// <summary>Every write attempted through this store, in order.</summary>
    public List<StoreWrite> Writes { get; } = new();

    public async Task<IReadOnlyList<TableEntity>> FindBindingAnchorsAsync(string tenantId, string objectId)
    {
        await BeforeReadAsync();
        return await _inner.FindBindingAnchorsAsync(tenantId, objectId);
    }

    public async Task<IReadOnlyList<TableEntity>> FindMemberAnchorsAsync(string tenantId, string objectId)
    {
        await BeforeReadAsync();
        return await _inner.FindMemberAnchorsAsync(tenantId, objectId);
    }

    public async Task<IReadOnlyList<TableEntity>> FindEvidenceAsync(string tenantId, string objectId)
    {
        await BeforeReadAsync();
        return await _inner.FindEvidenceAsync(tenantId, objectId);
    }

    public async Task RecordEvidenceAsync(TableEntity evidence)
    {
        await BeforeAsync("RecordEvidence", RenameTable.IdentityBindings, evidence);
        await _inner.RecordEvidenceAsync(evidence);
    }

    public async Task<TableEntity?> GetAsync(RenameTable table, string partitionKey, string rowKey)
    {
        await BeforeReadAsync();
        return await _inner.GetAsync(table, partitionKey, rowKey);
    }

    public async Task<IReadOnlyList<TableEntity>> GetPartitionAsync(RenameTable table, string partitionKey)
    {
        await BeforeReadAsync();
        return await _inner.GetPartitionAsync(table, partitionKey);
    }

    public async Task<RowWriteResult> InsertAsync(RenameTable table, TableEntity row)
    {
        await BeforeAsync("Insert", table, row);
        return After(row, await _inner.InsertAsync(table, row));
    }

    public async Task<RowWriteResult> DeleteAsync(RenameTable table, TableEntity row)
    {
        await BeforeAsync("Delete", table, row);
        return await _inner.DeleteAsync(table, row);
    }

    public async Task<RowWriteResult> MergeAsync(RenameTable table, TableEntity row)
    {
        await BeforeAsync("Merge", table, row);
        return After(row, await _inner.MergeAsync(table, row));
    }

    public async Task<RowWriteResult> MoveWithinPartitionAsync(RenameTable table, TableEntity source, TableEntity target)
    {
        await BeforeAsync("Move", table, source);
        return After(target, await _inner.MoveWithinPartitionAsync(table, source, target));
    }

    private Task BeforeReadAsync() => BeforeRead?.Invoke() ?? Task.CompletedTask;

    private RowWriteResult After(TableEntity written, RowWriteResult result)
    {
        if (result == RowWriteResult.Done)
            AfterWrite?.Invoke(written);
        return result;
    }

    private async Task BeforeAsync(string operation, RenameTable table, TableEntity row)
    {
        var write = new StoreWrite(operation, table, row.PartitionKey, row.RowKey);
        lock (_gate)
            Writes.Add(write);
        var hook = BeforeWrite;
        if (hook != null)
            await hook(write);
    }
}
