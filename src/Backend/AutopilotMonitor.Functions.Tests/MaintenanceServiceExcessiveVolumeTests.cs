using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The runaway-session sweep sees every table a device can fill: a session that uploads only signals
/// or only decision transitions warns like one with too many events, once, and never gets a device
/// blocked, because only events are recounted before a block.
/// </summary>
public class MaintenanceServiceExcessiveVolumeTests
{
    private const string TenantId = "11111111-1111-1111-1111-111111111111";
    private const string SessionId = "22222222-2222-2222-2222-222222222222";
    private const int WarnAt = 2000;

    private readonly List<OpsEventEntry> _opsEvents = new();
    private readonly Mock<ISessionRepository> _sessions = new(MockBehavior.Strict);

    [Theory]
    [InlineData(WarnAt + 1, 0)]
    [InlineData(0, WarnAt + 1)]
    public async Task Too_many_signals_or_transitions_alone_warn_once_and_block_nobody(int signals, int transitions)
    {
        var session = Session(eventCount: 3);
        _sessions.Setup(r => r.GetRunawaySessionCandidatesAsync(TenantId, WarnAt))
            .ReturnsAsync(() => new List<RunawaySessionCandidate> { new(session, signals, transitions) });
        _sessions.Setup(r => r.MarkExcessiveEventsAlertedAsync(TenantId, SessionId))
            .Callback(() => session.ExcessiveEventsAlerted = true).Returns(Task.CompletedTask);

        // The strict mock and the dependencies that are null fail the sweep on any recount or block.
        await SweepAsync();
        await SweepAsync();

        var warning = Assert.Single(_opsEvents);
        Assert.Equal(OpsEventTypes.ExcessiveSessionEvents, warning.EventType);
        Assert.Contains($"3 events, {signals} signals and {transitions} decision transitions", warning.Message);
    }

    [Fact]
    public async Task Signals_and_transitions_at_the_threshold_do_not_warn()
    {
        _sessions.Setup(r => r.GetRunawaySessionCandidatesAsync(TenantId, WarnAt))
            .ReturnsAsync(new List<RunawaySessionCandidate> { new(Session(eventCount: WarnAt), WarnAt, WarnAt) });

        await SweepAsync();

        Assert.Empty(_opsEvents);
    }

    private static SessionSummary Session(int eventCount) => new()
    {
        TenantId = TenantId, SessionId = SessionId, SerialNumber = "SN-1", Status = SessionStatus.InProgress, EventCount = eventCount,
    };

    private async Task SweepAsync()
    {
        var maintenance = new Mock<IMaintenanceRepository>();
        maintenance.Setup(m => m.GetAllTenantIdsAsync()).ReturnsAsync(new List<string> { TenantId });
        var adminConfig = new Mock<AdminConfigurationService>(
            Mock.Of<IConfigRepository>(), NullLogger<AdminConfigurationService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        adminConfig.Setup(a => a.GetConfigurationAsync()).ReturnsAsync(new AdminConfiguration
        {
            ExcessiveEventCountThreshold = WarnAt,
            ExcessiveEventAutoActionMode = "Block",
            ExcessiveEventAutoActionThreshold = WarnAt + 500,
        });
        var sut = new MaintenanceService(
            maintenanceRepo: maintenance.Object, sessionRepo: _sessions.Object, metricsRepo: null!, peerBenchmarkRepo: null!,
            tenantConfigService: null!, adminConfigurationService: adminConfig.Object, blockedDeviceService: null!,
            sessionBlockRecorder: null!, userUsageRepo: null!, distressReportRepo: null!, opsEventRepo: null!,
            notificationRepo: null!, tenantNotificationRepo: null!, hardwareRejectionTracker: null!, ruleSubmissionRepo: null!,
            delegationInvitationRepo: null!, customsArchiveRepo: null!, configBackupRepo: null!, bootstrapRepo: null!,
            backupJobsRepo: null!, opsEventService: TestNotifications.CapturingOpsEvents(_opsEvents), ruleRepo: null!,
            analyzeRuleService: null!, tenantNotificationService: null!, analyzeProducer: null!, metricsReader: null!,
            poisonQueueProbe: null!, configuration: null!, httpClientFactory: null!, storageInitializer: null!,
            cacheSignalStore: null!, logger: NullLogger<MaintenanceService>.Instance);
        var report = new MaintenanceTaskReporter();

        await sut.DetectExcessiveEventSessionsAsync(report);

        Assert.Equal(0, report.FailureCount);
    }
}
