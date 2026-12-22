using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Analyze;
using AutopilotMonitor.Functions.Services.Ime;
using AutopilotMonitor.Functions.Services.Notifications;
using AutopilotMonitor.Functions.Services.Vulnerability;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.Extensibility;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The event type index carries the session's start in its key, and the batch itself can move that start back: the index
/// is written once the session writes of the batch are through. Written alongside, a batch filed its own events under the
/// start it was just about to replace, and the next batch added a second row.
/// </summary>
public class EventIngestProcessorIndexOrderTests
{
    private const string Tenant = "a1b2c3d4-e5f6-4890-abcd-ef1234567890";
    private const string Session = "e259c121-1234-4abc-9def-0123456789ab";

    [Fact]
    public async Task The_event_type_index_is_written_after_the_batch_settled_the_start()
    {
        var log = new List<string>();
        void Log(string entry) { lock (log) log.Add(entry); }
        var indexed = new TaskCompletionSource<List<EnrollmentEvent>>(TaskCreationOptions.RunContinuationsAsynchronously);

        var sessions = new Mock<ISessionRepository>();
        sessions.Setup(r => r.StoreEventsBatchAsync(It.IsAny<List<EnrollmentEvent>>())).ReturnsAsync((List<EnrollmentEvent> events) => events);
        sessions.Setup(r => r.IncrementSessionEventCountAsync(Tenant, Session, It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<EnrollmentPhase?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<EnrollmentEvent>?>()))
            .Returns(async () =>
            {
                // Long enough for an index write started before it to overtake it.
                await Task.Delay(50);
                Log("start settled");
                return SessionIngestSnapshot.From(new SessionSummary { TenantId = Tenant, SessionId = Session, Status = SessionStatus.InProgress });
            });
        sessions.Setup(r => r.UpsertEventTypeIndexBatchAsync(Tenant, Session, It.IsAny<IEnumerable<EnrollmentEvent>>()))
            .Returns((string _, string _, IEnumerable<EnrollmentEvent> events) =>
            {
                Log("index");
                indexed.TrySetResult(events.ToList());
                return Task.CompletedTask;
            });

        await Processor(sessions.Object).ProcessEventsAsync(
            new IngestEventsRequest
            {
                TenantId = Tenant,
                SessionId = Session,
                Events = new List<EnrollmentEvent>
                {
                    new() { TenantId = Tenant, SessionId = Session, EventType = "esp_phase_changed", Source = "ImeLogTracker", Timestamp = DateTime.UtcNow.AddMinutes(-2) },
                },
            },
            new SecurityValidationResult(), SessionStatus.InProgress);

        Assert.Equal("esp_phase_changed", Assert.Single(await indexed.Task.WaitAsync(TimeSpan.FromSeconds(5))).EventType);
        Assert.Equal(new[] { "start settled", "index" }, log);
    }

    private static EventIngestProcessor Processor(ISessionRepository sessions) => new(
        NullLogger<EventIngestProcessor>.Instance,
        sessions,
        Mock.Of<IMetricsRepository>(),
        new TenantConfigurationService(Mock.Of<IConfigRepository>(), NullLogger<TenantConfigurationService>.Instance, new MemoryCache(new MemoryCacheOptions())),
        new GatherRuleService(Mock.Of<IRuleRepository>(), NullLogger<GatherRuleService>.Instance),
        Mock.Of<INotificationDispatchProducer>(),
        TestNotifications.CapturingOpsEvents(new List<OpsEventEntry>()),
        slaBreachService: null!, // only for a session this batch fails
        new TelemetryClient(new TelemetryConfiguration()),
        Mock.Of<IAnalyzeOnEnrollmentEndProducer>(),
        new InterimTriggerRegistry(new AnalyzeRuleService(Mock.Of<IRuleRepository>(), NullLogger<AnalyzeRuleService>.Instance), NullLogger<InterimTriggerRegistry>.Instance),
        Mock.Of<IVulnerabilityCorrelateProducer>(),
        Mock.Of<IImeMsiArchiveProducer>(),
        new ConfigurationBuilder().Build(),
        imePatternHealth: null!); // only for a batch with the session's pattern histogram
}
