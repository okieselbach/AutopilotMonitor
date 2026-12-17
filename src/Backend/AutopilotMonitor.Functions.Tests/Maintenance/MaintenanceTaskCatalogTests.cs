using System;
using System.Collections.Generic;
using System.Linq;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared.Models;
using Xunit;
using N = AutopilotMonitor.Shared.Models.MaintenanceTaskNames;

namespace AutopilotMonitor.Functions.Tests.Maintenance;

/// <summary>
/// Invariants of the maintenance catalog (D-460) and the cadences other text relies on: the customer docs, D-458, the
/// health markers and the public figures name them, so a change here must be a decision, not an accident.
/// </summary>
public class MaintenanceTaskCatalogTests
{
    private static MaintenanceTaskDefinition Def(string name) => MaintenanceTaskCatalog.Find(name)!;

    [Fact]
    public void The_catalog_holds_every_shared_task_name_once_in_run_order()
        => Assert.Equal(MaintenanceTaskNames.All, MaintenanceTaskCatalog.Definitions.Select(d => d.Name));

    [Fact]
    public void Every_task_has_a_known_group_and_a_one_line_description()
    {
        foreach (var definition in MaintenanceTaskCatalog.Definitions)
        {
            Assert.Contains(definition.Group, MaintenanceTaskGroups.All);
            Assert.False(string.IsNullOrWhiteSpace(definition.Description), definition.Name);
            Assert.True(definition.Description.Length <= 160, $"{definition.Name}: the description is the portal's one line");
            Assert.EndsWith(".", definition.Description);
        }
    }

    [Fact]
    public void Every_scheduled_period_divides_a_day_into_timer_ticks()
    {
        foreach (var cadence in MaintenanceTaskCatalog.Definitions.Select(d => d.Cadence).Where(c => c.Scheduled))
        {
            var hours = cadence.PeriodHours!.Value;
            Assert.Equal(0, hours % MaintenanceCadence.TimerIntervalHours);
            Assert.Equal(0, 24 % hours);
            Assert.Equal(0, cadence.AnchorHourUtc % MaintenanceCadence.TimerIntervalHours);
            Assert.InRange(cadence.AnchorHourUtc, 0, hours - 1);
        }
    }

    [Fact]
    public void Only_the_day_based_tasks_take_a_date()
        => Assert.Equal(
            new[] { N.AggregateMetrics, N.RuleRegressionRadar, N.TimeAttribution, N.VerdictCalibrationRadar },
            MaintenanceTaskCatalog.Definitions.Where(d => d.AcceptsDate).Select(d => d.Name));

    [Fact]
    public void The_window_sweeps_share_one_cadence_and_the_session_window()
    {
        Assert.Equal(
            new[] { N.TimeAttribution, N.DeviceJourneys, N.VerdictCalibration, N.VerdictCalibrationRadar },
            MaintenanceTaskCatalog.Definitions.Where(d => d.UsesSweepWindow).Select(d => d.Name));
        // verdictCalibration reads the device chains deviceJourneys merges: same cadence, so one never runs without the other.
        Assert.Equal(Def(N.DeviceJourneys).Cadence, Def(N.VerdictCalibration).Cadence);
    }

    [Theory]
    [InlineData(N.AggregateMetrics, N.RuleRegressionRadar)]
    [InlineData(N.DeviceJourneys, N.VerdictCalibration)]
    [InlineData(N.VerdictCalibration, N.VerdictCalibrationRadar)]
    // The peer benchmark reads the breakdowns and the device chains these sweeps heal.
    [InlineData(N.TimeAttribution, N.PeerBenchmark)]
    [InlineData(N.DeviceJourneys, N.PeerBenchmark)]
    public void A_task_runs_after_the_one_whose_output_it_reads(string writer, string reader)
    {
        var order = MaintenanceTaskNames.All.ToList();
        Assert.True(order.IndexOf(writer) < order.IndexOf(reader), $"{writer} must run before {reader}");
    }

    public static IEnumerable<object[]> PinnedCadences() => new[]
    {
        // Customer docs: Graph access is re-checked "about every 2 hours".
        new object[] { N.GraphAccessRecheck, MaintenanceCadence.EveryRun },
        // D-458: leftovers and stale evidence go in the next run.
        new object[] { N.IdentityLeftovers, MaintenanceCadence.EveryRun },
        new object[] { N.RenameEvidence, MaintenanceCadence.EveryRun },
        // The PushDeviceInventory health marker expects the push retention every run.
        new object[] { N.PushRetention, MaintenanceCadence.EveryRun },
        // The confirmation mail and the confirm page: an unconfirmed request "is deleted after 48 hours".
        new object[] { N.EmailUpdates, MaintenanceCadence.EveryRun },
        // The public platform figures move in two-hour steps.
        new object[] { N.PlatformStats, MaintenanceCadence.EveryRun },
        // The health marker: a refused AI client reaches the operator with the next run.
        new object[] { N.AiClientRefusals, MaintenanceCadence.EveryRun },
        // The rules docs: regressions are checked "once a day".
        new object[] { N.RuleRegressionRadar, MaintenanceTaskCatalog.Daily },
        // The peer benchmark section says "Updated daily".
        new object[] { N.PeerBenchmark, MaintenanceTaskCatalog.Daily },
        // Decided with the catalog: the analyses and the app-version radar every 4 hours from 02:00.
        new object[] { N.AppVersionRadar, MaintenanceTaskCatalog.EveryFourHours },
        new object[] { N.TimeAttribution, MaintenanceTaskCatalog.EveryFourHours },
        new object[] { N.DeviceJourneys, MaintenanceTaskCatalog.EveryFourHours },
        new object[] { N.VerdictCalibration, MaintenanceTaskCatalog.EveryFourHours },
        // The hourly session sweep does the same; the other three have timers of their own or are repairs.
        new object[] { N.StalledSessions, MaintenanceCadence.OnRequest },
        new object[] { N.OrphanSweep, MaintenanceCadence.OnRequest },
        new object[] { N.SignalRQuota, MaintenanceCadence.OnRequest },
        new object[] { N.SessionIndexBackfill, MaintenanceCadence.OnRequest },
    };

    [Theory]
    [MemberData(nameof(PinnedCadences))]
    public void Cadences_that_text_outside_the_code_relies_on_stay_put(string task, MaintenanceCadence expected)
        => Assert.Equal(expected, Def(task).Cadence);

    [Fact]
    public void The_daily_and_four_hourly_periods_start_clear_of_the_session_deletion_and_backup_hours()
    {
        // SessionDeletionMaintenanceFunction runs at 00 and 12 UTC, CriticalTableBackupTimerFunction at 04: the heavy
        // maintenance runs keep off their ticks.
        var busy = new[] { 0, 4, 12 };
        foreach (var cadence in new[] { MaintenanceTaskCatalog.Daily, MaintenanceTaskCatalog.EveryFourHours })
            for (var hour = cadence.AnchorHourUtc; hour < 24; hour += cadence.PeriodHours!.Value)
                Assert.DoesNotContain(hour, busy);
    }

    [Fact]
    public void Binding_gives_every_catalog_task_a_body()
    {
        // The bodies only reach the services when they run, so the binding itself needs none.
        var bound = MaintenanceTaskCatalog.Bind(new MaintenanceTaskServices(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!));

        Assert.Equal(MaintenanceTaskNames.All, bound.Tasks.Select(t => t.Name));
        Assert.All(bound.Tasks, t => Assert.Same(MaintenanceTaskCatalog.Find(t.Name), t.Definition));
    }

    [Fact]
    public void Finding_an_unknown_task_gives_nothing()
    {
        Assert.Null(MaintenanceTaskCatalog.Find("ghostIndexCleanup"));
        Assert.Null(MaintenanceTaskCatalog.Find(null));
    }
}
