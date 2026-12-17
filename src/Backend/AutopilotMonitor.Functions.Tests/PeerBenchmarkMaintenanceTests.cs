using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The maintenance task around the two steps: who takes part, which rows it removes, and that a failed
/// read of the exclusion list stops it before anything is written.
/// </summary>
public class PeerBenchmarkMaintenanceTests
{
    private static readonly DateTime Now = new(2026, 12, 17, 3, 0, 0, DateTimeKind.Utc);

    private sealed class FakeRepository : IPeerBenchmarkRepository
    {
        public List<SessionSummary> Sessions { get; } = new();
        public HashSet<string> Excluded { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ViewOnly { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, PeerBenchmarkTenantStats> Stats { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, PeerBenchmarkTenantResult> Results { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool ExcludedReadFails { get; set; }
        public bool ViewOnlyReadFails { get; set; }
        public string? BreakdownReadFailsFor { get; set; }
        public int Writes { get; private set; }

        public Task<List<SessionSummary>> GetSessionsSinceAsync(DateTime sinceUtc, CancellationToken cancellationToken)
            => Task.FromResult(Sessions.Where(s => s.StartedAt >= sinceUtc).ToList());

        public Task<List<SessionTimeBreakdown>> GetTimeBreakdownsSinceAsync(string tenantId, DateTime sinceUtc, CancellationToken cancellationToken)
            => tenantId == BreakdownReadFailsFor
                ? throw new InvalidOperationException("storage unavailable")
                : Task.FromResult(new List<SessionTimeBreakdown>());

        public Task<List<AppInstallSummary>> GetAppInstallsSinceAsync(string tenantId, DateTime sinceUtc, CancellationToken cancellationToken)
            => Task.FromResult(new List<AppInstallSummary>());

        public Task<HashSet<string>> GetExcludedTenantIdsAsync(CancellationToken cancellationToken)
            => ExcludedReadFails ? throw new InvalidOperationException("storage unavailable") : Task.FromResult(new HashSet<string>(Excluded));

        public Task<HashSet<string>> GetViewOnlyTenantIdsAsync(CancellationToken cancellationToken)
            => ViewOnlyReadFails ? throw new InvalidOperationException("storage unavailable") : Task.FromResult(new HashSet<string>(ViewOnly));

        public Task SaveTenantStatsAsync(PeerBenchmarkTenantStats stats, CancellationToken cancellationToken)
        {
            Writes++;
            lock (Stats) Stats[stats.TenantId] = stats;
            return Task.CompletedTask;
        }

        public Task<List<PeerBenchmarkTenantStats>> GetAllTenantStatsAsync(CancellationToken cancellationToken)
            => Task.FromResult(Stats.Values.ToList());

        public Task SaveResultAsync(PeerBenchmarkTenantResult result, CancellationToken cancellationToken)
        {
            Writes++;
            Results[result.TenantId] = result;
            return Task.CompletedTask;
        }

        public Task<PeerBenchmarkTenantResult?> GetResultAsync(string tenantId, CancellationToken cancellationToken)
            => Task.FromResult(Results.TryGetValue(tenantId, out var r) ? r : null);

        public Task<HashSet<string>> GetStoredTenantIdsAsync(CancellationToken cancellationToken)
            => Task.FromResult(new HashSet<string>(Stats.Keys.Concat(Results.Keys), StringComparer.OrdinalIgnoreCase));

        public Task DeleteTenantAsync(string tenantId, CancellationToken cancellationToken)
        {
            Writes++;
            Stats.Remove(tenantId);
            Results.Remove(tenantId);
            return Task.CompletedTask;
        }
    }

    private readonly FakeRepository _repo = new();
    private readonly Mock<IOpsEventRepository> _opsEventRepo = new();

    private PeerBenchmarkMaintenance Sut()
    {
        var adminConfig = new Mock<AdminConfigurationService>(
            Mock.Of<IConfigRepository>(), NullLogger<AdminConfigurationService>.Instance, new MemoryCache(new MemoryCacheOptions()))
        { CallBase = false };
        var opsEvents = new OpsEventService(_opsEventRepo.Object, NullLogger<OpsEventService>.Instance, TestNotifications.InertOpsAlertDispatch(adminConfig.Object));
        var metrics = new Mock<IMetricsRepository>();
        metrics.Setup(m => m.GetDeviceHistoriesByTenantAsync(It.IsAny<string>())).ReturnsAsync(new List<DeviceHistory>());
        return new PeerBenchmarkMaintenance(_repo, metrics.Object, opsEvents, NullLogger<PeerBenchmarkMaintenance>.Instance, new TestTimeProvider(Now));
    }

    private void Enroll(string tenantId, int succeeded = 20, string manufacturer = "LENOVO", string model = "20XW00JEMZ")
    {
        for (var i = 0; i < succeeded; i++)
        {
            _repo.Sessions.Add(new SessionSummary
            {
                TenantId = tenantId, SessionId = $"{tenantId}-{i}", Status = SessionStatus.Succeeded, StartedAt = Now.AddDays(-1),
                DurationSeconds = 1800, Manufacturer = manufacturer, Model = model,
            });
        }
    }

    private static PeerBenchmarkTenantStats StaleStats(string tenantId) => new() { TenantId = tenantId, ComputedAtUtc = Now.AddDays(-1) };

    [Fact]
    public async Task An_excluded_tenant_loses_its_rows_and_counts_for_nobody()
    {
        for (var i = 0; i < 11; i++) Enroll($"t{i:00}");
        _repo.Excluded.Add("t00");
        _repo.Stats["t00"] = StaleStats("t00");
        _repo.Results["t00"] = new PeerBenchmarkTenantResult { TenantId = "t00" };
        var report = new MaintenanceTaskReporter();

        await Sut().RunAsync(report, "test", CancellationToken.None);

        Assert.False(_repo.Stats.ContainsKey("t00"));
        Assert.False(_repo.Results.ContainsKey("t00"));
        Assert.Equal(10, _repo.Results.Count);
        // Nine others remain for each of the ten: below the floor, so nobody is compared.
        Assert.All(_repo.Results.Values, r => Assert.Equal(PeerBenchmarkNotComparedReasons.TooFewOrganizations, Assert.Single(r.NotCompared).Reason));
        Assert.Equal(0, report.FailureCount);
    }

    [Fact]
    public async Task Without_exclusions_eleven_organizations_are_compared()
    {
        for (var i = 0; i < 11; i++) Enroll($"t{i:00}");

        await Sut().RunAsync(new MaintenanceTaskReporter(), "test", CancellationToken.None);

        Assert.Equal(11, _repo.Results.Count);
        Assert.All(_repo.Results.Values, r =>
        {
            Assert.Single(r.Groups);
            Assert.Equal(10, r.OtherOrganizations[PeerBenchmarkGroups.UserDriven]);
        });
        _opsEventRepo.Verify(r => r.SaveOpsEventAsync(It.Is<OpsEventEntry>(e => e.EventType == OpsEventTypes.PeerBenchmarkCompleted)), Times.Once);
    }

    [Fact]
    public async Task A_tenant_without_sessions_in_the_window_loses_its_rows()
    {
        Enroll("active");
        _repo.Stats["gone"] = StaleStats("gone");
        _repo.Results["gone"] = new PeerBenchmarkTenantResult { TenantId = "gone" };

        await Sut().RunAsync(new MaintenanceTaskReporter(), "test", CancellationToken.None);

        Assert.Equal(new[] { "active" }, _repo.Stats.Keys);
        Assert.Equal(new[] { "active" }, _repo.Results.Keys);
    }

    [Fact]
    public async Task A_failed_read_of_the_exclusion_list_fails_the_task_before_any_write()
    {
        Enroll("t");
        _repo.ExcludedReadFails = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => Sut().RunAsync(new MaintenanceTaskReporter(), "test", CancellationToken.None));

        Assert.Equal(0, _repo.Writes);
    }

    [Fact]
    public async Task A_view_only_tenant_is_computed_with_its_virtual_machines_and_counts_for_nobody()
    {
        for (var i = 0; i < 10; i++) Enroll($"t{i:00}");
        Enroll("demo", succeeded: 10, manufacturer: "Microsoft Corporation", model: "Virtual Machine");
        _repo.ViewOnly.Add("demo");
        var report = new MaintenanceTaskReporter();

        await Sut().RunAsync(report, "test", CancellationToken.None);

        Assert.True(_repo.Stats["demo"].ViewOnly);
        var demo = _repo.Results["demo"];
        Assert.True(demo.ViewOnly);
        Assert.Equal(0, demo.VirtualMachineEnrollments);
        Assert.Equal(10, Assert.Single(demo.Groups).OwnSucceeded);
        Assert.All(_repo.Results.Values.Where(r => r.TenantId != "demo"),
            r => Assert.Equal(PeerBenchmarkNotComparedReasons.TooFewOrganizations, Assert.Single(r.NotCompared).Reason));
        Assert.Equal(0, report.FailureCount);
    }

    [Fact]
    public async Task A_failed_read_of_the_view_only_list_fails_the_task_before_any_write()
    {
        Enroll("t");
        _repo.ViewOnlyReadFails = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => Sut().RunAsync(new MaintenanceTaskReporter(), "test", CancellationToken.None));

        Assert.Equal(0, _repo.Writes);
    }

    [Fact]
    public async Task A_tenant_whose_own_figures_fail_keeps_its_previous_ones_and_the_task_is_partial()
    {
        Enroll("ok");
        Enroll("broken");
        var previous = StaleStats("broken");
        _repo.Stats["broken"] = previous;
        _repo.BreakdownReadFailsFor = "broken";
        var report = new MaintenanceTaskReporter();

        await Sut().RunAsync(report, "test", CancellationToken.None);

        Assert.Same(previous, _repo.Stats["broken"]);
        Assert.Equal(1, report.FailureCount);
        Assert.True(_repo.Results.ContainsKey("broken"));
    }
}
