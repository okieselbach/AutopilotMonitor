using System;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Functions.Tests.Storage;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using Xunit;

namespace AutopilotMonitor.Functions.Tests.Maintenance;

/// <summary>
/// The maintenance task state (D-460) against the table store on Azurite and against the in-memory double the runner
/// tests use: both rows of each theory must agree, which is what makes the runner tests' answers worth anything.
/// </summary>
[Trait("Category", Azurite.Category)]
public class MaintenanceTaskStateStoreContractTests
{
    private static readonly DateTimeOffset Started = new(2026, 12, 2, 6, 0, 1, 250, TimeSpan.Zero);

    private static MaintenanceTaskStateRow Row(string name, string outcome = MaintenanceTaskOutcomes.Failed, string? error = "boom") => new(
        name, "run-1", "admin@example.com", Started, 95_123, outcome, "sessions 410; 1 failed: day 2026-11-30: timeout", error,
        Started.AddHours(-4), Started.AddHours(-4).AddSeconds(-1), 2);

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_task_row_comes_back_with_every_field(string store)
    {
        await using var f = await Fixture.CreateAsync(store);

        await f.Store.SaveTaskAsync(Row("timeAttribution"));

        Assert.Equal(Row("timeAttribution"), (await f.Store.GetTasksAsync())["timeAttribution"]);
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Saving_a_task_replaces_its_row_so_a_cleared_field_reads_empty(string store)
    {
        await using var f = await Fixture.CreateAsync(store);
        await f.Store.SaveTaskAsync(Row("usageData"));

        var succeeded = Row("usageData", MaintenanceTaskOutcomes.Succeeded, error: null) with
        {
            LastSummary = null,
            LastSucceededAt = null,
            SettledPeriodStart = null,
            ConsecutiveFailures = 0,
        };
        await f.Store.SaveTaskAsync(succeeded);

        Assert.Equal(succeeded, (await f.Store.GetTasksAsync())["usageData"]);
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Deleting_a_task_removes_it_and_deleting_a_missing_one_is_quiet(string store)
    {
        await using var f = await Fixture.CreateAsync(store);
        await f.Store.SaveTaskAsync(Row("retired"));

        await f.Store.DeleteTaskAsync("retired");
        await f.Store.DeleteTaskAsync("neverThere");

        Assert.Empty(await f.Store.GetTasksAsync());
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Run_rows_come_back_under_their_key_and_stay_out_of_the_task_list(string store)
    {
        await using var f = await Fixture.CreateAsync(store);
        var last = new MaintenanceRunStateRow("run-1", "Timer", new[] { "due" }, Started, "deviceJourneys", null);
        var skipped = new MaintenanceRunStateRow("run-2", "admin@example.com", new[] { "aggregateMetrics", "platformStats" }, Started.AddMinutes(1), null, null);

        await f.Store.SaveRunAsync(IMaintenanceTaskStateStore.LastRun, last);
        await f.Store.SaveRunAsync(IMaintenanceTaskStateStore.LastSkipped, skipped);
        await f.Store.SaveRunAsync(IMaintenanceTaskStateStore.LastRun, last with { CurrentTask = null, FinishedAt = Started.AddMinutes(6) });

        var readLast = await f.Store.GetRunAsync(IMaintenanceTaskStateStore.LastRun);
        Assert.Equal("run-1", readLast!.RunId);
        Assert.Null(readLast.CurrentTask);
        Assert.Equal(Started.AddMinutes(6), readLast.FinishedAt);
        var readSkipped = await f.Store.GetRunAsync(IMaintenanceTaskStateStore.LastSkipped);
        Assert.Equal(new[] { "aggregateMetrics", "platformStats" }, readSkipped!.Requested);
        Assert.Empty(await f.Store.GetTasksAsync());
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_run_row_never_written_reads_as_nothing(string store)
    {
        await using var f = await Fixture.CreateAsync(store);

        Assert.Null(await f.Store.GetRunAsync(IMaintenanceTaskStateStore.LastSkipped));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly AzuriteTables? _tables;

        private Fixture(IMaintenanceTaskStateStore store, AzuriteTables? tables)
        {
            Store = store;
            _tables = tables;
        }

        public IMaintenanceTaskStateStore Store { get; }

        public static async Task<Fixture> CreateAsync(string store)
        {
            if (store == Azurite.Memory)
                return new Fixture(new MemoryMaintenanceStateStore(), null);
            var tables = await AzuriteTables.CreateAsync(new[] { Constants.TableNames.MaintenanceTaskState });
            return new Fixture(new TableMaintenanceTaskStateStore(tables[Constants.TableNames.MaintenanceTaskState]), tables);
        }

        public ValueTask DisposeAsync() => _tables?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
