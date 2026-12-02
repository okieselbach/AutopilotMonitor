using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Backup;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Azure.Storage.Blobs.Specialized;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.Maintenance;

/// <summary>
/// A maintenance runner over fake tasks (<see cref="Fake"/> records what ran), an in-memory state store, the real gate
/// over a stubbed lease, real ops events into a list, and a clock the tasks can move.
/// </summary>
internal sealed class MaintenanceRunHarness
{
    public MaintenanceRunHarness(DateTimeOffset now)
    {
        Time = new TestTimeProvider(now);
        LockStore = new Mock<MaintenanceRunLockStore>(new SessionDeletionMaintenanceFunctionTests.MaintenanceBlobStub());
        LockStore.Setup(l => l.AcquireLeaseAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Mock<BlobLeaseClient>().Object);

        var opsRepo = new Mock<IOpsEventRepository>();
        opsRepo.Setup(r => r.SaveOpsEventAsync(It.IsAny<OpsEventEntry>()))
            .Returns<OpsEventEntry>(e => { lock (Events) Events.Add(e); return Task.CompletedTask; });
        var adminConfig = new Mock<AdminConfigurationService>(
            Mock.Of<IConfigRepository>(), NullLogger<AdminConfigurationService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        Ops = new OpsEventService(opsRepo.Object, NullLogger<OpsEventService>.Instance,
            TestNotifications.InertOpsAlertDispatch(adminConfig.Object));
    }

    public TestTimeProvider Time { get; }
    public MemoryMaintenanceStateStore State { get; } = new();
    public List<OpsEventEntry> Events { get; } = new();
    public List<string> Ran { get; } = new();
    public List<DateTime> WindowLastDays { get; } = new();
    public int WindowLoads => WindowLastDays.Count;
    public Func<DateTime, Task<List<SessionSummary>>> LoadWindow { get; init; } =
        _ => Task.FromResult(new List<SessionSummary> { new(), new() });
    public Mock<MaintenanceRunLockStore> LockStore { get; }
    public OpsEventService Ops { get; }

    public static MaintenanceTaskStateRow Settled(string name, DateTimeOffset period) => new(
        name, "earlier", MaintenanceRunner.TimerTrigger, period, 10, MaintenanceTaskOutcomes.Succeeded, null, null, period, period, 0);

    public void HoldLease() =>
        LockStore.Setup(l => l.AcquireLeaseAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new LeaseHeldException("held", new Exception("409")));

    public MaintenanceTask Fake(string name, MaintenanceCadence cadence, Func<MaintenanceTaskContext, Task>? body = null,
        bool window = false, bool date = false)
        => new(new MaintenanceTaskDefinition(name, MaintenanceTaskGroups.Checks, "A test task.", cadence, window, date), async ctx =>
        {
            Ran.Add(name);
            if (body != null)
                await body(ctx);
        });

    public MaintenanceRunner Runner(params MaintenanceTask[] tasks)
        => Runner(new MaintenanceRunGate(LockStore.Object, Ops, NullLogger<MaintenanceRunGate>.Instance), tasks);

    public MaintenanceRunner Runner(MaintenanceRunGate gate, params MaintenanceTask[] tasks)
        => new(new MaintenanceTaskSet(tasks, day => { WindowLastDays.Add(day); return LoadWindow(day); }),
            State, gate, Ops, NullLogger<MaintenanceRunner>.Instance, Time);

    public OpsEventEntry Completed() => Events.Last(e => e.EventType == OpsEventTypes.MaintenanceCompleted);

    public JsonElement CompletedDetails() => JsonDocument.Parse(Completed().Details!).RootElement;
}

/// <summary>The task state in memory; reads and writes can be made to fail.</summary>
internal sealed class MemoryMaintenanceStateStore : IMaintenanceTaskStateStore
{
    public Dictionary<string, MaintenanceTaskStateRow> Tasks { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, MaintenanceRunStateRow> Runs { get; } = new(StringComparer.Ordinal);
    public bool FailReads { get; set; }
    public bool FailWrites { get; set; }

    public Task<IReadOnlyDictionary<string, MaintenanceTaskStateRow>> GetTasksAsync()
        => FailReads
            ? throw new InvalidOperationException("state unreadable")
            : Task.FromResult<IReadOnlyDictionary<string, MaintenanceTaskStateRow>>(new Dictionary<string, MaintenanceTaskStateRow>(Tasks));

    public Task SaveTaskAsync(MaintenanceTaskStateRow row)
    {
        if (FailWrites) throw new InvalidOperationException("state not writable");
        Tasks[row.Name] = row;
        return Task.CompletedTask;
    }

    public Task DeleteTaskAsync(string name)
    {
        Tasks.Remove(name);
        return Task.CompletedTask;
    }

    public Task<MaintenanceRunStateRow?> GetRunAsync(string key)
        => Task.FromResult(Runs.TryGetValue(key, out var row) ? row : null);

    public Task SaveRunAsync(string key, MaintenanceRunStateRow row)
    {
        if (FailWrites) throw new InvalidOperationException("state not writable");
        Runs[key] = row;
        return Task.CompletedTask;
    }
}
