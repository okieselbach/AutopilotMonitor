using AutopilotMonitor.Functions.Services.Caching;
using AutopilotMonitor.Functions.Tests.Push;
using Microsoft.ApplicationInsights.Channel;
using Microsoft.ApplicationInsights.DataContracts;

namespace AutopilotMonitor.Functions.Tests.Caching;

/// <summary>
/// What a process does with the change signals it reads: every row is applied once, the rows of its
/// own process included, a row keyed by a slower clock is still found, and nothing a read or a drop
/// throws ends the loop.
/// </summary>
public class CacheSignalListenerTests
{
    private static readonly DateTime Start = new(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);

    private const string ThisProcess = "origin-of-this-process";
    private const string AnotherProcess = "origin-of-another-process";
    private const string TenantId = "11111111-1111-1111-1111-111111111111";
    private const string Configs = CacheSignalArea.TenantConfiguration;
    private const string Rules = CacheSignalArea.GatherRules;
    private const string CannotBeDropped = "area-whose-drop-throws";

    private sealed class Rig
    {
        private readonly List<(string Area, string Scope)> _dropped = new();

        public DateTime Now { get; set; } = Start;
        public bool HoldsACopy { get; set; } = true;
        public InMemoryCacheSignalStore Store { get; } = new();
        public PushDeliveryServiceTests.CapturingChannel Channel { get; } = new();
        public CapturingLogger<CacheSignalListener> Log { get; } = new();
        public CacheSignalListener Listener { get; }

        public Rig(TimeSpan? pollInterval = null, Func<DateTime>? clock = null)
        {
            var handlers = new CacheSignalHandlers(new Dictionary<string, Func<string, bool>>(StringComparer.Ordinal)
            {
                [Configs] = scope => Drop(Configs, scope),
                [Rules] = scope => Drop(Rules, scope),
                [CannotBeDropped] = _ => throw new InvalidOperationException("this cache cannot be dropped"),
            });
            Listener = new CacheSignalListener(
                Store, handlers, ThisProcess, Log, PushDeliveryServiceTests.Telemetry(Channel),
                clock ?? (() => Now), pollInterval ?? CacheSignalListener.PollInterval);
        }

        public IReadOnlyList<(string Area, string Scope)> Dropped
        {
            get { lock (_dropped) return _dropped.ToArray(); }
        }

        public List<EventTelemetry> Reported
            => Channel.Items.OfType<EventTelemetry>().Where(e => e.Name == CacheSignalListener.AppliedEventName).ToList();

        /// <summary>Reads the signals at <paramref name="sinceStart"/> after the process started.</summary>
        public Task<int> PollAtAsync(TimeSpan sinceStart)
        {
            Now = Start + sinceStart;
            return Listener.PollOnceAsync(CancellationToken.None);
        }

        private bool Drop(string area, string scope)
        {
            lock (_dropped) _dropped.Add((area, scope));
            return HoldsACopy;
        }
    }

    private static TimeSpan Seconds(double seconds) => TimeSpan.FromSeconds(seconds);

    [Fact]
    public async Task A_signal_of_another_process_drops_the_named_copy_and_is_reported()
    {
        var rig = new Rig();
        rig.Store.Put(Start + Seconds(5), Configs, TenantId, AnotherProcess, role: "portal");

        Assert.Equal(1, await rig.PollAtAsync(Seconds(30)));

        Assert.Equal(new[] { (Configs, TenantId) }, rig.Dropped);
        var reported = Assert.Single(rig.Reported);
        Assert.Equal(Configs, reported.Properties["area"]);
        Assert.Equal(TenantId, reported.Properties["scope"]);
        Assert.Equal("25000", reported.Properties["delayMs"]);
        Assert.Equal("portal", reported.Properties["fromRole"]);
        Assert.Equal(100, ((ISupportSampling)reported).SamplingPercentage);
    }

    [Fact]
    public async Task A_signal_for_a_copy_this_process_does_not_hold_is_applied_and_not_reported()
    {
        var rig = new Rig { HoldsACopy = false };
        rig.Store.Put(Start + Seconds(5), Configs, TenantId, AnotherProcess);

        await rig.PollAtAsync(Seconds(30));

        Assert.Single(rig.Dropped);
        Assert.Empty(rig.Reported);
    }

    [Fact]
    public async Task A_signal_of_this_process_is_applied_and_not_reported()
    {
        var rig = new Rig();
        rig.Store.Put(Start + Seconds(5), Configs, TenantId, ThisProcess);

        await rig.PollAtAsync(Seconds(30));

        Assert.Equal(new[] { (Configs, TenantId) }, rig.Dropped);
        Assert.Empty(rig.Reported);
    }

    [Fact]
    public async Task A_writer_whose_clock_runs_ahead_is_reported_with_no_delay()
    {
        var rig = new Rig();
        rig.Store.Put(Start + Seconds(40), Configs, TenantId, AnotherProcess);

        await rig.PollAtAsync(Seconds(30));

        Assert.Equal("0", Assert.Single(rig.Reported).Properties["delayMs"]);
    }

    [Fact]
    public async Task A_read_reaches_back_one_overlap_behind_the_start_of_the_read_before()
    {
        var rig = new Rig();

        await rig.PollAtAsync(Seconds(30));
        await rig.PollAtAsync(Seconds(60));
        await rig.PollAtAsync(Seconds(90));

        Assert.Equal(
            new[]
            {
                Start - CacheSignalListener.ClockOverlap,
                Start + Seconds(30) - CacheSignalListener.ClockOverlap,
                Start + Seconds(60) - CacheSignalListener.ClockOverlap,
            },
            rig.Store.ReadsSince);
    }

    [Fact]
    public async Task A_row_keyed_by_a_clock_that_runs_behind_is_still_found()
    {
        var rig = new Rig();
        await rig.PollAtAsync(Seconds(30));

        // Written 40 seconds after the start by a process whose clock is 50 seconds behind: its key
        // lies before the read that has just run.
        rig.Store.Put(Start - Seconds(10), Configs, TenantId, AnotherProcess);
        await rig.PollAtAsync(Seconds(60));

        Assert.Equal(new[] { (Configs, TenantId) }, rig.Dropped);
    }

    [Fact]
    public async Task A_row_that_the_overlap_returns_again_is_applied_once()
    {
        var rig = new Rig();
        rig.Store.Put(Start + Seconds(5), Configs, TenantId, AnotherProcess);

        Assert.Equal(1, await rig.PollAtAsync(Seconds(30)));
        Assert.Equal(0, await rig.PollAtAsync(Seconds(60)));
        Assert.Equal(0, await rig.PollAtAsync(Seconds(90)));

        Assert.Single(rig.Dropped);
        Assert.Single(rig.Reported);
    }

    [Fact]
    public async Task A_row_is_remembered_only_as_long_as_a_read_can_return_it_again()
    {
        var rig = new Rig();
        rig.Store.Put(Start + Seconds(5), Configs, TenantId, AnotherProcess);

        // The next read reaches back to 5 seconds before the row: it returns the row again.
        await rig.PollAtAsync(Seconds(30));
        await rig.PollAtAsync(Seconds(60));
        Assert.Equal(1, rig.Listener.RememberedRowCount);

        // The next read reaches back to 25 seconds after the row and never returns it: a process
        // that kept the row from here on would keep every row it ever applied.
        await rig.PollAtAsync(Seconds(90));
        Assert.Equal(0, rig.Listener.RememberedRowCount);
    }

    [Fact]
    public async Task Two_signals_for_the_same_copy_are_two_rows_and_both_are_applied()
    {
        var rig = new Rig();
        rig.Store.Put(Start + Seconds(5), Configs, TenantId, AnotherProcess);
        await rig.PollAtAsync(Seconds(30));

        rig.Store.Put(Start + Seconds(40), Configs, TenantId, AnotherProcess);
        await rig.PollAtAsync(Seconds(60));

        Assert.Equal(new[] { (Configs, TenantId), (Configs, TenantId) }, rig.Dropped);
    }

    [Fact]
    public async Task An_area_this_build_does_not_know_is_passed_over()
    {
        var rig = new Rig();
        rig.Store.Put(Start + Seconds(5), "area-of-a-newer-build", TenantId, AnotherProcess);
        rig.Store.Put(Start + Seconds(6), Rules, CacheSignalScope.Global, AnotherProcess);

        await rig.PollAtAsync(Seconds(30));

        Assert.Equal(new[] { (Rules, CacheSignalScope.Global) }, rig.Dropped);
        Assert.Empty(rig.Log.Warnings);
    }

    [Fact]
    public async Task A_drop_that_throws_costs_a_warning_and_the_rows_after_it_are_still_applied()
    {
        var rig = new Rig();
        rig.Store.Put(Start + Seconds(5), CannotBeDropped, TenantId, AnotherProcess);
        rig.Store.Put(Start + Seconds(6), Configs, TenantId, AnotherProcess);

        await rig.PollAtAsync(Seconds(30));

        Assert.Equal(new[] { (Configs, TenantId) }, rig.Dropped);
        Assert.StartsWith("[CacheSignals] APPLY FAILED for " + CannotBeDropped, Assert.Single(rig.Log.Warnings));
        Assert.Equal(Configs, Assert.Single(rig.Reported).Properties["area"]);
    }

    [Fact]
    public async Task A_read_that_fails_throws_and_the_next_read_covers_the_same_time()
    {
        var rig = new Rig();
        rig.Store.BeforeRead = () => throw new InvalidOperationException("storage does not answer");
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.PollAtAsync(Seconds(30)));

        rig.Store.BeforeRead = null;
        rig.Store.Put(Start + Seconds(10), Configs, TenantId, AnotherProcess);
        await rig.PollAtAsync(Seconds(60));

        Assert.Equal(new[] { Start - CacheSignalListener.ClockOverlap, Start - CacheSignalListener.ClockOverlap }, rig.Store.ReadsSince);
        Assert.Single(rig.Dropped);
    }

    [Fact]
    public async Task The_loop_goes_on_after_a_read_that_failed()
    {
        var rig = new Rig(pollInterval: TimeSpan.FromMilliseconds(20), clock: () => DateTime.UtcNow);
        var reads = 0;
        rig.Store.BeforeRead = () =>
        {
            if (Interlocked.Increment(ref reads) <= 2)
                throw new InvalidOperationException("storage does not answer");
        };
        rig.Store.Put(DateTime.UtcNow, Configs, TenantId, AnotherProcess);

        await rig.Listener.StartAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (rig.Dropped.Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        await rig.Listener.StopAsync(CancellationToken.None);

        Assert.Equal(new[] { (Configs, TenantId) }, rig.Dropped);
        Assert.Equal(2, rig.Log.Warnings.Count(w => w.StartsWith("[CacheSignals] READ FAILED", StringComparison.Ordinal)));
        Assert.True(rig.Listener.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Fact]
    public void A_process_reads_every_thirty_seconds_and_a_row_outlives_the_read_that_has_to_find_it()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), CacheSignalListener.PollInterval);
        Assert.True(CacheSignalStore.RowLifetime > CacheSignalListener.PollInterval + CacheSignalListener.ClockOverlap);
    }
}
