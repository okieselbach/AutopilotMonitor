using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The maintenance task timeAttribution with and without a date. Without one it heals the breakdowns of the last
/// 30 days and rewrites their daily and rolling rows; with one it heals the breakdowns of the sessions that started
/// that day and rewrites that day's rows only.
/// </summary>
public class TimeAttributionDatedRunTests
{
    private const string Tenant = "aaaaaaaa-0000-4000-8000-000000000001";
    private static readonly DateTime Now = new(2026, 12, 17, 3, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Day = new(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc);

    private readonly Mock<IMetricsRepository> _metrics = new();
    private readonly List<TimeAttributionDailyAggregate> _saved = new();
    private readonly List<(string Partition, string Date, string Class)> _deleted = new();

    public TimeAttributionDatedRunTests()
    {
        // Every stored breakdown predates the current definition, as before the backfill.
        _metrics.Setup(m => m.GetSessionTimeBreakdownAsync(Tenant, It.IsAny<string>()))
            .ReturnsAsync((string _, string sessionId) => Breakdown(sessionId, TimeAttributionCalculator.CurrentVersion - 1));
        _metrics.Setup(m => m.ComputeAndStoreSessionTimeBreakdownAsync(Tenant, It.IsAny<string>()))
            .ReturnsAsync((string _, string sessionId) => Breakdown(sessionId, TimeAttributionCalculator.CurrentVersion));
        _metrics.Setup(m => m.SaveTimeAttributionAggregateAsync(It.IsAny<TimeAttributionDailyAggregate>()))
            .Callback<TimeAttributionDailyAggregate>(_saved.Add)
            .ReturnsAsync(true);
        // The day still holds a pre-provisioning row whose sessions are gone.
        _metrics.Setup(m => m.GetTimeAttributionAggregatesAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()))
            .ReturnsAsync((string partition, DateTime start, DateTime end) => start <= Day && Day <= end
                ? new List<TimeAttributionDailyAggregate> { new() { TenantId = partition, Date = "2026-11-02", EnrollmentClass = EnrollmentClasses.WhiteGlove } }
                : new List<TimeAttributionDailyAggregate>());
        _metrics.Setup(m => m.GetRollingTimeAttributionAggregatesAsync(It.IsAny<string>()))
            .ReturnsAsync(new List<TimeAttributionDailyAggregate>());
        _metrics.Setup(m => m.DeleteTimeAttributionAggregateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Callback<string, string, string>((partition, date, enrollmentClass) => _deleted.Add((partition, date, enrollmentClass)))
            .Returns(Task.CompletedTask);
    }

    private static SessionTimeBreakdown Breakdown(string sessionId, int version) => new()
    {
        TenantId = Tenant,
        SessionId = sessionId,
        AttributionVersion = version,
        Segments = { new TimeAttributionSpan { SegmentKey = TimeAttributionSegments.EspApps, Seconds = 900 } },
    };

    private static SessionSummary Session(string sessionId, DateTime startedAt) => new()
    {
        TenantId = Tenant, SessionId = sessionId, StartedAt = startedAt, Status = SessionStatus.Succeeded, DurationSeconds = 1800,
    };

    /// <summary>Sessions around the day, and one of the last 30 days.</summary>
    private static readonly SessionSummary[] Window =
    {
        Session("day-before", Day.AddHours(-1)),
        Session("day-morning", Day.AddHours(8)),
        Session("day-evening", Day.AddHours(23).AddMinutes(59)),
        Session("day-after", Day.AddDays(1)),
        Session("recent", Now.AddDays(-7)),
    };

    private Task RunAsync(DateTime? day, MaintenanceTaskReporter report)
        => MaintenanceService.RunTimeAttributionPassAsync(_metrics.Object, NullLogger.Instance, Window, day, () => Now, report);

    [Fact]
    public async Task With_a_date_it_heals_that_days_sessions_and_rewrites_that_days_rows_only()
    {
        var report = new MaintenanceTaskReporter();

        await RunAsync(Day, report);

        foreach (var sessionId in new[] { "day-morning", "day-evening" })
            _metrics.Verify(m => m.ComputeAndStoreSessionTimeBreakdownAsync(Tenant, sessionId), Times.Once);
        foreach (var sessionId in new[] { "day-before", "day-after", "recent" })
            _metrics.Verify(m => m.ComputeAndStoreSessionTimeBreakdownAsync(Tenant, sessionId), Times.Never);
        Assert.Equal(new[] { (Tenant, "2026-11-02"), ("global", "2026-11-02") },
            _saved.Select(a => (a.TenantId, a.Date)).OrderBy(k => k.Item1 == "global").ToArray());
        Assert.All(_saved, a => Assert.Equal(2, a.CleanSessionCount));
        _metrics.Verify(m => m.GetRollingTimeAttributionAggregatesAsync(It.IsAny<string>()), Times.Never);
        _metrics.Verify(m => m.GetTimeAttributionAggregatesAsync(Tenant, Day, Day), Times.Once);
        Assert.Equal(new[] { (Tenant, "2026-11-02", EnrollmentClasses.WhiteGlove), ("global", "2026-11-02", EnrollmentClasses.WhiteGlove) },
            _deleted.OrderBy(d => d.Partition == "global").ToArray());
        Assert.Equal("breakdowns computed 2, rows written 2, stale rows removed 2", report.Summary);
    }

    [Fact]
    public async Task Without_a_date_it_heals_the_last_30_days_and_refreshes_the_rolling_rows()
    {
        var report = new MaintenanceTaskReporter();

        await RunAsync(day: null, report);

        _metrics.Verify(m => m.ComputeAndStoreSessionTimeBreakdownAsync(Tenant, "recent"), Times.Once);
        _metrics.Verify(m => m.ComputeAndStoreSessionTimeBreakdownAsync(Tenant, It.Is<string>(id => id != "recent")), Times.Never);
        Assert.Equal(
            new[] { (Tenant, "2026-12-10"), (Tenant, MaintenanceService.RollingAggregateDateKey), ("global", "2026-12-10"), ("global", MaintenanceService.RollingAggregateDateKey) },
            _saved.Select(a => (a.TenantId, a.Date)).OrderBy(k => k.Item1 == "global").ThenBy(k => k.Item2, StringComparer.Ordinal).ToArray());
        _metrics.Verify(m => m.GetRollingTimeAttributionAggregatesAsync(Tenant), Times.Once);
        _metrics.Verify(m => m.GetTimeAttributionAggregatesAsync(Tenant, Now.Date.AddDays(-30), Now.Date), Times.Once);
        // The day lies outside the 30 days: its rows are left alone.
        Assert.Empty(_deleted);
        Assert.Equal("breakdowns computed 1, rows written 4, stale rows removed 0", report.Summary);
    }
}
