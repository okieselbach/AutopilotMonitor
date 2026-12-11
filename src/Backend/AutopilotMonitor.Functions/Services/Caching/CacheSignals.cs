using AutopilotMonitor.Functions.Helpers;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services.Caching;

/// <summary>
/// The per-process read caches a change signal can name. Stable strings: they are stored in rows
/// that a process of another build reads, and a process ignores an area it does not know.
/// </summary>
public static class CacheSignalArea
{
    /// <summary>One tenant's configuration row. Scope: the tenant id.</summary>
    public const string TenantConfiguration = "tenant-config";

    /// <summary>The platform settings row. Scope: <see cref="CacheSignalScope.All"/>.</summary>
    public const string AdminConfiguration = "admin-config";

    /// <summary>The index of tenants a Pro tenant manages. Scope: <see cref="CacheSignalScope.All"/>.</summary>
    public const string ProIndex = "pro-index";

    /// <summary>A gather-rule partition. Scope: the tenant id, or <c>global</c>.</summary>
    public const string GatherRules = "gather-rules";

    /// <summary>A tenant's rule states. Scope: the tenant id, or <see cref="CacheSignalScope.All"/>.</summary>
    public const string RuleStates = "rule-states";

    /// <summary>An IME log pattern partition. Scope: the tenant id, or <c>global</c>.</summary>
    public const string ImeLogPatterns = "ime-patterns";

    /// <summary>An analyze-rule partition. Scope: the tenant id, or <c>global</c>.</summary>
    public const string AnalyzeRules = "analyze-rules";

    /// <summary>
    /// Bootstrap tokens a process remembers as valid. Scope: the tenant whose code was revoked; the
    /// signal names neither code nor token, and every remembered token is validated again.
    /// </summary>
    public const string BootstrapTokens = "bootstrap-tokens";
}

/// <summary>Scope values that are not a tenant id.</summary>
public static class CacheSignalScope
{
    /// <summary>Every key of the area.</summary>
    public const string All = "*";

    /// <summary>The partition of the built-in rule catalogues, shared by every tenant.</summary>
    public const string Global = "global";
}

/// <summary>One change: which cache, and which key in it.</summary>
public readonly record struct CacheSignal(string Area, string Scope);

/// <summary>
/// Tells the other backend processes that the rows behind one of their read caches changed. Every
/// process keeps its own copies and a write drops only the copy of the process that served it; the
/// signal is what lets the others reload within one poll of <see cref="CacheSignalListener"/> instead
/// of after the cache's own lifetime.
/// </summary>
public interface ICacheSignals
{
    /// <summary>
    /// Call AFTER the storage write has finished, whatever its outcome, never before: a signal that
    /// arrives ahead of the stored row lets another process reload the old row and keep it for the
    /// whole lifetime of its cache. Never throws and waits at most
    /// <see cref="CacheSignals.WriteBudget"/>; a signal that is not written only means the other
    /// processes follow by their cache lifetime, as they did before there were signals.
    /// </summary>
    Task RaiseAsync(string area, string scope);

    /// <summary>
    /// For a writer of many rows (a reseed, the reconcile of a built-in catalogue): signals raised in
    /// this async flow while the batch is open are written once per area and scope when it is
    /// disposed, in one storage call. A batch opened inside another joins the outer one.
    /// </summary>
    IAsyncDisposable BeginBatch();
}

/// <summary>
/// The signals of one process. A class that writes cached rows takes them as an <c>internal</c> init
/// property that defaults to <see cref="Process"/>, so a test hands its own instance in and no
/// constructor changes. <see cref="Process"/> does nothing until <c>Program.cs</c> connects it to
/// the store.
/// </summary>
public sealed class CacheSignals : ICacheSignals
{
    /// <summary>How many seconds a write site waits for its signal rows.</summary>
    internal const int WriteBudgetSeconds = 2;

    /// <summary>The wait of this instance. A property, so a test does not wait that long.</summary>
    internal TimeSpan WriteBudget { get; init; } = TimeSpan.FromSeconds(WriteBudgetSeconds);

    /// <summary>The signals of this process.</summary>
    public static CacheSignals Process { get; } = new();

    private sealed record Connection(ICacheSignalStore Store, string Role, ILogger Logger);

    private readonly AsyncLocal<Batch?> _batch = new();
    private volatile Connection? _connection;

    /// <summary>
    /// Names this process in the rows it writes, so that a listener can tell the rows of its own
    /// process from the others (it applies both, and reports only the others).
    /// </summary>
    public string Origin { get; } = Guid.NewGuid().ToString("N");

    /// <summary>Connects the signals to their store. Until then <see cref="RaiseAsync"/> does nothing.</summary>
    public void Connect(ICacheSignalStore store, BackendRole role, ILogger logger)
        => _connection = new Connection(store, role.Name(), logger);

    public Task RaiseAsync(string area, string scope)
    {
        var signal = new CacheSignal(area, scope);
        return _batch.Value is { } batch && batch.TryAdd(signal)
            ? Task.CompletedTask
            : WriteAsync(new[] { signal });
    }

    public IAsyncDisposable BeginBatch()
    {
        if (_batch.Value is { IsOpen: true })
            return JoinedBatch.Instance;

        // Ambient for the calling async method and everything it calls from here on, and gone when
        // that method returns. A closed batch may stay ambient for the rest of its flow: TryAdd
        // turns it away, and the check above lets the next batch take its place.
        var batch = new Batch(this);
        _batch.Value = batch;
        return batch;
    }

    private async Task WriteAsync(IReadOnlyCollection<CacheSignal> signals)
    {
        var connection = _connection;
        if (connection == null || signals.Count == 0)
            return;

        try
        {
            using var budget = new CancellationTokenSource(WriteBudget);
            await connection.Store.AddAsync(signals, Origin, connection.Role, budget.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The write that raised the signal has succeeded and must not fail over this.
            connection.Logger.LogWarning(ex,
                "[CacheSignals] WRITE FAILED for {Areas}: the other processes keep their copies until those expire",
                string.Join(",", signals.Select(s => s.Area).Distinct(StringComparer.Ordinal)));
        }
    }

    private sealed class Batch : IAsyncDisposable
    {
        private readonly CacheSignals _owner;
        private readonly HashSet<CacheSignal> _pending = new();
        private bool _closed;

        public Batch(CacheSignals owner) => _owner = owner;

        public bool IsOpen
        {
            get { lock (_pending) return !_closed; }
        }

        /// <summary>False once the batch is closed: the caller then writes the signal itself.</summary>
        public bool TryAdd(CacheSignal signal)
        {
            lock (_pending)
            {
                if (_closed)
                    return false;
                _pending.Add(signal);
                return true;
            }
        }

        public ValueTask DisposeAsync()
        {
            CacheSignal[] signals;
            lock (_pending)
            {
                if (_closed)
                    return ValueTask.CompletedTask;
                _closed = true;
                signals = _pending.ToArray();
            }

            return new ValueTask(_owner.WriteAsync(signals));
        }
    }

    private sealed class JoinedBatch : IAsyncDisposable
    {
        public static readonly JoinedBatch Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
