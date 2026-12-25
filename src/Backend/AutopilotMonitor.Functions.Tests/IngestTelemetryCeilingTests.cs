using System.Globalization;
using System.Net;
using System.Text;
using Azure.Data.Tables;
using AutopilotMonitor.Functions.Functions.Bootstrap;
using AutopilotMonitor.Functions.Functions.Ingest;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Functions.Tests.Helpers;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The per-session ceiling where it counts, at the ingest endpoint: a device that keeps uploading
/// signals or decision transitions gets a 200 for every upload, but nothing more is stored once the
/// session is at its ceiling.
/// </summary>
public class IngestTelemetryCeilingTests
{
    private const string TenantId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private const string SessionId = "cccccccc-dddd-eeee-ffff-000000000000";
    private const string Token = "11111111-2222-3333-4444-555555555555";
    private const string Serial = "SN-1";

    // 3,000 rows per upload do not divide the ceiling, so one upload is stored in part.
    private const int RowsPerUpload = 3000;
    private const int Uploads = SessionTelemetryLimiter.MaxRowsPerTable / RowsPerUpload + 3;

    [Theory]
    [InlineData("Signal", "{\"SessionSignalOrdinal\":#}")]
    [InlineData("DecisionTransition", "{\"StepIndex\":#}")]
    public async Task Sustained_uploads_of_one_kind_stop_being_stored_at_the_ceiling(string kind, string payload)
    {
        var rig = new Rig();

        for (var i = 0; i < Uploads; i++)
        {
            var response = await rig.UploadAsync(kind, payload, first: i * RowsPerUpload, RowsPerUpload);
            Assert.Equal(HttpStatusCode.OK, response);
        }

        // Every row below the ceiling is stored, none above it, whatever the device keeps sending.
        Assert.Equal(
            Enumerable.Range(0, SessionTelemetryLimiter.MaxRowsPerTable).Select(i => (long)i),
            kind == "Signal" ? rig.StoredSignals : rig.StoredTransitions);
        Assert.Empty(kind == "Signal" ? rig.StoredTransitions : rig.StoredSignals);
        Assert.Equal(OpsEventTypes.SessionTelemetryCeilingReached, Assert.Single(rig.OpsEvents).EventType);
    }

    [Fact]
    public async Task An_upload_that_cannot_be_counted_is_not_stored_and_comes_back_later()
    {
        var rig = new Rig();
        rig.Sessions.BeforeUpdate = () => rig.Sessions.MergeFromOutside(new TableEntity(TenantId, SessionId) { ["CurrentPhase"] = 1 });

        var response = await rig.UploadAsync("Signal", "{\"SessionSignalOrdinal\":#}", first: 0, count: 1);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response);
        Assert.Empty(rig.StoredSignals);
    }

    /// <summary>The real endpoint for uploads without events, admitted by a bootstrap token.</summary>
    private sealed class Rig
    {
        private readonly BootstrapIngestTelemetryFunction _endpoint;

        public Rig()
        {
            var session = new TableEntity(TenantId, SessionId) { ["Status"] = "InProgress", ["SerialNumber"] = Serial };
            SessionOwnershipPolicy.ApplyTo(session, new SessionOwner
            {
                Kind = SessionOwner.Kinds.Bootstrap, BootstrapCode = "ABC123", Serial = Serial, BoundAt = DateTime.UtcNow.AddHours(-1),
            });
            Sessions = new InMemoryTable(session);
            var tables = new Mock<TableServiceClient>();
            tables.Setup(s => s.GetTableClient(Constants.TableNames.Sessions)).Returns(Sessions.Client);
            var storage = new TableStorageService(tables.Object, NullLogger<TableStorageService>.Instance);

            var signals = new Mock<ISignalRepository>();
            signals.Setup(r => r.StoreBatchAsync(It.IsAny<IReadOnlyList<SignalRecord>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyList<SignalRecord> rows, CancellationToken _) =>
                {
                    StoredSignals.AddRange(rows.Select(r => r.SessionSignalOrdinal));
                    return rows.Count;
                });
            var transitions = new Mock<IDecisionTransitionRepository>();
            transitions.Setup(r => r.StoreBatchAsync(It.IsAny<IReadOnlyList<DecisionTransitionRecord>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyList<DecisionTransitionRecord> rows, CancellationToken _) =>
                {
                    StoredTransitions.AddRange(rows.Select(r => (long)r.StepIndex));
                    return rows.Count;
                });

            var cache = new MemoryCache(new MemoryCacheOptions());
            var config = TenantConfiguration.CreateDefault(TenantId);
            config.AllowInsecureAgentRequests = true;
            config.BootstrapTokenEnabled = true;
            var tenantConfig = new Mock<TenantConfigurationService>(
                Mock.Of<IConfigRepository>(), NullLogger<TenantConfigurationService>.Instance, cache);
            tenantConfig.Setup(c => c.TryGetConfigurationAsync(TenantId)).ReturnsAsync((config, true));
            tenantConfig.Setup(c => c.GetConfigurationAsync(TenantId)).ReturnsAsync(config);
            var adminConfig = new Mock<AdminConfigurationService>(
                Mock.Of<IConfigRepository>(), NullLogger<AdminConfigurationService>.Instance, cache);
            adminConfig.Setup(c => c.GetConfigurationAsync()).ReturnsAsync(new AdminConfiguration());
            var tokens = new Mock<IBootstrapRepository>();
            tokens.Setup(r => r.ValidateBootstrapTokenAsync(Token)).ReturnsAsync(new BootstrapSession
            {
                TenantId = TenantId, ShortCode = "ABC123", Token = Token, Label = "", CreatedByUpn = "admin@contoso.example",
                CreatedAt = DateTime.UtcNow.AddHours(-1), ExpiresAt = DateTime.UtcNow.AddHours(1),
            });
            var devices = new Mock<IDeviceSecurityRepository>();
            devices.Setup(r => r.GetBlockedDevicesAsync(TenantId)).ReturnsAsync(new List<BlockedDeviceEntry>());

            var opsEvents = TestNotifications.CapturingOpsEvents(OpsEvents);
            var sessions = Mock.Of<ISessionRepository>();
            _endpoint = new BootstrapIngestTelemetryFunction(new IngestTelemetryFunction(
                logger: NullLogger<IngestTelemetryFunction>.Instance,
                sessionRepo: sessions,
                signalRepo: signals.Object,
                transitionRepo: transitions.Object,
                eventProcessor: null!,
                configService: tenantConfig.Object,
                adminConfigService: adminConfig.Object,
                rateLimitService: new RateLimitService(cache, NullLogger<RateLimitService>.Instance),
                autopilotDeviceValidator: null!,
                corporateIdentifierValidator: null!,
                deviceAssociationValidator: null!,
                cloudPcDeviceValidator: null!,
                intuneDeviceBindingValidator: null!,
                accessHealth: null!,
                bootstrapSessionService: new BootstrapSessionService(tokens.Object, NullLogger<BootstrapSessionService>.Instance, cache),
                killSwitchEvaluator: new KillSwitchEvaluator(
                    new BlockedDeviceService(devices.Object, sessions, NullLogger<BlockedDeviceService>.Instance),
                    new BlockedVersionService(devices.Object, NullLogger<BlockedVersionService>.Instance),
                    opsEvents, NullLogger<KillSwitchEvaluator>.Instance),
                deletionGuard: new SessionDeletionGuard(storage, NullLogger<SessionDeletionGuard>.Instance),
                ownerBinding: new SessionOwnerBindingObserver(NullLogger<SessionOwnerBindingObserver>.Instance, opsEvents, cache, sessions),
                opsEventService: opsEvents,
                deviceEndpoints: new TenantDeviceEndpointRecorder(Mock.Of<IMetricsRepository>(), NullLogger<TenantDeviceEndpointRecorder>.Instance),
                telemetryLimiter: new SessionTelemetryLimiter(storage, opsEvents, NullLogger<SessionTelemetryLimiter>.Instance)));
        }

        public InMemoryTable Sessions { get; }
        public List<long> StoredSignals { get; } = new();
        public List<long> StoredTransitions { get; } = new();
        public List<OpsEventEntry> OpsEvents { get; } = new();

        /// <summary>Uploads rows <paramref name="first"/> onwards; <c>#</c> in the payload is the number of the row.</summary>
        public async Task<HttpStatusCode> UploadAsync(string kind, string payload, int first, int count)
        {
            var items = Enumerable.Range(first, count).Select(i =>
            {
                var number = i.ToString(CultureInfo.InvariantCulture);
                return $$"""{"Kind":"{{kind}}","PartitionKey":"{{TenantId}}_{{SessionId}}","RowKey":"{{number}}","PayloadJson":"{{payload.Replace("#", number).Replace("\"", "\\\"")}}"}""";
            });
            var body = new StringBuilder("[").AppendJoin(',', items).Append(']').ToString();
            var (request, _) = EndpointHarness.Request(TenantId, jsonBody: body, path: "/api/bootstrap/telemetry",
                headers: new Dictionary<string, string>
                {
                    ["X-Tenant-Id"] = TenantId, ["X-Bootstrap-Token"] = Token, ["X-Device-SerialNumber"] = Serial,
                });
            return (await _endpoint.Run(request)).HttpResponse!.StatusCode;
        }
    }
}
