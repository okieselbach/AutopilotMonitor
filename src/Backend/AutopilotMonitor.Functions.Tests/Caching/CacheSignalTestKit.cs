using AutopilotMonitor.Functions.Services.Caching;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Tests.Caching;

/// <summary>
/// Stands in for the signals of a process in the test of a class that raises them: records every
/// signal and how many batches were opened. A batch here collects nothing; what a batch does is
/// tested on the real <see cref="CacheSignals"/>.
/// </summary>
internal sealed class RecordingCacheSignals : ICacheSignals
{
    private readonly object _gate = new();
    private readonly List<CacheSignal> _raised = new();
    private int _batchesOpened;

    /// <summary>Runs when a signal is raised, before it is recorded: where a test notes the order of events.</summary>
    public Action<CacheSignal>? OnRaise { get; set; }

    public IReadOnlyList<CacheSignal> Raised
    {
        get { lock (_gate) return _raised.ToArray(); }
    }

    public int BatchesOpened => Volatile.Read(ref _batchesOpened);

    public Task RaiseAsync(string area, string scope)
    {
        var signal = new CacheSignal(area, scope);
        OnRaise?.Invoke(signal);
        lock (_gate) _raised.Add(signal);
        return Task.CompletedTask;
    }

    public IAsyncDisposable BeginBatch()
    {
        Interlocked.Increment(ref _batchesOpened);
        return NoBatch.Instance;
    }

    private sealed class NoBatch : IAsyncDisposable
    {
        public static readonly NoBatch Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>
/// The store of the change signals in memory, held to the contract of the table by
/// <see cref="CacheSignalStoreContractTests"/>: rows are keyed by the writer's clock and a read
/// returns every row keyed at or after a point in time.
/// </summary>
internal sealed class InMemoryCacheSignalStore : ICacheSignalStore
{
    private readonly object _gate = new();
    private readonly List<StoredCacheSignal> _rows = new();
    private readonly List<IReadOnlyList<StoredCacheSignal>> _writes = new();
    private readonly List<DateTime> _readsSince = new();

    /// <summary>The clock of the writer.</summary>
    public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    /// <summary>Runs at the start of every write; a test makes it throw or wait.</summary>
    public Func<CancellationToken, Task>? BeforeAdd { get; set; }

    /// <summary>Runs at the start of every read; a test makes it throw.</summary>
    public Action? BeforeRead { get; set; }

    /// <summary>One entry per <see cref="AddAsync"/> call: the rows it wrote.</summary>
    public IReadOnlyList<IReadOnlyList<StoredCacheSignal>> Writes
    {
        get { lock (_gate) return _writes.ToArray(); }
    }

    /// <summary>The point in time every read asked from, in order.</summary>
    public IReadOnlyList<DateTime> ReadsSince
    {
        get { lock (_gate) return _readsSince.ToArray(); }
    }

    public async Task AddAsync(IReadOnlyCollection<CacheSignal> signals, string origin, string role, CancellationToken cancellationToken)
    {
        if (BeforeAdd != null)
            await BeforeAdd(cancellationToken);

        var raisedUtc = UtcNow();
        var rows = signals
            .Select(signal => new StoredCacheSignal(
                $"{CacheSignalStore.KeyPrefix(raisedUtc)}-{Guid.NewGuid():N}", raisedUtc, signal, origin, role))
            .ToList();
        lock (_gate)
        {
            _rows.AddRange(rows);
            _writes.Add(rows);
        }
    }

    public Task<IReadOnlyList<StoredCacheSignal>> ReadSinceAsync(DateTime sinceUtc, CancellationToken cancellationToken)
    {
        lock (_gate) _readsSince.Add(sinceUtc);
        BeforeRead?.Invoke();

        var floor = CacheSignalStore.KeyPrefix(sinceUtc);
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<StoredCacheSignal>>(_rows
                .Where(row => string.CompareOrdinal(row.RowKey, floor) >= 0)
                .OrderBy(row => row.RowKey, StringComparer.Ordinal)
                .ToList());
        }
    }

    public Task<int> DeleteOlderThanAsync(DateTime cutoffUtc, CancellationToken cancellationToken = default)
    {
        var floor = CacheSignalStore.KeyPrefix(cutoffUtc);
        lock (_gate)
            return Task.FromResult(_rows.RemoveAll(row => string.CompareOrdinal(row.RowKey, floor) < 0));
    }

    /// <summary>Puts a row as another process wrote it at <paramref name="raisedUtc"/> by its own clock.</summary>
    public StoredCacheSignal Put(DateTime raisedUtc, string area, string scope, string origin, string role = "all")
    {
        var row = new StoredCacheSignal(
            $"{CacheSignalStore.KeyPrefix(raisedUtc)}-{Guid.NewGuid():N}", raisedUtc, new CacheSignal(area, scope), origin, role);
        lock (_gate) _rows.Add(row);
        return row;
    }
}

/// <summary>Keeps what a class under test logs.</summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    private readonly List<(LogLevel Level, string Message)> _entries = new();

    public IReadOnlyList<(LogLevel Level, string Message)> Entries
    {
        get { lock (_entries) return _entries.ToArray(); }
    }

    public IReadOnlyList<string> Warnings => Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).ToList();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_entries) _entries.Add((logLevel, formatter(state, exception)));
    }
}
