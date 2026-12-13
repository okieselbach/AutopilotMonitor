using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services.Caching;
using Azure;

namespace AutopilotMonitor.Functions.Tests.Caching;

/// <summary>
/// What a write site gets from <see cref="CacheSignals"/>: its signal is stored with the origin and
/// the role of the process, a store that fails or does not answer never reaches the write that
/// raised the signal, and a batch turns the signals of one run into one storage call.
/// </summary>
public class CacheSignalsTests
{
    private const string TenantId = "11111111-1111-1111-1111-111111111111";

    private static readonly CacheSignal Config = new(CacheSignalArea.TenantConfiguration, TenantId);
    private static readonly CacheSignal Rules = new(CacheSignalArea.GatherRules, CacheSignalScope.Global);

    private sealed class Rig
    {
        public InMemoryCacheSignalStore Store { get; } = new();
        public CapturingLogger<CacheSignalsTests> Log { get; } = new();
        public CacheSignals Signals { get; }

        public Rig(BackendRole role = BackendRole.All, TimeSpan? writeBudget = null)
        {
            Signals = writeBudget is { } budget ? new CacheSignals { WriteBudget = budget } : new CacheSignals();
            Signals.Connect(Store, role, Log);
        }

        public Task RaiseAsync(CacheSignal signal) => Signals.RaiseAsync(signal.Area, signal.Scope);

        /// <summary>The signals of every storage call, each call sorted by area and scope.</summary>
        public CacheSignal[][] Written
            => Store.Writes
                .Select(write => write.Select(row => row.Signal).OrderBy(s => s.Area + s.Scope, StringComparer.Ordinal).ToArray())
                .ToArray();
    }

    [Fact]
    public async Task Until_it_is_connected_a_signal_goes_nowhere()
    {
        var signals = new CacheSignals();

        await signals.RaiseAsync(Config.Area, Config.Scope);
        await using (signals.BeginBatch())
            await signals.RaiseAsync(Rules.Area, Rules.Scope);

        // Connected afterwards, it starts empty-handed: nothing was kept back for later.
        var store = new InMemoryCacheSignalStore();
        signals.Connect(store, BackendRole.All, new CapturingLogger<CacheSignalsTests>());
        Assert.Empty(store.Writes);
    }

    [Theory]
    [InlineData(BackendRole.All, "all")]
    [InlineData(BackendRole.Portal, "portal")]
    [InlineData(BackendRole.Device, "device")]
    [InlineData(BackendRole.Standalone, "standalone")]
    public async Task A_signal_is_stored_at_once_with_the_origin_and_the_role_of_its_process(BackendRole role, string storedRole)
    {
        var rig = new Rig(role);

        await rig.RaiseAsync(Config);

        var row = Assert.Single(Assert.Single(rig.Store.Writes));
        Assert.Equal(Config, row.Signal);
        Assert.Equal(rig.Signals.Origin, row.Origin);
        Assert.Equal(storedRole, row.Role);
    }

    [Fact]
    public void Every_process_has_an_origin_of_its_own()
        => Assert.NotEqual(new CacheSignals().Origin, new CacheSignals().Origin);

    [Fact]
    public async Task A_store_that_fails_costs_a_warning_and_never_the_write_that_raised_the_signal()
    {
        var rig = new Rig();
        rig.Store.BeforeAdd = _ => throw new RequestFailedException(503, "server busy");

        await rig.RaiseAsync(Config);

        var warning = Assert.Single(rig.Log.Warnings);
        Assert.StartsWith("[CacheSignals] WRITE FAILED for " + CacheSignalArea.TenantConfiguration, warning);
    }

    [Fact]
    public async Task A_store_that_does_not_answer_is_given_up_after_the_write_budget()
    {
        var rig = new Rig(writeBudget: TimeSpan.FromMilliseconds(50));
        rig.Store.BeforeAdd = cancellation => Task.Delay(Timeout.Infinite, cancellation);

        var raise = rig.RaiseAsync(Config);

        Assert.Same(raise, await Task.WhenAny(raise, Task.Delay(TimeSpan.FromSeconds(20))));
        await raise;
        Assert.StartsWith("[CacheSignals] WRITE FAILED", Assert.Single(rig.Log.Warnings));
    }

    [Fact]
    public void A_write_site_waits_two_seconds_for_its_signal_at_most()
        => Assert.Equal(TimeSpan.FromSeconds(2), new CacheSignals().WriteBudget);

    [Fact]
    public async Task A_batch_stores_each_signal_once_in_one_call_when_it_closes()
    {
        var rig = new Rig();

        await using (rig.Signals.BeginBatch())
        {
            await rig.RaiseAsync(Rules);
            await rig.RaiseAsync(Config);
            await rig.RaiseAsync(Rules);
            Assert.Empty(rig.Store.Writes);
        }

        Assert.Equal(new[] { Rules, Config }, Assert.Single(rig.Written));
    }

    [Fact]
    public async Task A_batch_without_a_signal_stores_nothing()
    {
        var rig = new Rig();

        await using (rig.Signals.BeginBatch())
        {
        }

        Assert.Empty(rig.Store.Writes);
    }

    [Fact]
    public async Task A_batch_opened_inside_a_batch_joins_it()
    {
        var rig = new Rig();

        await using (rig.Signals.BeginBatch())
        {
            await RaiseInABatchOfItsOwnAsync(rig, Rules);
            Assert.Empty(rig.Store.Writes);
            await rig.RaiseAsync(Config);
        }

        Assert.Equal(new[] { Rules, Config }, Assert.Single(rig.Written));
    }

    [Fact]
    public async Task A_batch_ends_with_the_method_that_opened_it()
    {
        var rig = new Rig();

        await RaiseInABatchOfItsOwnAsync(rig, Rules);
        await rig.RaiseAsync(Config);

        Assert.Equal(new[] { new[] { Rules }, new[] { Config } }, rig.Written);
    }

    [Fact]
    public async Task After_its_batch_closed_a_flow_stores_its_signals_at_once()
    {
        var rig = new Rig();
        var batchClosed = new TaskCompletionSource();
        Task startedInsideTheBatch;

        await using (rig.Signals.BeginBatch())
        {
            startedInsideTheBatch = Task.Run(async () =>
            {
                await batchClosed.Task;
                await rig.RaiseAsync(Config);
            });
            await rig.RaiseAsync(Rules);
        }

        Assert.Equal(new[] { Rules }, Assert.Single(rig.Written));

        batchClosed.SetResult();
        await startedInsideTheBatch;
        await rig.RaiseAsync(Rules);

        Assert.Equal(new[] { new[] { Rules }, new[] { Config }, new[] { Rules } }, rig.Written);
    }

    [Fact]
    public async Task The_next_batch_of_the_same_method_is_a_batch_of_its_own()
    {
        var rig = new Rig();

        await using (rig.Signals.BeginBatch())
            await rig.RaiseAsync(Rules);

        await using (rig.Signals.BeginBatch())
        {
            await rig.RaiseAsync(Config);
            Assert.Single(rig.Store.Writes);
        }

        Assert.Equal(new[] { new[] { Rules }, new[] { Config } }, rig.Written);
    }

    [Fact]
    public async Task Writers_running_side_by_side_inside_one_batch_all_land_in_it()
    {
        var rig = new Rig();

        await using (rig.Signals.BeginBatch())
        {
            await Task.WhenAll(Enumerable.Range(0, 64).Select(i =>
                Task.Run(() => rig.Signals.RaiseAsync(CacheSignalArea.RuleStates, $"tenant-{i:D2}"))));
        }

        var write = Assert.Single(rig.Written);
        Assert.Equal(
            Enumerable.Range(0, 64).Select(i => new CacheSignal(CacheSignalArea.RuleStates, $"tenant-{i:D2}")),
            write);
    }

    [Fact]
    public async Task A_batch_that_cannot_be_stored_costs_one_warning_that_names_its_areas()
    {
        var rig = new Rig();
        rig.Store.BeforeAdd = _ => throw new RequestFailedException(503, "server busy");

        await using (rig.Signals.BeginBatch())
        {
            await rig.RaiseAsync(Rules);
            await rig.RaiseAsync(Config);
            await rig.RaiseAsync(new CacheSignal(CacheSignalArea.GatherRules, TenantId));
        }

        var warning = Assert.Single(rig.Log.Warnings);
        Assert.Contains(CacheSignalArea.GatherRules, warning);
        Assert.Contains(CacheSignalArea.TenantConfiguration, warning);
    }

    private static async Task RaiseInABatchOfItsOwnAsync(Rig rig, CacheSignal signal)
    {
        await using var batch = rig.Signals.BeginBatch();
        await rig.RaiseAsync(signal);
    }
}
