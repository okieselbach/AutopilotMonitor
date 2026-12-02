using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AutopilotMonitor.Functions.Tests.Maintenance;

/// <summary>
/// The maintenance runner (D-460): which tasks a run does, in which order, what it reports and keeps when tasks fail,
/// run out of time or lose the lease — with fake tasks, an in-memory state store and the real gate over a stubbed lease.
/// </summary>
public class MaintenanceRunnerTests
{
    /// <summary>06:00 UTC: a 4-hour period (anchor 02) starts, a daily one (anchor 02) does not.</summary>
    private static readonly DateTimeOffset SixUtc = new(2026, 12, 2, 6, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset TwoUtc = new(2026, 12, 2, 2, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_timer_run_does_the_due_tasks_in_catalog_order_and_names_the_rest_not_due()
    {
        var h = new MaintenanceRunHarness(SixUtc);
        h.State.Tasks["daily"] = Settled("daily", TwoUtc);
        h.State.Tasks["fourHourly"] = Settled("fourHourly", TwoUtc);
        var runner = h.Runner(
            h.Fake("everyRun", MaintenanceCadence.EveryRun),
            h.Fake("daily", MaintenanceCadence.Daily(2)),
            h.Fake("fourHourly", MaintenanceCadence.Every(4, 2)),
            h.Fake("onRequest", MaintenanceCadence.OnRequest));

        await runner.RunScheduledAsync(CancellationToken.None);

        Assert.Equal(new[] { "everyRun", "fourHourly" }, h.Ran);
        var details = h.CompletedDetails();
        Assert.Equal(new[] { "daily" }, Strings(details, "notDue"));
        Assert.Equal(new[] { MaintenanceRunner.RequestedDue }, Strings(details, "requested"));
        Assert.Equal(OpsEventSeverity.Info, h.Completed().Severity);
        Assert.Equal(SixUtc, h.State.Tasks["fourHourly"].SettledPeriodStart);
        Assert.Equal(TwoUtc, h.State.Tasks["daily"].SettledPeriodStart);
    }

    [Fact]
    public async Task A_requested_run_does_the_named_tasks_in_catalog_order_on_request_ones_included()
    {
        var h = new MaintenanceRunHarness(SixUtc);
        var runner = h.Runner(
            h.Fake("first", MaintenanceCadence.EveryRun),
            h.Fake("second", MaintenanceCadence.Daily(2)),
            h.Fake("third", MaintenanceCadence.OnRequest));

        await runner.RunRequestedAsync(new RequestedMaintenanceRun("run-1", "admin@example.com", new[] { "third", "first", "gone" }, null),
            CancellationToken.None);

        Assert.Equal(new[] { "first", "third" }, h.Ran);
        var details = h.CompletedDetails();
        Assert.Equal("run-1", details.GetProperty("runId").GetString());
        Assert.Equal(new[] { "gone" }, Strings(details, "skipped"));
        Assert.Empty(Strings(details, "notDue"));
    }

    [Fact]
    public async Task A_run_of_every_task_does_the_on_request_ones_too()
    {
        var h = new MaintenanceRunHarness(SixUtc);
        var runner = h.Runner(h.Fake("scheduled", MaintenanceCadence.EveryRun), h.Fake("manual", MaintenanceCadence.OnRequest));

        await runner.RunRequestedAsync(new RequestedMaintenanceRun("run-1", "admin@example.com", null, null), CancellationToken.None);

        Assert.Equal(new[] { "scheduled", "manual" }, h.Ran);
        Assert.Equal(new[] { MaintenanceRunner.RequestedAll }, Strings(h.CompletedDetails(), "requested"));
    }

    [Fact]
    public async Task A_task_that_throws_fails_alone_and_the_run_reports_a_warning()
    {
        var h = new MaintenanceRunHarness(SixUtc);
        var runner = h.Runner(
            h.Fake("broken", MaintenanceCadence.EveryRun, _ => throw new InvalidOperationException("storage said no")),
            h.Fake("fine", MaintenanceCadence.EveryRun));

        await runner.RunScheduledAsync(CancellationToken.None);

        Assert.Equal(new[] { "broken", "fine" }, h.Ran);
        var broken = h.State.Tasks["broken"];
        Assert.Equal(MaintenanceTaskOutcomes.Failed, broken.LastOutcome);
        Assert.Equal("storage said no", broken.LastError);
        Assert.Equal(1, broken.ConsecutiveFailures);
        Assert.Null(broken.SettledPeriodStart);
        Assert.Equal(MaintenanceTaskOutcomes.Succeeded, h.State.Tasks["fine"].LastOutcome);

        var completed = h.Completed();
        Assert.Equal(OpsEventSeverity.Warning, completed.Severity);
        Assert.Contains("failed: broken", completed.Message);
        Assert.Equal("storage said no", h.CompletedDetails().GetProperty("failed").GetProperty("broken").GetString());
        Assert.Equal(1, h.CompletedDetails().GetProperty("failedCount").GetInt32());
    }

    [Fact]
    public async Task A_partial_task_keeps_its_period_open_and_counts_as_a_failure()
    {
        var h = new MaintenanceRunHarness(SixUtc);
        h.State.Tasks["sweep"] = Settled("sweep", SixUtc.AddHours(-2));
        var runner = h.Runner(h.Fake("sweep", MaintenanceCadence.EveryRun, ctx =>
        {
            ctx.Report.Count("deleted", 3);
            ctx.Report.Fail("tenant-a", new InvalidOperationException("timeout"));
            return Task.CompletedTask;
        }));

        await runner.RunScheduledAsync(CancellationToken.None);

        var row = h.State.Tasks["sweep"];
        Assert.Equal(MaintenanceTaskOutcomes.Partial, row.LastOutcome);
        Assert.Equal(SixUtc.AddHours(-2), row.SettledPeriodStart);
        Assert.Equal(1, row.ConsecutiveFailures);
        Assert.Contains("deleted 3", row.LastSummary);
        Assert.Equal(OpsEventSeverity.Warning, h.Completed().Severity);
        Assert.Equal(new[] { "sweep" }, Strings(h.CompletedDetails(), "partial"));
    }

    [Fact]
    public async Task Three_failures_in_a_row_turn_the_report_into_an_error_and_a_success_resets_the_count()
    {
        var h = new MaintenanceRunHarness(SixUtc);
        var fail = true;
        var runner = h.Runner(h.Fake("flaky", MaintenanceCadence.EveryRun, _ => fail ? throw new InvalidOperationException("no") : Task.CompletedTask));

        for (var run = 1; run <= 3; run++)
        {
            await runner.RunScheduledAsync(CancellationToken.None);
            h.Time.SetUtcNow(h.Time.GetUtcNow().AddHours(2));
        }

        Assert.Equal(3, h.State.Tasks["flaky"].ConsecutiveFailures);
        Assert.Equal(new[] { OpsEventSeverity.Warning, OpsEventSeverity.Warning, OpsEventSeverity.Error },
            h.Events.Where(e => e.EventType == OpsEventTypes.MaintenanceCompleted).Select(e => e.Severity));

        fail = false;
        await runner.RunScheduledAsync(CancellationToken.None);

        Assert.Equal(0, h.State.Tasks["flaky"].ConsecutiveFailures);
        Assert.Equal(OpsEventSeverity.Info, h.Completed().Severity);
    }

    [Fact]
    public async Task The_sweep_window_is_read_once_and_only_when_a_task_needs_it()
    {
        var h = new MaintenanceRunHarness(SixUtc);
        var seen = new List<int>();
        var runner = h.Runner(
            h.Fake("plain", MaintenanceCadence.EveryRun),
            h.Fake("first", MaintenanceCadence.EveryRun, ctx => { seen.Add(ctx.SweepWindow.Count); return Task.CompletedTask; }, window: true),
            h.Fake("second", MaintenanceCadence.EveryRun, ctx => { seen.Add(ctx.SweepWindow.Count); return Task.CompletedTask; }, window: true));

        await runner.RunScheduledAsync(CancellationToken.None);

        Assert.Equal(1, h.WindowLoads);
        Assert.Equal(new[] { 2, 2 }, seen);
        Assert.Equal(SixUtc.UtcDateTime.Date, Assert.Single(h.WindowLastDays));
        Assert.True(h.CompletedDetails().GetProperty("stepsMs").TryGetProperty(MaintenanceRunner.SweepWindowStep, out _));

        var plainOnly = new MaintenanceRunHarness(SixUtc);
        await plainOnly.Runner(plainOnly.Fake("plain", MaintenanceCadence.EveryRun)).RunScheduledAsync(CancellationToken.None);
        Assert.Equal(0, plainOnly.WindowLoads);
    }

    [Fact]
    public async Task An_unreadable_sweep_window_fails_its_tasks_and_keeps_them_due()
    {
        // An empty window would let the sweeps succeed without having looked (D-460).
        var h = new MaintenanceRunHarness(SixUtc) { LoadWindow = _ => throw new InvalidOperationException("scan failed") };
        var runner = h.Runner(
            h.Fake("analysis", MaintenanceCadence.EveryRun, window: true),
            h.Fake("other", MaintenanceCadence.EveryRun));

        await runner.RunScheduledAsync(CancellationToken.None);

        Assert.Equal(new[] { "other" }, h.Ran);
        var row = h.State.Tasks["analysis"];
        Assert.Equal(MaintenanceTaskOutcomes.Failed, row.LastOutcome);
        Assert.Contains("scan failed", row.LastError);
        Assert.Null(row.SettledPeriodStart);
        Assert.Equal(1, row.ConsecutiveFailures);
        Assert.Equal(OpsEventSeverity.Warning, h.Completed().Severity);
        Assert.Contains("scan failed", h.CompletedDetails().GetProperty("failed").GetProperty("analysis").GetString());
    }

    [Fact]
    public async Task A_spent_budget_defers_the_rest_and_leaves_its_state_alone()
    {
        var h = new MaintenanceRunHarness(SixUtc);
        var runner = h.Runner(
            h.Fake("long", MaintenanceCadence.EveryRun, _ => { h.Time.SetUtcNow(h.Time.GetUtcNow() + MaintenanceRunner.Budget + TimeSpan.FromMinutes(1)); return Task.CompletedTask; }),
            h.Fake("later", MaintenanceCadence.EveryRun),
            h.Fake("last", MaintenanceCadence.EveryRun));

        await runner.RunScheduledAsync(CancellationToken.None);

        Assert.Equal(new[] { "long" }, h.Ran);
        Assert.Equal(new[] { "later", "last" }, Strings(h.CompletedDetails(), "deferred"));
        Assert.False(h.State.Tasks.ContainsKey("later"));
        Assert.Contains("deferred: 2", h.Completed().Message);
    }

    [Fact]
    public async Task A_host_shutdown_defers_the_tasks_not_yet_started()
    {
        var h = new MaintenanceRunHarness(SixUtc);
        using var shutdown = new CancellationTokenSource();
        var runner = h.Runner(
            h.Fake("current", MaintenanceCadence.EveryRun, ctx => { shutdown.Cancel(); Assert.True(ctx.Stopping.IsCancellationRequested); return Task.CompletedTask; }),
            h.Fake("next", MaintenanceCadence.EveryRun));

        await runner.RunScheduledAsync(shutdown.Token);

        Assert.Equal(new[] { "current" }, h.Ran);
        Assert.Equal(new[] { "next" }, Strings(h.CompletedDetails(), "deferred"));
    }

    [Fact]
    public async Task A_lost_lease_defers_every_task_not_yet_started()
    {
        var h = new MaintenanceRunHarness(SixUtc);
        var gate = new Mock<MaintenanceRunGate>(h.LockStore.Object, h.Ops, NullLogger<MaintenanceRunGate>.Instance);
        gate.Setup(g => g.RunExclusiveAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<Func<CancellationToken, Task>>()))
            .Returns(async (string _, string _, IReadOnlyList<string> _, Func<CancellationToken, Task> body) =>
            {
                await body(new CancellationToken(canceled: true));
                return true;
            });
        var runner = h.Runner(gate.Object, h.Fake("a", MaintenanceCadence.EveryRun), h.Fake("b", MaintenanceCadence.EveryRun));

        await runner.RunScheduledAsync(CancellationToken.None);

        Assert.Empty(h.Ran);
        Assert.Equal(new[] { "a", "b" }, Strings(h.CompletedDetails(), "deferred"));
    }

    [Fact]
    public async Task Unreadable_state_runs_every_scheduled_task_and_reports_a_warning()
    {
        var h = new MaintenanceRunHarness(SixUtc);
        h.State.FailReads = true;
        h.State.Tasks["daily"] = Settled("daily", TwoUtc);
        h.State.Tasks["retired"] = Settled("retired", TwoUtc);
        var runner = h.Runner(h.Fake("daily", MaintenanceCadence.Daily(2)), h.Fake("manual", MaintenanceCadence.OnRequest));

        await runner.RunScheduledAsync(CancellationToken.None);

        // Settled for today, yet it runs: the run cannot see that. Nothing is pruned or overwritten on what it cannot see.
        Assert.Equal(new[] { "daily" }, h.Ran);
        Assert.Equal(Settled("daily", TwoUtc), h.State.Tasks["daily"]);
        Assert.Equal(OpsEventSeverity.Warning, h.Completed().Severity);
        Assert.True(h.CompletedDetails().GetProperty("stateUnreadable").GetBoolean());
        Assert.True(h.State.Tasks.ContainsKey("retired"));
    }

    [Fact]
    public async Task A_state_store_that_cannot_write_does_not_stop_the_run()
    {
        var h = new MaintenanceRunHarness(SixUtc);
        h.State.FailWrites = true;
        var runner = h.Runner(h.Fake("a", MaintenanceCadence.EveryRun), h.Fake("b", MaintenanceCadence.EveryRun));

        await runner.RunScheduledAsync(CancellationToken.None);

        Assert.Equal(new[] { "a", "b" }, h.Ran);
        Assert.Equal(OpsEventSeverity.Info, h.Completed().Severity);
    }

    [Fact]
    public async Task The_run_row_names_the_current_task_and_ends_finished()
    {
        var h = new MaintenanceRunHarness(SixUtc);
        var seenCurrent = new List<string?>();
        var runner = h.Runner(
            h.Fake("a", MaintenanceCadence.EveryRun, _ => { seenCurrent.Add(h.State.Runs[IMaintenanceTaskStateStore.LastRun].CurrentTask); return Task.CompletedTask; }),
            h.Fake("b", MaintenanceCadence.EveryRun, _ => { seenCurrent.Add(h.State.Runs[IMaintenanceTaskStateStore.LastRun].CurrentTask); return Task.CompletedTask; }));

        await runner.RunRequestedAsync(new RequestedMaintenanceRun("run-7", "admin@example.com", null, null), CancellationToken.None);

        Assert.Equal(new[] { "a", "b" }, seenCurrent);
        var last = h.State.Runs[IMaintenanceTaskStateStore.LastRun];
        Assert.Equal("run-7", last.RunId);
        Assert.Null(last.CurrentTask);
        Assert.NotNull(last.FinishedAt);
        Assert.Equal("run-7", h.State.Tasks["a"].LastRunId);
    }

    [Fact]
    public async Task A_held_lease_skips_the_run_and_keeps_a_requested_one_as_the_last_skipped()
    {
        var h = new MaintenanceRunHarness(SixUtc);
        h.HoldLease();
        var runner = h.Runner(h.Fake("a", MaintenanceCadence.EveryRun));

        await runner.RunRequestedAsync(new RequestedMaintenanceRun("run-9", "admin@example.com", new[] { "a" }, null), CancellationToken.None);
        await runner.RunScheduledAsync(CancellationToken.None);

        Assert.Empty(h.Ran);
        Assert.Empty(h.State.Tasks);
        var skipped = h.State.Runs[IMaintenanceTaskStateStore.LastSkipped];
        Assert.Equal("run-9", skipped.RunId);
        Assert.Equal(new[] { "a" }, skipped.Requested);
        Assert.False(h.State.Runs.ContainsKey(IMaintenanceTaskStateStore.LastRun));
        var skips = h.Events.Where(e => e.EventType == OpsEventTypes.MaintenanceSkippedLocked).ToList();
        Assert.Equal(2, skips.Count);
        Assert.Contains("\"runId\":\"run-9\"", skips[0].Details);
    }

    [Fact]
    public async Task A_fault_outside_the_tasks_is_reported_and_never_thrown()
    {
        var h = new MaintenanceRunHarness(SixUtc);
        h.LockStore.Setup(l => l.AcquireLeaseAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Azure.RequestFailedException(500, "storage down"));
        var runner = h.Runner(h.Fake("a", MaintenanceCadence.EveryRun));

        await runner.RunRequestedAsync(new RequestedMaintenanceRun("run-3", "admin@example.com", null, null), CancellationToken.None);

        var failed = Assert.Single(h.Events, e => e.EventType == OpsEventTypes.MaintenanceFailed);
        Assert.Contains("\"runId\":\"run-3\"", failed.Details);
        Assert.Empty(h.Ran);
    }

    [Fact]
    public async Task Only_the_tasks_that_take_a_date_see_it_and_a_dated_success_settles_nothing_of_theirs()
    {
        var h = new MaintenanceRunHarness(SixUtc);
        var date = new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);
        var seen = new Dictionary<string, (DateTime? Target, DateTime Anchor)>();
        Func<MaintenanceTaskContext, Task> record(string name) => ctx => { seen[name] = (ctx.TargetDate, ctx.AnchorDay); return Task.CompletedTask; };
        var runner = h.Runner(
            h.Fake("dated", MaintenanceCadence.EveryRun, record("dated"), date: true),
            h.Fake("plain", MaintenanceCadence.EveryRun, record("plain")),
            h.Fake("datedWindow", MaintenanceCadence.Daily(2), record("datedWindow"), window: true, date: true),
            h.Fake("window", MaintenanceCadence.EveryRun, record("window"), window: true));

        await runner.RunRequestedAsync(new RequestedMaintenanceRun("run-5", "admin@example.com", null, date), CancellationToken.None);

        Assert.Equal(((DateTime?)date, date), seen["dated"]);
        Assert.Equal(((DateTime?)null, SixUtc.UtcDateTime.Date.AddDays(-1)), seen["plain"]);
        Assert.Null(h.State.Tasks["dated"].SettledPeriodStart);
        Assert.Equal(SixUtc, h.State.Tasks["plain"].SettledPeriodStart);
        // The dated window ends with the date, the usual one with today: two reads, two steps.
        Assert.Equal(new[] { date, SixUtc.UtcDateTime.Date }, h.WindowLastDays);
        var steps = h.CompletedDetails().GetProperty("stepsMs");
        Assert.True(steps.TryGetProperty("sweepWindow:2026-11-20", out _));
        Assert.True(steps.TryGetProperty(MaintenanceRunner.SweepWindowStep, out _));
    }

    [Fact]
    public async Task A_timer_run_removes_the_state_of_tasks_the_catalog_no_longer_has()
    {
        var h = new MaintenanceRunHarness(SixUtc);
        h.State.Tasks["retired"] = Settled("retired", TwoUtc);
        var runner = h.Runner(h.Fake("a", MaintenanceCadence.EveryRun));

        await runner.RunRequestedAsync(new RequestedMaintenanceRun("run-1", "admin@example.com", new[] { "a" }, null), CancellationToken.None);
        Assert.True(h.State.Tasks.ContainsKey("retired"));

        await runner.RunScheduledAsync(CancellationToken.None);
        Assert.False(h.State.Tasks.ContainsKey("retired"));
    }

    [Theory]
    [InlineData(true, 11, 10)]
    [InlineData(false, 11, null)]
    [InlineData(false, 31, 30)]
    public async Task The_long_run_warning_has_a_threshold_per_trigger(bool scheduled, int minutes, int? expectedThreshold)
    {
        var h = new MaintenanceRunHarness(SixUtc);
        var runner = h.Runner(h.Fake("slow", MaintenanceCadence.EveryRun, _ => { h.Time.SetUtcNow(h.Time.GetUtcNow().AddMinutes(minutes)); return Task.CompletedTask; }));

        if (scheduled)
            await runner.RunScheduledAsync(CancellationToken.None);
        else
            await runner.RunRequestedAsync(new RequestedMaintenanceRun("run-1", "admin@example.com", null, null), CancellationToken.None);

        var longRunning = h.Events.SingleOrDefault(e => e.EventType == OpsEventTypes.MaintenanceLongRunning);
        if (expectedThreshold == null)
            Assert.Null(longRunning);
        else
            Assert.Contains($"\"thresholdMinutes\":{expectedThreshold}", longRunning!.Details);
    }

    [Fact]
    public async Task A_skipped_run_after_three_failures_keeps_the_streak_but_raises_no_error()
    {
        // A kill switch after a failing streak: the task now skips every tick, which must not keep the report red.
        var h = new MaintenanceRunHarness(SixUtc);
        h.State.Tasks["radar"] = MaintenanceRunHarness.Settled("radar", TwoUtc) with
        {
            LastOutcome = MaintenanceTaskOutcomes.Failed,
            ConsecutiveFailures = 3,
            SettledPeriodStart = TwoUtc.AddHours(-24),
        };
        var runner = h.Runner(h.Fake("radar", MaintenanceCadence.EveryRun, ctx => { ctx.Report.Skip("kill switch on"); return Task.CompletedTask; }));

        await runner.RunScheduledAsync(CancellationToken.None);

        Assert.Equal(MaintenanceTaskOutcomes.Skipped, h.State.Tasks["radar"].LastOutcome);
        Assert.Equal(3, h.State.Tasks["radar"].ConsecutiveFailures);
        Assert.Equal(OpsEventSeverity.Info, h.Completed().Severity);
        Assert.False(h.CompletedDetails().TryGetProperty("escalated", out _));
    }

    [Fact]
    public async Task A_dated_run_leaves_the_cadence_bookkeeping_as_it_was()
    {
        var h = new MaintenanceRunHarness(SixUtc);
        var previous = MaintenanceRunHarness.Settled("aggregate", TwoUtc) with
        {
            LastOutcome = MaintenanceTaskOutcomes.Failed,
            ConsecutiveFailures = 2,
            LastSucceededAt = TwoUtc.AddHours(-24),
            SettledPeriodStart = TwoUtc.AddHours(-24),
        };
        h.State.Tasks["aggregate"] = previous;
        var runner = h.Runner(h.Fake("aggregate", MaintenanceCadence.EveryRun, date: true));

        await runner.RunRequestedAsync(new RequestedMaintenanceRun("run-d", "admin@example.com", new[] { "aggregate" },
            new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc)), CancellationToken.None);

        var row = h.State.Tasks["aggregate"];
        Assert.Equal(MaintenanceTaskOutcomes.Succeeded, row.LastOutcome);
        Assert.Equal("run-d", row.LastRunId);
        Assert.Equal(previous.ConsecutiveFailures, row.ConsecutiveFailures);
        Assert.Equal(previous.LastSucceededAt, row.LastSucceededAt);
        Assert.Equal(previous.SettledPeriodStart, row.SettledPeriodStart);
    }

    [Fact]
    public async Task A_redelivered_request_does_not_run_what_it_already_ran()
    {
        // The host redelivers a message whose run it lost; the tasks done in the first delivery carry its run id.
        var h = new MaintenanceRunHarness(SixUtc);
        h.State.Tasks["first"] = MaintenanceRunHarness.Settled("first", TwoUtc) with { LastRunId = "run-r" };
        var runner = h.Runner(h.Fake("first", MaintenanceCadence.EveryRun), h.Fake("second", MaintenanceCadence.EveryRun));

        await runner.RunRequestedAsync(new RequestedMaintenanceRun("run-r", "admin@example.com", null, null), CancellationToken.None);

        Assert.Equal(new[] { "second" }, h.Ran);
        Assert.Equal(new[] { "first" }, Strings(h.CompletedDetails(), "notDue"));
    }

    [Fact]
    public async Task A_task_the_stop_signal_interrupts_is_deferred_and_keeps_its_state()
    {
        var h = new MaintenanceRunHarness(SixUtc);
        h.State.Tasks["long"] = MaintenanceRunHarness.Settled("long", TwoUtc);
        using var shutdown = new CancellationTokenSource();
        var runner = h.Runner(h.Fake("long", MaintenanceCadence.EveryRun, ctx =>
        {
            shutdown.Cancel();
            ctx.Stopping.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }));

        await runner.RunScheduledAsync(shutdown.Token);

        Assert.Equal(new[] { "long" }, Strings(h.CompletedDetails(), "deferred"));
        Assert.Empty(h.CompletedDetails().GetProperty("failed").EnumerateObject());
        Assert.Equal(MaintenanceRunHarness.Settled("long", TwoUtc), h.State.Tasks["long"]);
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────────

    private static MaintenanceTaskStateRow Settled(string name, DateTimeOffset period) => MaintenanceRunHarness.Settled(name, period);

    private static string[] Strings(JsonElement details, string property)
        => details.GetProperty(property).EnumerateArray().Select(e => e.GetString()!).ToArray();
}
