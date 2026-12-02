using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.PrincipalRename;
using Azure;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.Tests.PrincipalRename;

/// <summary>
/// Table Storage semantics in memory: ETags and the server Timestamp change on every write, conditional deletes, merges
/// and moves answer 404/412 as <see cref="RowWriteResult"/>, an insert onto a taken key answers 409, a move is all or
/// nothing, a null column is never written, and a write that succeeded hands the stored version back on its row. The
/// storage-semantics contract tests hold it to the behaviour of the real store on Azurite.
/// </summary>
internal sealed class InMemoryRenameStore : IPrincipalRenameStore
{
    private static readonly HashSet<string> SystemKeys = new(StringComparer.Ordinal)
    {
        "PartitionKey", "RowKey", "Timestamp", "odata.etag",
    };

    // Where a row keeps its server Timestamp next to its columns; never a column of the row.
    private const string TimestampKey = "~timestamp";

    /// <summary>The server clock that stamps every write, like the real service; tests read stamps back from the store.</summary>
    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    private readonly Dictionary<(RenameTable Table, string Pk, string Rk), Dictionary<string, object>> _rows = new();
    private readonly object _gate = new();
    private long _version;

    /// <summary>Puts a row in place unconditionally, with a new ETag (an upsert that replaces).</summary>
    public void Seed(RenameTable table, TableEntity row)
    {
        lock (_gate)
            _rows[(table, row.PartitionKey, row.RowKey)] = Columns(row, NextETag());
    }

    /// <summary>Deletes a row unconditionally, as an admin's revoke would.</summary>
    public void Remove(RenameTable table, string partitionKey, string rowKey)
    {
        lock (_gate)
            _rows.Remove((table, partitionKey, rowKey));
    }

    /// <summary>Sets one column unconditionally, as an admin's edit would; the row gets a new ETag.</summary>
    public void Change(RenameTable table, string partitionKey, string rowKey, string column, object value)
    {
        lock (_gate)
        {
            if (!_rows.TryGetValue((table, partitionKey, rowKey), out var row))
                return;
            row[column] = value;
            row["odata.etag"] = NextETag();
            row[TimestampKey] = Clock();
        }
    }

    public Task<IReadOnlyList<TableEntity>> FindBindingAnchorsAsync(string tenantId, string objectId)
        => Task.FromResult(Where(RenameTable.IdentityBindings, (pk, row) =>
            pk == AdminIdentityBindingEntity.Partition
            && Text(row, "TenantId") == Normalize(tenantId)
            && Text(row, "ObjectId") == Normalize(objectId)));

    public Task<IReadOnlyList<TableEntity>> FindMemberAnchorsAsync(string tenantId, string objectId)
        => Task.FromResult(Where(RenameTable.TenantAdmins, (pk, row) =>
            pk == Normalize(tenantId) && Text(row, "ObjectId") == Normalize(objectId)));

    public Task<IReadOnlyList<TableEntity>> FindEvidenceAsync(string tenantId, string objectId)
    {
        var prefix = RenameEvidence.Prefix(tenantId, objectId);
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<TableEntity>>(_rows
                .Where(kv => kv.Key.Table == RenameTable.IdentityBindings && kv.Key.Pk == RenameEvidence.Partition
                             && kv.Key.Rk.StartsWith(prefix, StringComparison.Ordinal))
                .Select(kv => Clone(kv.Key.Pk, kv.Key.Rk, kv.Value))
                .ToList());
        }
    }

    public Task RecordEvidenceAsync(TableEntity evidence)
    {
        if (evidence.PartitionKey != RenameEvidence.Partition)
            throw new ArgumentException("Not an evidence row.", nameof(evidence));
        Seed(RenameTable.IdentityBindings, evidence);
        return Task.CompletedTask;
    }

    public Task<TableEntity?> GetAsync(RenameTable table, string partitionKey, string rowKey)
    {
        lock (_gate)
            return Task.FromResult(_rows.TryGetValue((table, partitionKey, rowKey), out var row) ? Clone(partitionKey, rowKey, row) : null);
    }

    public Task<IReadOnlyList<TableEntity>> GetPartitionAsync(RenameTable table, string partitionKey)
        => Task.FromResult(Where(table, (pk, _) => pk == partitionKey));

    public Task<RowWriteResult> InsertAsync(RenameTable table, TableEntity row)
    {
        lock (_gate)
        {
            var key = (table, row.PartitionKey, row.RowKey);
            if (_rows.ContainsKey(key))
                return Task.FromResult(RowWriteResult.Exists);
            _rows[key] = Columns(row, Stored(row, NextETag()));
            return Task.FromResult(RowWriteResult.Done);
        }
    }

    public Task<RowWriteResult> DeleteAsync(RenameTable table, TableEntity row)
    {
        RequireETag(row);
        lock (_gate)
        {
            var key = (table, row.PartitionKey, row.RowKey);
            var check = Check(key, row.ETag);
            if (check == RowWriteResult.Done)
                _rows.Remove(key);
            return Task.FromResult(check);
        }
    }

    public Task<RowWriteResult> MergeAsync(RenameTable table, TableEntity row)
    {
        RequireETag(row);
        lock (_gate)
        {
            var key = (table, row.PartitionKey, row.RowKey);
            var check = Check(key, row.ETag);
            if (check != RowWriteResult.Done)
                return Task.FromResult(check);
            var stored = _rows[key];
            foreach (var column in row.Where(kv => !SystemKeys.Contains(kv.Key) && kv.Value != null))
                stored[column.Key] = column.Value;
            stored["odata.etag"] = Stored(row, NextETag());
            stored[TimestampKey] = Clock();
            return Task.FromResult(RowWriteResult.Done);
        }
    }

    public Task<RowWriteResult> MoveWithinPartitionAsync(RenameTable table, TableEntity source, TableEntity target)
    {
        RequireETag(source);
        if (!string.Equals(source.PartitionKey, target.PartitionKey, StringComparison.Ordinal))
            throw new ArgumentException("A transaction cannot span partitions.", nameof(target));
        lock (_gate)
        {
            var sourceKey = (table, source.PartitionKey, source.RowKey);
            var check = Check(sourceKey, source.ETag);
            if (check != RowWriteResult.Done)
                return Task.FromResult(check);
            var targetKey = (table, target.PartitionKey, target.RowKey);
            if (_rows.ContainsKey(targetKey))
                return Task.FromResult(RowWriteResult.Exists);
            _rows.Remove(sourceKey);
            _rows[targetKey] = Columns(target, Stored(target, NextETag()));
            return Task.FromResult(RowWriteResult.Done);
        }
    }

    private RowWriteResult Check((RenameTable, string, string) key, ETag ifMatch)
    {
        if (!_rows.TryGetValue(key, out var stored))
            return RowWriteResult.Gone;
        return Equals(stored["odata.etag"], ifMatch.ToString()) ? RowWriteResult.Done : RowWriteResult.Changed;
    }

    private IReadOnlyList<TableEntity> Where(RenameTable table, Func<string, Dictionary<string, object>, bool> match)
    {
        lock (_gate)
        {
            return _rows
                .Where(kv => kv.Key.Table == table && match(kv.Key.Pk, kv.Value))
                .Select(kv => Clone(kv.Key.Pk, kv.Key.Rk, kv.Value))
                .ToList();
        }
    }

    private Dictionary<string, object> Columns(TableEntity row, string etag)
    {
        var columns = row.Where(kv => !SystemKeys.Contains(kv.Key) && kv.Value != null)
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        columns["odata.etag"] = etag;
        columns[TimestampKey] = Clock();
        return columns;
    }

    private static TableEntity Clone(string partitionKey, string rowKey, Dictionary<string, object> columns)
    {
        var entity = new TableEntity(partitionKey, rowKey);
        foreach (var column in columns.Where(kv => kv.Key != "odata.etag" && kv.Key != TimestampKey))
            entity[column.Key] = column.Value;
        entity.ETag = new ETag((string)columns["odata.etag"]);
        entity.Timestamp = (DateTimeOffset)columns[TimestampKey];
        return entity;
    }

    private string NextETag() => $"W/\"{Interlocked.Increment(ref _version)}\"";

    // Like the real store: a write that succeeded hands the stored version back on the row it wrote.
    private static string Stored(TableEntity row, string etag)
    {
        row.ETag = new ETag(etag);
        return etag;
    }

    // Same guard as the real store: a default ETag would make the SDK write unconditionally.
    private static void RequireETag(TableEntity row)
    {
        if (row.ETag == default || row.ETag == ETag.All)
            throw new ArgumentException("A conditional write needs the ETag the row was read with.", nameof(row));
    }

    private static string? Text(Dictionary<string, object> row, string column)
        => row.TryGetValue(column, out var value) ? value as string : null;

    private static string Normalize(string value) => value.Trim().ToLowerInvariant();
}
