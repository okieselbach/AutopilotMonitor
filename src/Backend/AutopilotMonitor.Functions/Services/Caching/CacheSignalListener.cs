using System.Globalization;
using AutopilotMonitor.Functions.Services.Analyze;
using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.Channel;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services.Caching;

/// <summary>
/// What a process does when it reads a change signal: one entry per <see cref="CacheSignalArea"/>,
/// each dropping the named copy so that the next read loads the stored rows. An entry answers
/// whether this process held a copy.
/// <para>
/// Two rules every entry keeps. It never raises a signal itself, or two processes would keep
/// answering each other. And it never leaves a cache that answers from nothing: it only makes the
/// next read go to storage, so a signal can never turn a refusal into an admission (a revoked
/// bootstrap token is validated again, not forgotten).
/// </para>
/// </summary>
public sealed class CacheSignalHandlers
{
    private readonly IReadOnlyDictionary<string, Func<string, bool>> _byArea;

    public CacheSignalHandlers(
        TenantConfigurationService tenantConfiguration,
        AdminConfigurationService adminConfiguration,
        ManagedTenantProIndex proIndex,
        TableStorageService storage,
        InterimTriggerRegistry interimTriggers,
        BootstrapSessionService bootstrapSessions)
        : this(new Dictionary<string, Func<string, bool>>(StringComparer.Ordinal)
        {
            [CacheSignalArea.TenantConfiguration] = tenantConfiguration.DropCachedCopy,
            [CacheSignalArea.AdminConfiguration] = _ => adminConfiguration.DropCachedCopy(),
            [CacheSignalArea.ProIndex] = _ => proIndex.DropCachedCopy(),
            [CacheSignalArea.GatherRules] = storage.DropCachedGatherRules,
            // The interim triggers are derived from the analyze rules a tenant has switched on, so a
            // change of either drops them. Both drops run: no short-circuit.
            [CacheSignalArea.RuleStates] = scope => storage.DropCachedRuleStates(scope) | interimTriggers.DropCachedCopy(scope),
            [CacheSignalArea.ImeLogPatterns] = storage.DropCachedImeLogPatterns,
            [CacheSignalArea.AnalyzeRules] = interimTriggers.DropCachedCopy,
            [CacheSignalArea.BootstrapTokens] = _ => bootstrapSessions.RevalidateRememberedTokens(),
        })
    {
    }

    /// <summary>Test seam: a table of the test's own.</summary>
    internal CacheSignalHandlers(IReadOnlyDictionary<string, Func<string, bool>> byArea) => _byArea = byArea;

    /// <summary>The areas this build knows.</summary>
    public IEnumerable<string> Areas => _byArea.Keys;

    /// <summary>The drop of <paramref name="area"/>, or null for an area this build does not know.</summary>
    public Func<string, bool>? For(string area) => _byArea.GetValueOrDefault(area);
}

/// <summary>
/// Reads the change signals of the other backend processes every <see cref="PollInterval"/> and
/// drops what they name (<see cref="CacheSignalHandlers"/>). With it a change reaches every process
/// of every app after at most one interval. Without it, or when a read fails, each cache still
/// expires by its own lifetime: the signals shorten the wait, they are never the only way out.
/// <para>
/// A row is applied once, the rows of this process included: where a write site has dropped its own
/// copy that costs one more reload, and a cache without a write site of its own (the interim
/// triggers) follows the write of its own process this way.
/// </para>
/// <para>
/// Output: <c>customEvents</c> <see cref="AppliedEventName"/> for a signal of another process that
/// found a copy here (dimensions <c>area</c>, <c>scope</c>, <c>delayMs</c>, <c>fromRole</c>), and the
/// warnings <c>[CacheSignals] READ FAILED</c> / <c>APPLY FAILED</c>. Query:
/// <c>customEvents | where name == 'CacheSignalApplied' | summarize count(), percentile(todouble(customDimensions.delayMs), 95) by tostring(customDimensions.area), cloud_RoleName</c>.
/// </para>
/// </summary>
public sealed class CacheSignalListener : BackgroundService
{
    public const string AppliedEventName = "CacheSignalApplied";

    /// <summary>How often a process reads the signals: the longest a change takes to reach it.</summary>
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How far a read reaches back behind the start of the previous one. A row is keyed by the
    /// clock of its writer; this covers a writer whose clock is behind the reader's.
    /// </summary>
    internal static readonly TimeSpan ClockOverlap = TimeSpan.FromSeconds(60);

    private readonly ICacheSignalStore _store;
    private readonly CacheSignalHandlers _handlers;
    private readonly string _ownOrigin;
    private readonly TelemetryClient? _telemetry;
    private readonly ILogger<CacheSignalListener> _logger;
    private readonly Func<DateTime> _utcNow;
    private readonly TimeSpan _pollInterval;

    // Rows already applied that the next read returns again (the overlap, a writer's clock ahead).
    private readonly HashSet<string> _applied = new(StringComparer.Ordinal);
    private DateTime _readFromUtc;

    /// <summary>Number of applied rows still remembered — test/diagnostic seam.</summary>
    internal int RememberedRowCount => _applied.Count;

    public CacheSignalListener(
        ICacheSignalStore store,
        CacheSignalHandlers handlers,
        ILogger<CacheSignalListener> logger,
        TelemetryClient? telemetry = null)
        : this(store, handlers, CacheSignals.Process.Origin, logger, telemetry, () => DateTime.UtcNow, PollInterval)
    {
    }

    /// <summary>Test seam: the origin of "this process", the clock and the time between two reads.</summary>
    internal CacheSignalListener(
        ICacheSignalStore store,
        CacheSignalHandlers handlers,
        string ownOrigin,
        ILogger<CacheSignalListener> logger,
        TelemetryClient? telemetry,
        Func<DateTime> utcNow,
        TimeSpan pollInterval)
    {
        _store = store;
        _handlers = handlers;
        _ownOrigin = ownOrigin;
        _logger = logger;
        _telemetry = telemetry;
        _utcNow = utcNow;
        _pollInterval = pollInterval;
        // A process starts with empty caches; what it loads from now on is newer than any older row.
        _readFromUtc = utcNow() - ClockOverlap;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_pollInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                // Nothing may leave this loop: an exception out of a BackgroundService stops the host.
                try
                {
                    await PollOnceAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "[CacheSignals] READ FAILED: the caches of this process expire by their own lifetime until a read succeeds");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Host shutdown.
        }
    }

    /// <summary>
    /// One read: applies every row not applied before and returns their number. A failed read throws
    /// and leaves the reading position where it was, so the next read covers the same rows.
    /// </summary>
    internal async Task<int> PollOnceAsync(CancellationToken cancellationToken)
    {
        var startedUtc = _utcNow();
        var rows = await _store.ReadSinceAsync(_readFromUtc, cancellationToken).ConfigureAwait(false);

        var applied = 0;
        foreach (var row in rows)
        {
            if (!_applied.Add(row.RowKey))
                continue;
            Apply(row, startedUtc);
            applied++;
        }

        _readFromUtc = startedUtc - ClockOverlap;
        var floor = CacheSignalStore.KeyPrefix(_readFromUtc);
        _applied.RemoveWhere(rowKey => string.CompareOrdinal(rowKey, floor) < 0);
        return applied;
    }

    private void Apply(StoredCacheSignal row, DateTime nowUtc)
    {
        // An area of a newer build, met while a deploy is rolling out: not this process's business.
        if (_handlers.For(row.Signal.Area) is not { } drop)
            return;

        bool heldCopy;
        try
        {
            heldCopy = drop(row.Signal.Scope);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[CacheSignals] APPLY FAILED for {Area}: that copy expires by its own lifetime", row.Signal.Area);
            return;
        }

        // Reported only where it says something: a signal of another process that found a copy here.
        if (heldCopy && !string.Equals(row.Origin, _ownOrigin, StringComparison.Ordinal))
            Report(row, nowUtc);
    }

    private void Report(StoredCacheSignal row, DateTime nowUtc)
    {
        if (_telemetry == null)
            return;

        var delay = nowUtc - row.RaisedUtc;
        var evt = new EventTelemetry(AppliedEventName);
        evt.Properties["area"] = row.Signal.Area;
        evt.Properties["scope"] = row.Signal.Scope;
        evt.Properties["delayMs"] = Math.Max(0, Math.Round(delay.TotalMilliseconds)).ToString(CultureInfo.InvariantCulture);
        evt.Properties["fromRole"] = row.Role;

        // Rare, and each one is the proof that a change crossed from one process to another: kept
        // out of the worker's adaptive sampling like the process stall events.
        ((ISupportSampling)evt).SamplingPercentage = 100;
        _telemetry.TrackEvent(evt);
    }
}
