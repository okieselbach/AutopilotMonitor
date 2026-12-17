using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The maintenance task around the two steps and the finished months: who takes part, which rows it removes,
/// that a failed read of the exclusion list stops it before anything is written, and that a month is marked
/// finished once, only after every organization of it was written.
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
        public string? MonthWriteFailsFor { get; set; }
        public int Writes { get; private set; }

        /// <summary>The month rows by tenant and month ("yyyy-MM"), as <see cref="SaveMonthAsync"/> replaced them.</summary>
        public Dictionary<(string TenantId, string Month), List<PeerBenchmarkMonthPoint>> Months { get; } = new();
        public Dictionary<string, PeerBenchmarkMonthMarker> Markers { get; } = new(StringComparer.Ordinal);
        public int MonthWrites { get; private set; }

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

        public Task<HashSet<string>> GetFinishedMonthsAsync(CancellationToken cancellationToken)
            => Task.FromResult(new HashSet<string>(Markers.Keys, StringComparer.Ordinal));

        public Task SaveMonthAsync(string tenantId, DateTime monthEndUtc, IReadOnlyList<PeerBenchmarkMonthPoint> points, CancellationToken cancellationToken)
        {
            if (tenantId == MonthWriteFailsFor) throw new InvalidOperationException("storage unavailable");
            Writes++;
            MonthWrites++;
            var key = (tenantId, PeerBenchmarkMonths.KeyOfMonthEndingAt(monthEndUtc));
            if (points.Count == 0) Months.Remove(key);
            else Months[key] = points.ToList();
            return Task.CompletedTask;
        }

        public Task SaveMonthMarkerAsync(PeerBenchmarkMonthMarker marker, CancellationToken cancellationToken)
        {
            Writes++;
            Markers[PeerBenchmarkMonths.KeyOfMonthEndingAt(marker.MonthEndUtc)] = marker;
            return Task.CompletedTask;
        }

        public Task<List<PeerBenchmarkMonthPoint>> GetMonthsAsync(string tenantId, CancellationToken cancellationToken)
            => Task.FromResult(Months.Where(m => m.Key.TenantId == tenantId).SelectMany(m => m.Value).ToList());

        public Task<int> DeleteMonthsAsync(string tenantId, CancellationToken cancellationToken)
        {
            var keys = Months.Keys.Where(k => k.TenantId == tenantId).ToList();
            var rows = keys.Sum(k => Months[k].Count);
            foreach (var key in keys) Months.Remove(key);
            return Task.FromResult(rows);
        }

        public Task<int> DeleteOwnMonthsEndedBeforeAsync(string tenantId, DateTime cutoffUtc, CancellationToken cancellationToken)
            => throw new NotSupportedException("the retention fanout prunes own months");

        public Task<int> DeleteMonthsEndedBeforeAsync(DateTime cutoffUtc, CancellationToken cancellationToken)
            => throw new NotSupportedException("the cleanup task bounds the months");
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

    private int _sessionNumber;

    /// <summary>Succeeded enrollments of one day; user-driven Entra join (30-day window) unless <paramref name="hybrid"/> (60-day window).</summary>
    private void EnrollOn(string tenantId, DateTime startedAt, int succeeded = 20, int durationSeconds = 1800, bool hybrid = false,
        string manufacturer = "LENOVO", string model = "20XW00JEMZ")
    {
        for (var i = 0; i < succeeded; i++)
        {
            _repo.Sessions.Add(new SessionSummary
            {
                TenantId = tenantId, SessionId = $"{tenantId}-m{_sessionNumber++}", Status = SessionStatus.Succeeded, StartedAt = startedAt,
                DurationSeconds = durationSeconds, Manufacturer = manufacturer, Model = model, IsHybridJoin = hybrid,
            });
        }
    }

    private static readonly DateTime October20 = new(2026, 10, 20, 8, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime November20 = new(2026, 11, 20, 8, 0, 0, DateTimeKind.Utc);

    private bool OpsEventSaid(string fragment) => _opsEventRepo.Invocations.Any(i =>
        i.Arguments.FirstOrDefault() is OpsEventEntry e && e.EventType == OpsEventTypes.PeerBenchmarkCompleted && e.Details!.Contains(fragment));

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

    // ── Finished months ──

    [Fact]
    public void Open_months_are_those_whose_thirty_day_window_is_still_retained()
    {
        static List<string> Open(DateTime now, params string[] finished)
            => PeerBenchmarkMaintenance.OpenMonthEnds(now, now.AddDays(-PeerBenchmarkMaintenance.MonthCoverageDays), new HashSet<string>(finished))
                .Select(PeerBenchmarkMonths.KeyOfMonthEndingAt).ToList();

        // September's window began on 1 September, before the retained data; October's on 2 October.
        Assert.Equal(new[] { "2026-10", "2026-11" }, Open(new DateTime(2026, 12, 21, 2, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(new[] { "2026-11" }, Open(new DateTime(2026, 12, 21, 2, 0, 0, DateTimeKind.Utc), "2026-10"));
        // 2 October lies 88 days back on 29 December: from then on October stays without a marker for good.
        Assert.Equal(new[] { "2026-10", "2026-11" }, Open(new DateTime(2026, 12, 28, 2, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(new[] { "2026-11" }, Open(new DateTime(2026, 12, 29, 2, 0, 0, DateTimeKind.Utc)));
        // The run on the first of a month finishes the month that just ended.
        Assert.Equal(new[] { "2026-12" }, Open(new DateTime(2027, 1, 1, 2, 0, 0, DateTimeKind.Utc), "2026-11"));
        Assert.Empty(Open(new DateTime(2027, 1, 31, 2, 0, 0, DateTimeKind.Utc), "2026-11", "2026-12"));
    }

    [Fact]
    public async Task Each_finished_month_is_computed_once_with_the_figures_it_had_at_its_end()
    {
        for (var i = 0; i < 11; i++)
        {
            EnrollOn($"t{i:00}", October20, durationSeconds: 1800 + 60 * i);
            EnrollOn($"t{i:00}", November20, durationSeconds: 2400);
            EnrollOn($"t{i:00}", Now.AddDays(-1), durationSeconds: 3000);
        }
        var report = new MaintenanceTaskReporter();

        await Sut().RunAsync(report, "test", CancellationToken.None);

        Assert.Equal(0, report.FailureCount);
        Assert.Equal(new[] { "2026-10", "2026-11" }, _repo.Markers.Keys.Order());
        // October as of 1 November: only the October enrollments, the fastest organization beats every other one.
        var october = Assert.Single(_repo.Months[("t00", "2026-10")]);
        Assert.Equal(PeerBenchmarkGroups.UserDriven, october.Group);
        Assert.Equal(new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc), october.MonthEndUtc);
        Assert.Equal(20, october.OwnSucceeded);
        Assert.Equal(1800, october.Duration.Own);
        Assert.Equal(100, october.Duration.BetterThanPct);
        Assert.Equal(10, october.OtherOrganizations);
        // November as of 1 December: the December enrollments do not count yet.
        var november = Assert.Single(_repo.Months[("t00", "2026-11")]);
        Assert.Equal(2400, november.Duration.Own);
        Assert.Equal(2400, november.Duration.Typical);
        Assert.Equal(50, november.Duration.BetterThanPct);
        // The tiles of today count November and December.
        Assert.Equal(2700, Assert.Single(_repo.Results["t00"].Groups).Duration.Own);
        Assert.Equal(11, _repo.Markers["2026-10"].Organizations);
        Assert.Equal(11, _repo.Markers["2026-10"].OwnRows);
        Assert.True(OpsEventSaid("\"monthsFinalized\":2"));
        Assert.True(OpsEventSaid("\"monthRows\":44"));

        var monthWrites = _repo.MonthWrites;
        await Sut().RunAsync(new MaintenanceTaskReporter(), "test", CancellationToken.None);

        Assert.Equal(monthWrites, _repo.MonthWrites);
    }

    [Fact]
    public async Task October_holds_only_the_groups_whose_window_is_still_retained()
    {
        for (var i = 0; i < 11; i++)
        {
            EnrollOn($"t{i:00}", October20);
            EnrollOn($"t{i:00}", October20, succeeded: 10, hybrid: true);
            EnrollOn($"t{i:00}", November20);
        }

        await Sut().RunAsync(new MaintenanceTaskReporter(), "test", CancellationToken.None);

        // The 60-day window of October began on 2 September, before the data the default retention keeps.
        Assert.Equal(new[] { PeerBenchmarkGroups.UserDriven, PeerBenchmarkGroups.PreProvisioning }, _repo.Markers["2026-10"].Groups);
        Assert.Equal(PeerBenchmarkGroups.All, _repo.Markers["2026-11"].Groups);
        Assert.Equal(new[] { PeerBenchmarkGroups.UserDriven }, _repo.Months[("t00", "2026-10")].Select(p => p.Group));
        var november = _repo.Months[("t00", "2026-11")];
        Assert.Equal(new[] { PeerBenchmarkGroups.UserDriven, PeerBenchmarkGroups.UserDrivenHybrid }, november.Select(p => p.Group));
        Assert.Equal(10, november[1].OwnSucceeded);   // the October enrollments, inside the 60-day window of November
    }

    [Fact]
    public async Task A_month_stays_open_while_figures_of_an_organization_are_missing_and_the_next_run_finishes_it()
    {
        for (var i = 0; i < 11; i++) EnrollOn($"t{i:00}", October20);
        _repo.BreakdownReadFailsFor = "t05";
        var report = new MaintenanceTaskReporter();

        await Sut().RunAsync(report, "test", CancellationToken.None);

        Assert.Empty(_repo.Markers);
        Assert.Empty(_repo.Months);
        Assert.Equal(1, report.FailureCount);
        Assert.True(OpsEventSaid("\"monthsOpen\":2"));

        _repo.BreakdownReadFailsFor = null;
        await Sut().RunAsync(new MaintenanceTaskReporter(), "test", CancellationToken.None);

        Assert.Equal(new[] { "2026-10", "2026-11" }, _repo.Markers.Keys.Order());
        Assert.Equal(20, Assert.Single(_repo.Months[("t05", "2026-10")]).OwnSucceeded);
    }

    [Fact]
    public async Task A_month_whose_rows_were_not_all_written_gets_no_marker_until_a_run_writes_them()
    {
        for (var i = 0; i < 11; i++) EnrollOn($"t{i:00}", October20);
        _repo.MonthWriteFailsFor = "t03";
        var report = new MaintenanceTaskReporter();

        await Sut().RunAsync(report, "test", CancellationToken.None);

        Assert.False(_repo.Markers.ContainsKey("2026-10"));
        Assert.True(_repo.Markers.ContainsKey("2026-11"));   // t03 has no enrollment in November's window
        Assert.Equal(10, _repo.Months.Count);
        Assert.Equal(1, report.FailureCount);

        _repo.MonthWriteFailsFor = null;
        await Sut().RunAsync(new MaintenanceTaskReporter(), "test", CancellationToken.None);

        Assert.True(_repo.Markers.ContainsKey("2026-10"));
        Assert.Single(_repo.Months[("t03", "2026-10")]);
    }

    [Fact]
    public async Task A_group_with_too_few_own_enrollments_keeps_the_others_and_no_month_without_ten_others()
    {
        for (var i = 0; i < 10; i++) EnrollOn($"t{i:00}", October20);
        EnrollOn("small", October20, succeeded: 5);

        await Sut().RunAsync(new MaintenanceTaskReporter(), "test", CancellationToken.None);

        var small = Assert.Single(_repo.Months[("small", "2026-10")]);
        Assert.Null(small.OwnSucceeded);
        Assert.Null(small.Duration.Own);
        Assert.Null(small.Duration.BetterThanPct);
        Assert.Equal(1800, small.Duration.Typical);
        // Each of the ten sees nine others that reach the minimum: no row at all.
        Assert.Equal(new[] { "small" }, _repo.Months.Keys.Select(k => k.TenantId));
    }

    [Fact]
    public async Task An_excluded_tenant_loses_its_months_and_counts_in_no_month()
    {
        for (var i = 0; i < 12; i++) EnrollOn($"t{i:00}", October20);
        _repo.Excluded.Add("t00");
        _repo.Months[("t00", "2026-09")] = new List<PeerBenchmarkMonthPoint> { new() { TenantId = "t00" }, new() { TenantId = "t00" } };

        await Sut().RunAsync(new MaintenanceTaskReporter(), "test", CancellationToken.None);

        Assert.DoesNotContain(_repo.Months.Keys, k => k.TenantId == "t00");
        Assert.Equal(10, Assert.Single(_repo.Months[("t01", "2026-10")]).OtherOrganizations);
        Assert.True(OpsEventSaid("\"historyRemoved\":2"));
    }

    [Fact]
    public async Task A_tenant_without_a_session_in_the_window_loses_its_tiles_and_keeps_its_months()
    {
        // 10 October lies more than 60 days back, inside October's window.
        for (var i = 0; i < 11; i++) EnrollOn($"t{i:00}", new DateTime(2026, 10, 10, 8, 0, 0, DateTimeKind.Utc));
        _repo.Stats["t00"] = StaleStats("t00");
        _repo.Results["t00"] = new PeerBenchmarkTenantResult { TenantId = "t00" };
        _repo.Months[("t00", "2026-09")] = new List<PeerBenchmarkMonthPoint> { new() { TenantId = "t00" } };

        await Sut().RunAsync(new MaintenanceTaskReporter(), "test", CancellationToken.None);

        Assert.Empty(_repo.Stats);
        Assert.Empty(_repo.Results);
        Assert.True(_repo.Months.ContainsKey(("t00", "2026-09")));
        Assert.Equal(20, Assert.Single(_repo.Months[("t00", "2026-10")]).OwnSucceeded);
    }

    [Fact]
    public async Task A_view_only_tenant_gets_its_months_under_its_rules_and_is_nobodys_other_organization()
    {
        for (var i = 0; i < 10; i++) EnrollOn($"t{i:00}", October20);
        for (var i = 0; i < 10; i++) EnrollOn($"t{i:00}", November20);
        EnrollOn("demo", October20, succeeded: 10, manufacturer: "Microsoft Corporation", model: "Virtual Machine");
        _repo.ViewOnly.Add("demo");

        await Sut().RunAsync(new MaintenanceTaskReporter(), "test", CancellationToken.None);

        // Each of the ten sees nine others; the demo organization is none of them.
        Assert.Equal(new[] { "demo" }, _repo.Months.Keys.Select(k => k.TenantId).Distinct());
        // Its 60-day window of October began before the retained data: the others, but no own value.
        var october = Assert.Single(_repo.Months[("demo", "2026-10")]);
        Assert.Null(october.OwnSucceeded);
        Assert.False(october.ViewOnly);
        var november = Assert.Single(_repo.Months[("demo", "2026-11")]);
        Assert.Equal(10, november.OwnSucceeded);
        Assert.True(november.ViewOnly);
    }
}
