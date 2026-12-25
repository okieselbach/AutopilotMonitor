using System.Text.RegularExpressions;
using Azure;
using Azure.Data.Tables;
using Moq;

namespace AutopilotMonitor.Functions.Tests.Helpers;

/// <summary>
/// A table in memory behind the SDK client, with the semantics a compare-and-swap relies on: every
/// write gives the row a new ETag, a write against an old one is a 412, a select hands out the named
/// columns only. A query returns the rows of the partition its filter names and ignores the rest of
/// the filter; what depends on a filter is tested on the emulator.
/// </summary>
internal sealed class InMemoryTable
{
    private readonly SortedDictionary<string, TableEntity> _rows = new(StringComparer.Ordinal);
    private readonly Mock<TableClient> _client = new();
    private int _version;

    public InMemoryTable(params TableEntity[] rows)
    {
        foreach (var row in rows) Store(new TableEntity(row));

        _client.Setup(t => t.GetEntityAsync<TableEntity>(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string pk, string rk, IEnumerable<string>? select, CancellationToken _) =>
                Response.FromValue(Find(pk, rk, select) ?? throw new RequestFailedException(404, "ResourceNotFound"), Mock.Of<Response>()));
        _client.Setup(t => t.GetEntityIfExistsAsync<TableEntity>(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string pk, string rk, IEnumerable<string>? select, CancellationToken _) =>
            {
                var row = Find(pk, rk, select);
                var response = new Mock<NullableResponse<TableEntity>>();
                response.SetupGet(r => r.HasValue).Returns(row != null);
                response.SetupGet(r => r.Value).Returns(row);
                return response.Object;
            });
        _client.Setup(t => t.UpdateEntityAsync(
                It.IsAny<TableEntity>(), It.IsAny<ETag>(), It.IsAny<TableUpdateMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TableEntity update, ETag ifMatch, TableUpdateMode mode, CancellationToken _) =>
            {
                BeforeUpdate?.Invoke();
                Update(update, ifMatch, mode);
                return Mock.Of<Response>();
            });
        _client.Setup(t => t.QueryAsync<TableEntity>(
                It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .Returns((string filter, int? _, IEnumerable<string>? select, CancellationToken _) =>
            {
                var partition = Regex.Match(filter, "PartitionKey eq '([^']*)'").Groups[1].Value;
                Queries.Add(partition);
                var rows = _rows.Values.Where(r => r.PartitionKey == partition).Select(r => Copy(r, select)).ToList();
                return AsyncPageable<TableEntity>.FromPages(new[] { Page<TableEntity>.FromValues(rows, null, Mock.Of<Response>()) });
            });
    }

    public TableClient Client => _client.Object;

    /// <summary>The partition of every query, in call order.</summary>
    public List<string> Queries { get; } = new();

    /// <summary>Writes that went through, the rows the table started with not counted.</summary>
    public int Updates { get; private set; }

    /// <summary>Runs ahead of every update, where another writer may come first.</summary>
    public Action? BeforeUpdate { get; set; }

    public TableEntity this[string pk, string rk] => Find(pk, rk, null) ?? throw new KeyNotFoundException($"{pk}/{rk}");

    /// <summary>A write by someone else: merges <paramref name="update"/> whatever the ETag.</summary>
    public void MergeFromOutside(TableEntity update) => Merge(update);

    private TableEntity? Find(string pk, string rk, IEnumerable<string>? select)
        => _rows.TryGetValue(pk + "|" + rk, out var row) ? Copy(row, select) : null;

    private static TableEntity Copy(TableEntity row, IEnumerable<string>? select)
    {
        var copy = new TableEntity(row) { ETag = row.ETag };
        if (select?.ToHashSet(StringComparer.Ordinal) is { } columns)
        {
            foreach (var column in row.Keys.Except(new[] { "PartitionKey", "RowKey", "Timestamp", "odata.etag" }).Where(c => !columns.Contains(c)))
                copy.Remove(column);
        }
        return copy;
    }

    private void Update(TableEntity update, ETag ifMatch, TableUpdateMode mode)
    {
        if (!_rows.TryGetValue(update.PartitionKey + "|" + update.RowKey, out var current))
            throw new RequestFailedException(404, "ResourceNotFound");
        if (ifMatch != ETag.All && ifMatch != current.ETag)
            throw new RequestFailedException(412, "UpdateConditionNotSatisfied");
        Updates++;
        if (mode == TableUpdateMode.Replace) Store(new TableEntity(update));
        else Merge(update);
    }

    private void Merge(TableEntity update)
    {
        var merged = new TableEntity(_rows[update.PartitionKey + "|" + update.RowKey]);
        foreach (var (column, value) in update)
        {
            if (value != null && column != "odata.etag") merged[column] = value;
        }
        Store(merged);
    }

    // The service stores no null column and hands every date out as a DateTimeOffset.
    private void Store(TableEntity row)
    {
        foreach (var column in row.Keys.ToList())
        {
            if (row[column] == null) row.Remove(column);
            else if (row[column] is DateTime date) row[column] = new DateTimeOffset(DateTime.SpecifyKind(date, DateTimeKind.Utc));
        }
        row.ETag = new ETag($"\"{++_version}\"");
        _rows[row.PartitionKey + "|" + row.RowKey] = row;
    }
}
