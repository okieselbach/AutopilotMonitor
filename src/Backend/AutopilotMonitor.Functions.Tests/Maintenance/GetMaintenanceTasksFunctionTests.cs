using System;
using System.Collections.Generic;
using System.Linq;
using AutopilotMonitor.Functions.Functions.Admin;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared.Models;
using Xunit;
using N = AutopilotMonitor.Shared.Models.MaintenanceTaskNames;

namespace AutopilotMonitor.Functions.Tests.Maintenance;

/// <summary>
/// The overview of <c>GET maintenance/tasks</c> (D-460): tasks that never ran, a run in progress, an interrupted run, and
/// a skipped request only while nothing ran after it.
/// </summary>
public class GetMaintenanceTasksFunctionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 7, 30, 0, TimeSpan.Zero);

    private static readonly IReadOnlyDictionary<string, MaintenanceTaskStateRow> NoState = new Dictionary<string, MaintenanceTaskStateRow>();

    private static MaintenanceRunStateRow Run(string runId, DateTimeOffset started, string? current = null, DateTimeOffset? finished = null)
        => new(runId, "admin@example.com", new[] { N.PlatformStats }, started, current, finished);

    [Fact]
    public void Tasks_that_never_ran_are_due_at_the_next_tick_unless_they_run_only_on_request()
    {
        var response = GetMaintenanceTasksFunction.Build(MaintenanceTaskCatalog.Definitions, NoState, null, null, false, Now);

        Assert.Equal(MaintenanceTaskNames.All, response.Tasks.Select(t => t.Name));
        var platformStats = response.Tasks.Single(t => t.Name == N.PlatformStats);
        Assert.Equal(new DateTime(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc), platformStats.NextDueAt);
        Assert.Equal(2, platformStats.PeriodHours);
        Assert.Null(platformStats.LastRun);
        var backfill = response.Tasks.Single(t => t.Name == N.SessionIndexBackfill);
        Assert.Null(backfill.NextDueAt);
        Assert.Null(backfill.PeriodHours);
        Assert.True(response.Tasks.Single(t => t.Name == N.AggregateMetrics).AcceptsDate);
        Assert.Null(response.LastRun);
        Assert.Null(response.LastSkipped);
    }

    [Fact]
    public void A_task_that_ran_shows_its_last_run_and_its_next_period()
    {
        var settled = new DateTimeOffset(2026, 12, 2, 2, 0, 0, TimeSpan.Zero);
        var states = new Dictionary<string, MaintenanceTaskStateRow>
        {
            [N.TimeAttribution] = new(N.TimeAttribution, "run-1", "Timer", settled, 95_000, MaintenanceTaskOutcomes.Partial,
                "sessions 410; 1 failed: day 2026-11-30: timeout", null, settled.AddHours(-4), settled.AddHours(-4), 2),
        };

        var task = GetMaintenanceTasksFunction.Build(MaintenanceTaskCatalog.Definitions, states, null, null, false, Now)
            .Tasks.Single(t => t.Name == N.TimeAttribution);

        Assert.Equal(MaintenanceTaskOutcomes.Partial, task.LastRun!.Outcome);
        Assert.Equal(95_000, task.LastRun.DurationMs);
        Assert.StartsWith("sessions 410", task.LastRun.Summary);
        Assert.Equal(2, task.ConsecutiveFailures);
        Assert.Equal(settled.AddHours(-4).UtcDateTime, task.LastSucceededAt);
        // Settled for the 22:00 period only: the 06:00 one is still open, so the next tick runs it.
        Assert.Equal(new DateTime(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc), task.NextDueAt);
    }

    [Fact]
    public void A_run_without_a_finish_is_in_progress_while_the_lease_is_held_and_interrupted_once_it_is_not()
    {
        var last = Run("run-2", Now.AddMinutes(-3), current: N.DeviceJourneys);

        var active = GetMaintenanceTasksFunction.Build(MaintenanceTaskCatalog.Definitions, NoState, last, null, true, Now);
        var gone = GetMaintenanceTasksFunction.Build(MaintenanceTaskCatalog.Definitions, NoState, last, null, false, Now);

        Assert.True(active.RunActive);
        Assert.False(active.LastRun!.Interrupted);
        Assert.Equal(N.DeviceJourneys, active.LastRun.CurrentTask);
        Assert.True(gone.LastRun!.Interrupted);
    }

    [Fact]
    public void A_run_that_started_after_the_lease_probe_is_running_not_interrupted()
    {
        // The overview probes the lease first and reads the rows after it; a run can start in between.
        var started = Run("run-new", Now.AddSeconds(1), current: N.EnsureTables);

        var response = GetMaintenanceTasksFunction.Build(MaintenanceTaskCatalog.Definitions, NoState, started, null, false, Now);

        Assert.True(response.RunActive);
        Assert.False(response.LastRun!.Interrupted);
    }

    [Fact]
    public void A_finished_run_is_not_interrupted()
    {
        var last = Run("run-3", Now.AddMinutes(-10), finished: Now.AddMinutes(-4));

        var response = GetMaintenanceTasksFunction.Build(MaintenanceTaskCatalog.Definitions, NoState, last, null, false, Now);

        Assert.False(response.LastRun!.Interrupted);
        Assert.Equal(Now.AddMinutes(-4).UtcDateTime, response.LastRun.FinishedAt);
    }

    [Fact]
    public void A_skipped_request_shows_only_while_no_run_started_after_it()
    {
        var skipped = Run("run-skipped", Now.AddMinutes(-5));

        var newer = GetMaintenanceTasksFunction.Build(MaintenanceTaskCatalog.Definitions, NoState,
            Run("run-before", Now.AddMinutes(-20), finished: Now.AddMinutes(-15)), skipped, false, Now);
        var older = GetMaintenanceTasksFunction.Build(MaintenanceTaskCatalog.Definitions, NoState,
            Run("run-after", Now.AddMinutes(-2), finished: Now.AddMinutes(-1)), skipped, false, Now);

        Assert.Equal("run-skipped", newer.LastSkipped!.RunId);
        Assert.False(newer.LastSkipped.Interrupted);
        Assert.Null(older.LastSkipped);
    }
}
