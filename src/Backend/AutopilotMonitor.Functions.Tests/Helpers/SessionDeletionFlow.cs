using Azure;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Deletion;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;

namespace AutopilotMonitor.Functions.Tests.Helpers;

/// <summary>
/// The deletion cascade with its production services (builder, producer, retention fanout, verifier,
/// worker handler) over a given storage service, row reader and blob service. Queue, audit and ops
/// events are captured.
/// </summary>
internal sealed class SessionDeletionFlow
{
    private readonly Dictionary<string, int> _retentionDays = new(StringComparer.Ordinal);

    public SessionDeletionFlow(TableStorageService storage, ISessionDeletionInventoryReader reader, BlobStorageService blob)
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        var adminConfig = new Mock<AdminConfigurationService>(
            Mock.Of<IConfigRepository>(), NullLogger<AdminConfigurationService>.Instance, cache);
        adminConfig.Setup(a => a.IsSessionDeletionKillSwitchActiveAsync()).ReturnsAsync(false);
        var tenantConfig = new Mock<TenantConfigurationService>(
            Mock.Of<IConfigRepository>(), NullLogger<TenantConfigurationService>.Instance, cache);
        tenantConfig.Setup(t => t.GetConfigurationIfExistsAsync(It.IsAny<string>()))
            .ReturnsAsync((string tenantId) => new TenantConfiguration { TenantId = tenantId, DataRetentionDays = _retentionDays[tenantId] });

        Maintenance.Setup(m => m.GetAllTenantIdsAsync()).ReturnsAsync(() => _retentionDays.Keys.ToList());
        Maintenance.Setup(m => m.LogAuditEntryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>?>()))
            .ReturnsAsync(true);

        var queue = new Mock<QueueClient>();
        queue.Setup(q => q.SendMessageAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string body, CancellationToken _) =>
            {
                Queued.Add(JsonConvert.DeserializeObject<SessionDeletionEnvelope>(body)!);
                return Response.FromValue(
                    QueuesModelFactory.SendReceipt("id", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(7), "receipt", DateTimeOffset.UtcNow),
                    Mock.Of<Response>());
            });

        Producer = new SessionDeletionProducer(
            storage, new DeletionManifestBuilder(reader), blob, adminConfig.Object, Maintenance.Object,
            TestNotifications.CapturingOpsEvents(OpsEvents), queue.Object, NullLogger<SessionDeletionProducer>.Instance);
        Handler = new SessionDeletionHandler(
            storage, blob, new CascadeVerificationService(reader, NullLogger<CascadeVerificationService>.Instance),
            Maintenance.Object, new FakeSignalRNotificationService(), new NoOpDiagnosticsBlobCascadeDeleter(),
            NullLogger<SessionDeletionHandler>.Instance);
        Retention = new SessionRetentionFanoutService(
            Maintenance.Object, Mock.Of<IMetricsRepository>(), Mock.Of<IPeerBenchmarkRepository>(), tenantConfig.Object, Producer,
            adminConfig.Object, NullLogger<SessionRetentionFanoutService>.Instance, throttle: (_, _) => Task.CompletedTask, utcNow: null);
    }

    public Mock<IMaintenanceRepository> Maintenance { get; } = new();
    public List<SessionDeletionEnvelope> Queued { get; } = new();
    public List<OpsEventEntry> OpsEvents { get; } = new();
    public SessionDeletionProducer Producer { get; }
    public SessionDeletionHandler Handler { get; }
    public SessionRetentionFanoutService Retention { get; }

    /// <summary>Tenants of the retention run, in run order.</summary>
    public void AddTenant(string tenantId, int retentionDays = 30) => _retentionDays[tenantId] = retentionDays;

    public Task<SessionDeletionEnqueueResult> RequestDeletionAsync(string tenantId, string sessionId)
        => Producer.EnqueueAsync(tenantId, sessionId, "admin_delete", new DeletionActor { Type = "admin", Actor = "admin@contoso.com" });

    public async Task<SessionRetentionFanoutService.FanoutResult> RunRetentionAsync()
    {
        var result = new SessionRetentionFanoutService.FanoutResult();
        await Retention.RunAsync(result, DateTime.UtcNow.AddHours(1), CancellationToken.None);
        return result;
    }
}
