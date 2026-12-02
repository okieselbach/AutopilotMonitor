using System;
using System.Collections.Generic;
using System.Linq;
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
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Single-flight of the platform maintenance run: the 2h timer and a requested run enter through one gate, so a second
/// run is skipped instead of working on the same tables in parallel — a skip never looks like an active run, and the
/// probe that answers 409 only reads the lease (D-460).
/// </summary>
public class MaintenanceRunGateTests
{
    private static readonly string[] Due = { MaintenanceRunner.RequestedDue };

    private sealed class Harness
    {
        public Mock<MaintenanceRunLockStore> LockStore { get; }
        public Mock<BlobLeaseClient> Lease { get; } = new();
        public List<OpsEventEntry> OpsEvents { get; } = new();
        public MaintenanceRunGate Sut { get; }

        public Harness()
        {
            LockStore = new Mock<MaintenanceRunLockStore>(new SessionDeletionMaintenanceFunctionTests.MaintenanceBlobStub());
            LockStore.Setup(l => l.AcquireLeaseAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Lease.Object);

            var opsRepo = new Mock<IOpsEventRepository>();
            opsRepo.Setup(r => r.SaveOpsEventAsync(It.IsAny<OpsEventEntry>()))
                .Returns<OpsEventEntry>(e => { lock (OpsEvents) OpsEvents.Add(e); return Task.CompletedTask; });
            var adminConfig = new Mock<AdminConfigurationService>(
                Mock.Of<IConfigRepository>(), NullLogger<AdminConfigurationService>.Instance, new MemoryCache(new MemoryCacheOptions()));
            var opsService = new OpsEventService(opsRepo.Object, NullLogger<OpsEventService>.Instance,
                TestNotifications.InertOpsAlertDispatch(adminConfig.Object));

            Sut = new MaintenanceRunGate(LockStore.Object, opsService, NullLogger<MaintenanceRunGate>.Instance);
        }

        public IEnumerable<string> EventTypes => OpsEvents.Select(e => e.EventType);

        public void HoldLease() =>
            LockStore.Setup(l => l.AcquireLeaseAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new LeaseHeldException("held", new Exception("409")));
    }

    [Fact]
    public async Task A_held_lease_skips_the_run_and_never_reports_it_as_started()
    {
        var h = new Harness();
        h.HoldLease();
        var ran = false;

        var result = await h.Sut.RunExclusiveAsync("Timer", "run-1", Due, _ => { ran = true; return Task.CompletedTask; });

        Assert.False(result);
        Assert.False(ran);
        Assert.Equal(new[] { OpsEventTypes.MaintenanceSkippedLocked }, h.EventTypes);
    }

    [Fact]
    public async Task Started_and_SkippedLocked_name_the_run_and_what_it_asked_for()
    {
        var h = new Harness();
        await h.Sut.RunExclusiveAsync("admin@example.com", "run-started", new[] { "aggregateMetrics", "platformStats" }, _ => Task.CompletedTask);
        h.HoldLease();
        await h.Sut.RunExclusiveAsync("Timer", "run-skipped", Due, _ => Task.CompletedTask);

        var started = h.OpsEvents.Single(e => e.EventType == OpsEventTypes.MaintenanceStarted);
        Assert.Contains("\"runId\":\"run-started\"", started.Details);
        Assert.Contains("\"requested\":[\"aggregateMetrics\",\"platformStats\"]", started.Details);
        var skipped = h.OpsEvents.Single(e => e.EventType == OpsEventTypes.MaintenanceSkippedLocked);
        Assert.Contains("\"runId\":\"run-skipped\"", skipped.Details);
        Assert.Contains("\"requested\":[\"due\"]", skipped.Details);
    }

    [Fact]
    public async Task Started_is_written_under_the_lease_before_the_body_and_the_lease_is_released_last()
    {
        var h = new Harness();
        var order = new List<string>();
        h.Lease.Setup(l => l.ReleaseAsync(It.IsAny<Azure.RequestConditions>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("release"))
            .ReturnsAsync(Mock.Of<Azure.Response<Azure.Storage.Blobs.Models.ReleasedObjectInfo>>());

        var result = await h.Sut.RunExclusiveAsync("admin@example.com", "run-1", Due, leaseLost =>
        {
            order.Add($"body after [{string.Join(",", h.EventTypes)}], lease lost: {leaseLost.IsCancellationRequested}");
            return Task.CompletedTask;
        });

        Assert.True(result);
        Assert.Equal(new[] { $"body after [{OpsEventTypes.MaintenanceStarted}], lease lost: False", "release" }, order);
    }

    [Fact]
    public async Task The_lease_is_released_when_the_body_throws()
    {
        var h = new Harness();
        var released = false;
        h.Lease.Setup(l => l.ReleaseAsync(It.IsAny<Azure.RequestConditions>(), It.IsAny<CancellationToken>()))
            .Callback(() => released = true)
            .ReturnsAsync(Mock.Of<Azure.Response<Azure.Storage.Blobs.Models.ReleasedObjectInfo>>());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.Sut.RunExclusiveAsync("Timer", "run-1", Due, _ => throw new InvalidOperationException("boom")));

        Assert.True(released);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_probe_reads_the_lease_and_never_takes_it(bool leased)
    {
        // Taking the lease to look would push a timer run that starts in that moment aside (D-460).
        var h = new Harness();
        h.LockStore.Setup(l => l.IsLeasedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(leased);

        Assert.Equal(leased, await h.Sut.IsRunActiveAsync());

        h.LockStore.Verify(l => l.AcquireLeaseAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(h.OpsEvents);
    }
}
