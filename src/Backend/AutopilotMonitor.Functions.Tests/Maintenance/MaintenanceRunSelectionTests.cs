using System;
using System.Collections.Generic;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared.Models;
using Xunit;
using N = AutopilotMonitor.Shared.Models.MaintenanceTaskNames;

namespace AutopilotMonitor.Functions.Tests.Maintenance;

/// <summary>What <c>POST maintenance/trigger</c> accepts as a selection and a date (D-460), and what it refuses with a hint.</summary>
public class MaintenanceRunSelectionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 9, 30, 0, TimeSpan.Zero);

    private static MaintenanceRunSelection Resolve(List<string>? tasks = null, bool all = false, string? date = null)
        => MaintenanceRunSelection.Resolve(new TriggerMaintenanceRequest { Tasks = tasks, All = all, Date = date }, Now);

    [Fact]
    public void No_body_runs_every_task()
    {
        var selection = MaintenanceRunSelection.Resolve(null, Now);

        Assert.Null(selection.Error);
        Assert.Null(selection.Tasks);
        Assert.Equal(MaintenanceTaskNames.All, selection.Resolved);
    }

    [Fact]
    public void All_runs_every_task_the_on_request_ones_included()
    {
        var selection = Resolve(all: true);

        Assert.Null(selection.Error);
        Assert.Null(selection.Tasks);
        Assert.Contains(N.SessionIndexBackfill, selection.Resolved);
    }

    [Fact]
    public void Named_tasks_come_back_in_catalog_order_once()
    {
        var selection = Resolve(new List<string> { N.PlatformStats, N.EnsureTables, N.PlatformStats });

        Assert.Null(selection.Error);
        Assert.Equal(new[] { N.EnsureTables, N.PlatformStats }, selection.Tasks);
        Assert.Equal(selection.Tasks, selection.Resolved);
    }

    [Fact]
    public void Tasks_and_all_together_are_refused()
        => Assert.Equal("Name tasks or set all, not both.", Resolve(new List<string> { N.EnsureTables }, all: true).Error);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_body_without_tasks_or_all_is_refused_with_the_valid_names(bool emptyList)
    {
        var selection = Resolve(emptyList ? new List<string>() : null);

        Assert.NotNull(selection.Error);
        Assert.Contains(N.AggregateMetrics, selection.Hint);
    }

    [Fact]
    public void An_unknown_task_is_refused_by_name()
    {
        var selection = Resolve(new List<string> { N.EnsureTables, "ghostIndexCleanup" });

        Assert.Equal("Unknown maintenance task: ghostIndexCleanup.", selection.Error);
        Assert.Contains(N.EnsureTables, selection.Hint);
    }

    [Fact]
    public void A_date_reaches_a_run_with_a_task_that_takes_one()
    {
        var selection = Resolve(new List<string> { N.AggregateMetrics, N.UsageData }, date: "2026-12-01");

        Assert.Null(selection.Error);
        Assert.Equal(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), selection.TargetDate);
        Assert.Equal(DateTimeKind.Utc, selection.TargetDate!.Value.Kind);
    }

    [Fact]
    public void A_date_with_every_task_is_accepted()
        => Assert.Null(Resolve(all: true, date: "2026-11-01").Error);

    [Theory]
    [InlineData("2026-12-02")]
    [InlineData("2026-12-03")]
    public void Today_or_a_later_day_is_refused(string date)
        => Assert.StartsWith("The date must be yesterday or earlier", Resolve(new List<string> { N.AggregateMetrics }, date: date).Error);

    [Theory]
    [InlineData("2026-1-5")]
    [InlineData("01.12.2026")]
    [InlineData("2026-12-01T00:00:00Z")]
    [InlineData("")]
    public void A_date_that_is_not_yyyy_MM_dd_is_refused(string date)
        => Assert.Equal("Invalid date. Use yyyy-MM-dd.", Resolve(new List<string> { N.AggregateMetrics }, date: date).Error);

    [Fact]
    public void A_date_for_tasks_that_take_none_is_refused_with_the_ones_that_do()
    {
        var selection = Resolve(new List<string> { N.UsageData }, date: "2026-12-01");

        Assert.Equal("None of the selected tasks takes a date.", selection.Error);
        Assert.Equal($"Tasks that take a date: {N.AggregateMetrics}, {N.RuleRegressionRadar}, {N.TimeAttribution}, {N.VerdictCalibrationRadar}.", selection.Hint);
    }
}
