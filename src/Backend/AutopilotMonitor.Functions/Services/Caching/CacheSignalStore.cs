using System.Globalization;
using AutopilotMonitor.Shared;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.Services.Caching;

/// <summary>A signal as it is stored: the change, when it was written and by which process.</summary>
public sealed record StoredCacheSignal(string RowKey, DateTime RaisedUtc, CacheSignal Signal, string Origin, string Role);

/// <summary>Storage of the change signals (<see cref="ICacheSignals"/>, <see cref="CacheSignalListener"/>).</summary>
public interface ICacheSignalStore
{
    /// <summary>Writes one row per signal, all in one storage call per 100 rows. Storage errors propagate.</summary>
    Task AddAsync(IReadOnlyCollection<CacheSignal> signals, string origin, string role, CancellationToken cancellationToken);

    /// <summary>Every signal written at or after <paramref name="sinceUtc"/>, by the writer's clock. Storage errors propagate.</summary>
    Task<IReadOnlyList<StoredCacheSignal>> ReadSinceAsync(DateTime sinceUtc, CancellationToken cancellationToken);

    /// <summary>Deletes the signals written before <paramref name="cutoffUtc"/> and returns their number.</summary>
    Task<int> DeleteOlderThanAsync(DateTime cutoffUtc, CancellationToken cancellationToken = default);
}

/// <summary>
/// Table-storage implementation of <see cref="ICacheSignalStore"/>. All rows share one partition and
/// their row key starts with the zero-padded UTC ticks of the write, so "everything since" is a range
/// read that touches only the new rows, and a batch of signals is one transaction.
/// </summary>
public sealed class CacheSignalStore : ICacheSignalStore
{
    internal const string Partition = "s";

    /// <summary>
    /// How long a row is kept before the maintenance run deletes it. A row has done its work once
    /// every process has polled past it (<see cref="CacheSignalListener.PollInterval"/> plus
    /// <see cref="CacheSignalListener.ClockOverlap"/>); the rest of the day is for looking at what
    /// was signalled.
    /// </summary>
    internal static readonly TimeSpan RowLifetime = TimeSpan.FromDays(1);

    // Azure Tables accepts at most 100 actions in one transaction.
    private const int TransactionLimit = 100;

    // DateTime.MaxValue.Ticks has 19 digits: padded to that width, ordinal order is time order.
    private const string TicksFormat = "D19";
    private const int TicksLength = 19;

    private static readonly string[] SignalColumns = { "PartitionKey", "RowKey", "Area", "Scope", "Origin", "Role" };
    private static readonly string[] KeyColumns = { "PartitionKey", "RowKey" };

    private readonly TableStorageService _storage;
    private readonly TableClient _table;

    /// <summary>The clock of the row key. A property, so a test writes rows of a chosen time.</summary>
    internal Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;

    public CacheSignalStore(TableStorageService storage)
    {
        _storage = storage;
        _table = storage.GetTableClient(Constants.TableNames.CacheSignals);
    }

    public async Task AddAsync(IReadOnlyCollection<CacheSignal> signals, string origin, string role, CancellationToken cancellationToken)
    {
        var ticks = UtcNow().Ticks.ToString(TicksFormat, CultureInfo.InvariantCulture);
        var rows = signals
            .Select(signal => new TableEntity(Partition, $"{ticks}-{Guid.NewGuid():N}")
            {
                ["Area"] = signal.Area,
                ["Scope"] = signal.Scope,
                ["Origin"] = origin,
                ["Role"] = role,
            })
            .ToList();

        if (rows.Count == 1)
        {
            await _table.AddEntityAsync(rows[0], cancellationToken).ConfigureAwait(false);
            return;
        }

        foreach (var chunk in rows.Chunk(TransactionLimit))
        {
            await _table.SubmitTransactionAsync(
                chunk.Select(row => new TableTransactionAction(TableTransactionActionType.Add, row)),
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<StoredCacheSignal>> ReadSinceAsync(DateTime sinceUtc, CancellationToken cancellationToken)
    {
        var result = new List<StoredCacheSignal>();
        var rows = _table.QueryAsync<TableEntity>(
            filter: $"PartitionKey eq '{Partition}' and RowKey ge '{KeyPrefix(sinceUtc)}'",
            select: SignalColumns,
            cancellationToken: cancellationToken);

        await foreach (var row in rows.ConfigureAwait(false))
        {
            // A row this build cannot read (no time in its key, no area) is not a signal for it.
            if (TryReadRaisedUtc(row.RowKey) is not { } raisedUtc || row.GetString("Area") is not { Length: > 0 } area)
                continue;

            result.Add(new StoredCacheSignal(
                row.RowKey,
                raisedUtc,
                new CacheSignal(area, row.GetString("Scope") ?? CacheSignalScope.All),
                row.GetString("Origin") ?? string.Empty,
                row.GetString("Role") ?? string.Empty));
        }

        return result;
    }

    public async Task<int> DeleteOlderThanAsync(DateTime cutoffUtc, CancellationToken cancellationToken = default)
    {
        var keys = new List<(string Pk, string Rk)>();
        var rows = _table.QueryAsync<TableEntity>(
            filter: $"PartitionKey eq '{Partition}' and RowKey lt '{KeyPrefix(cutoffUtc)}'",
            select: KeyColumns,
            cancellationToken: cancellationToken);

        await foreach (var row in rows.ConfigureAwait(false))
            keys.Add((row.PartitionKey, row.RowKey));

        var deleted = await _storage
            .DeleteByExactKeysInBatchesAsync(Constants.TableNames.CacheSignals, keys, cancellationToken)
            .ConfigureAwait(false);
        return deleted.DeletedNow;
    }

    /// <summary>The row-key prefix of a point in time; every key written at or after it sorts at or after this.</summary>
    internal static string KeyPrefix(DateTime utc) => utc.Ticks.ToString(TicksFormat, CultureInfo.InvariantCulture);

    private static DateTime? TryReadRaisedUtc(string rowKey)
    {
        if (rowKey.Length < TicksLength
            || !long.TryParse(rowKey.AsSpan(0, TicksLength), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks > DateTime.MaxValue.Ticks)
        {
            return null;
        }

        return new DateTime(ticks, DateTimeKind.Utc);
    }
}
