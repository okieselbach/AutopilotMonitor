using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using AutopilotMonitor.Functions.Functions.Bootstrap;
using AutopilotMonitor.Functions.Functions.Diagnostics;
using AutopilotMonitor.Functions.Functions.Ingest;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Azure.Data.Tables;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// <c>bootstrap/telemetry</c> and <c>bootstrap/upload-url</c> are the handlers of
/// <c>agent/telemetry</c> and <c>agent/upload-url</c> reached under a bootstrap path, where the
/// token is the only credential. These tests call the real functions as far as they refuse: what a
/// caller without a token, a tenant without the feature, a token storage does not accept and a token
/// in a session of another owner get back, and that the same handlers on their certificate routes
/// never answer for the bootstrap feature.
/// </summary>
public sealed class BootstrapTokenRouteTests
{
    private const string TenantId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private const string OtherTenantId = "bbbbbbbb-cccc-dddd-eeee-ffffffffffff";
    private const string SessionId = "cccccccc-dddd-eeee-ffff-000000000000";
    private const string AcceptedToken = "11111111-2222-3333-4444-555555555555";
    private const string OtherTenantsToken = "22222222-3333-4444-5555-666666666666";
    private const string UnknownToken = "33333333-4444-5555-6666-777777777777";
    private const string SasUrl = "https://contoso.blob.core.windows.net/diag?sv=2022-11-02&sig=abc";

    // The serial the session was registered with, and the one the caller announces: announcing
    // it makes no caller the owner.
    private const string Serial = "SN-1";

    private const string Telemetry = "telemetry";
    private const string UploadUrl = "upload-url";

    public static TheoryData<string> Routes() => new() { Telemetry, UploadUrl };

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Without_a_token_the_answer_is_401_and_nothing_is_read(string route)
    {
        var rig = new Rig(bootstrapFeature: false);

        // A certificate header changes nothing: no certificate is looked at under a bootstrap path.
        var response = await rig.CallBootstrapRouteAsync(route, token: null, ("X-ARR-ClientCert", "QUJD"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("X-Bootstrap-Token header is required", EndpointHarness.Text(response, "error"));
        rig.ConfigService.Verify(c => c.TryGetConfigurationAsync(It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_tenant_without_the_feature_gets_a_bare_404_and_the_token_is_never_looked_up(string route)
    {
        var rig = new Rig(bootstrapFeature: false);

        var response = await rig.CallBootstrapRouteAsync(route, AcceptedToken);

        // The answer of every bootstrap route to such a tenant.
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, response.Body.Length);
        rig.BootstrapRepo.Verify(r => r.ValidateBootstrapTokenAsync(It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_token_storage_does_not_accept_gets_401(string route)
    {
        // Unknown, expired and revoked are one answer of the token service.
        var rig = new Rig(bootstrapFeature: true);

        var response = await rig.CallBootstrapRouteAsync(route, UnknownToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.StartsWith("Invalid or expired bootstrap token", EndpointHarness.Text(response, "error"));
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_token_of_another_tenant_gets_403(string route)
    {
        var rig = new Rig(bootstrapFeature: true);

        var response = await rig.CallBootstrapRouteAsync(route, OtherTenantsToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("Bootstrap token does not match tenant", EndpointHarness.Text(response, "error"));
    }

    [Fact]
    public async Task With_its_token_a_device_gets_the_upload_url_of_its_tenant()
    {
        var rig = new Rig(bootstrapFeature: true, config =>
        {
            config.DiagnosticsUploadDestination = GetDiagnosticsUploadUrlFunction.DestinationCustomerSas;
            config.DiagnosticsBlobSasUrl = SasUrl;
        });

        var response = await rig.CallBootstrapRouteAsync(UploadUrl, AcceptedToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(SasUrl, EndpointHarness.Text(response, "uploadUrl"));
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_token_gets_nothing_in_a_session_a_certificate_owns(string route)
    {
        var rig = RigWithSessionOf(new SessionOwner
        {
            Kind = SessionOwner.Kinds.Cert,
            Thumbprint = "AA11BB22CC33DD44EE55FF6677889900AABBCCDD",
            DeviceId = "0f4e1c2d-1111-4aaa-8bbb-000000000001",
            Serial = Serial,
            BoundAt = DateTime.UtcNow,
        });

        var response = await rig.CallBootstrapRouteAsync(route, AcceptedToken, ("X-Device-SerialNumber", Serial));

        AssertRefusedAsAnotherIdentity(route, response, SessionOwnershipPolicy.Outcome.DowngradeToBootstrap);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_token_gets_nothing_in_a_session_registered_with_another_token(string route)
    {
        var rig = RigWithSessionOf(new SessionOwner
        {
            Kind = SessionOwner.Kinds.Bootstrap,
            BootstrapCode = "XYZ789",
            Serial = Serial,
            BoundAt = DateTime.UtcNow,
        });

        var response = await rig.CallBootstrapRouteAsync(route, AcceptedToken, ("X-Device-SerialNumber", Serial));

        AssertRefusedAsAnotherIdentity(route, response, SessionOwnershipPolicy.Outcome.MismatchBootstrap);
    }

    // The hosted destination: its upload slot is bound to the session, like a telemetry batch.
    private static Rig RigWithSessionOf(SessionOwner owner)
    {
        var row = new TableEntity(TenantId, SessionId) { ["SerialNumber"] = Serial };
        SessionOwnershipPolicy.ApplyTo(row, owner);
        return new Rig(bootstrapFeature: true,
            config => config.DiagnosticsUploadDestination = GetDiagnosticsUploadUrlFunction.DestinationHosted)
        {
            SessionRow = row,
        };
    }

    private static void AssertRefusedAsAnotherIdentity(string route, HttpResponseData response, string outcome)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        // Telemetry answers with the error envelope, the upload URL request with its own response type.
        Assert.StartsWith("Session is bound to another device identity",
            EndpointHarness.Text(response, route == Telemetry ? "error" : "message"));
        // What the request row shows for the refusal.
        Assert.Equal(outcome, response.FunctionContext.Items[SessionOwnershipPolicy.RequestItemKey]);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task The_certificate_route_of_the_same_handler_never_answers_for_the_bootstrap_feature(string route)
    {
        // agent/telemetry carries every upload of every tenant: the feature switch neither refuses
        // it nor costs it the read of the stored row.
        var rig = new Rig(bootstrapFeature: false);

        var response = await rig.CallCertificateRouteAsync(route);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.StartsWith("Invalid or missing client certificate", EndpointHarness.Text(response, "error"));
        rig.ConfigService.Verify(c => c.ConfirmBeforeRefusalAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public void Every_function_class_another_function_is_built_from_is_registered_for_injection()
    {
        // The host builds a function class from the container. A handler class missing there fails
        // the function that delegates to it at its first call, and no test of the handler notices.
        var program = File.ReadAllText(TestRepository.Path("src", "Backend", "AutopilotMonitor.Functions", "Program.cs"));
        var functionClasses = typeof(IngestTelemetryFunction).Assembly.GetTypes()
            .Where(t => t.GetMethods().Any(m => m.GetCustomAttribute<FunctionAttribute>() != null))
            .ToHashSet();

        var injected = functionClasses
            .SelectMany(t => t.GetConstructors().SelectMany(c => c.GetParameters()).Select(p => p.ParameterType))
            .Where(functionClasses.Contains)
            .Distinct()
            .ToArray();

        Assert.Contains(typeof(IngestTelemetryFunction), injected);
        Assert.Contains(typeof(GetDiagnosticsUploadUrlFunction), injected);
        var missing = injected
            .Where(t => !Regex.IsMatch(program, $@"\.Add(Singleton|Scoped|Transient)<(?:[\w.]+\.)?{Regex.Escape(t.Name)}>\(\)"))
            .Select(t => t.Name)
            .ToArray();
        Assert.True(missing.Length == 0, "Not registered in Program.cs: " + string.Join(", ", missing));
    }

    // ---------------------------------------------------------------- harness

    private sealed class Rig
    {
        public Mock<TenantConfigurationService> ConfigService { get; }
        public Mock<IBootstrapRepository> BootstrapRepo { get; } = new();

        /// <summary>The Sessions row both handlers read before they let a caller into a session.</summary>
        public TableEntity? SessionRow { get; init; }

        private readonly IngestTelemetryFunction _telemetry;
        private readonly GetDiagnosticsUploadUrlFunction _uploadUrl;

        public Rig(bool bootstrapFeature, Action<TenantConfiguration>? configure = null)
        {
            var configRepo = Mock.Of<IConfigRepository>();
            var cache = new MemoryCache(new MemoryCacheOptions());

            // AllowInsecureAgentRequests clears the "at least one device validation" gate, so a
            // request on a certificate route reaches the certificate stage.
            var config = TenantConfiguration.CreateDefault(TenantId);
            config.AllowInsecureAgentRequests = true;
            config.BootstrapTokenEnabled = bootstrapFeature;
            configure?.Invoke(config);

            ConfigService = new Mock<TenantConfigurationService>(
                configRepo, Mock.Of<ILogger<TenantConfigurationService>>(), cache) { CallBase = false };
            ConfigService.Setup(c => c.TryGetConfigurationAsync(It.IsAny<string>())).ReturnsAsync((config, true));
            ConfigService.Setup(c => c.GetConfigurationAsync(It.IsAny<string>())).ReturnsAsync(config);
            var adminConfig = new Mock<AdminConfigurationService>(
                configRepo, Mock.Of<ILogger<AdminConfigurationService>>(), cache) { CallBase = false };
            adminConfig.Setup(c => c.GetConfigurationAsync()).ReturnsAsync(new AdminConfiguration());

            BootstrapRepo.Setup(r => r.ValidateBootstrapTokenAsync(AcceptedToken)).ReturnsAsync(TokenOf(TenantId, AcceptedToken));
            BootstrapRepo.Setup(r => r.ValidateBootstrapTokenAsync(OtherTenantsToken)).ReturnsAsync(TokenOf(OtherTenantId, OtherTenantsToken));
            var bootstrapSessions = new BootstrapSessionService(
                BootstrapRepo.Object, NullLogger<BootstrapSessionService>.Instance, new MemoryCache(new MemoryCacheOptions()));
            var rateLimit = new RateLimitService(cache, Mock.Of<ILogger<RateLimitService>>());

            var sessionRows = new Mock<ISessionDeletionInventoryReader>();
            sessionRows.Setup(r => r.GetSessionRowAsync(TenantId, SessionId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => SessionRow);
            sessionRows.Setup(r => r.GetSessionRowAsync(TenantId, SessionId, It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => SessionRow);
            var sessions = Mock.Of<ISessionRepository>();
            var opsEvents = new OpsEventService(
                Mock.Of<IOpsEventRepository>(), NullLogger<OpsEventService>.Instance,
                TestNotifications.InertOpsAlertDispatch(adminConfig.Object));
            var ownerBinding = new SessionOwnerBindingObserver(
                NullLogger<SessionOwnerBindingObserver>.Instance, opsEvents, cache, sessions);
            // A tenant that blocks no device.
            var deviceSecurity = new Mock<IDeviceSecurityRepository>();
            deviceSecurity.Setup(r => r.GetBlockedDevicesAsync(TenantId)).ReturnsAsync(new List<BlockedDeviceEntry>());
            var killSwitch = new KillSwitchEvaluator(
                new BlockedDeviceService(deviceSecurity.Object, sessions, NullLogger<BlockedDeviceService>.Instance),
                new BlockedVersionService(deviceSecurity.Object, NullLogger<BlockedVersionService>.Instance),
                opsEvents,
                NullLogger<KillSwitchEvaluator>.Instance);

            // Everything behind the session-owner check stays unwired: these tests end there at the latest.
            _telemetry = new IngestTelemetryFunction(
                logger: NullLogger<IngestTelemetryFunction>.Instance,
                sessionRepo: null!,
                signalRepo: null!,
                transitionRepo: null!,
                eventProcessor: null!,
                configService: ConfigService.Object,
                adminConfigService: adminConfig.Object,
                rateLimitService: rateLimit,
                autopilotDeviceValidator: null!,
                corporateIdentifierValidator: null!,
                deviceAssociationValidator: null!,
                cloudPcDeviceValidator: null!,
                intuneDeviceBindingValidator: null!,
                accessHealth: null!,
                bootstrapSessionService: bootstrapSessions,
                killSwitchEvaluator: killSwitch,
                deletionGuard: new SessionDeletionGuard(sessionRows.Object, NullLogger<SessionDeletionGuard>.Instance),
                ownerBinding: ownerBinding,
                opsEventService: opsEvents,
                deviceEndpoints: null!,
                telemetryLimiter: null!);
            _uploadUrl = new GetDiagnosticsUploadUrlFunction(
                logger: NullLogger<GetDiagnosticsUploadUrlFunction>.Instance,
                configService: ConfigService.Object,
                adminConfigService: adminConfig.Object,
                rateLimitService: rateLimit,
                autopilotDeviceValidator: null!,
                corporateIdentifierValidator: null!,
                deviceAssociationValidator: null!,
                cloudPcDeviceValidator: null!,
                intuneDeviceBindingValidator: null!,
                accessHealth: null!,
                bootstrapSessionService: bootstrapSessions,
                hostedDiagnostics: null!,
                sessionRowReader: sessionRows.Object,
                ownerBinding: ownerBinding);
        }

        public async Task<HttpResponseData> CallBootstrapRouteAsync(
            string route, string? token, params (string Name, string Value)[] headers)
        {
            var request = Request("/api/bootstrap/" + route, token, headers);
            return route == Telemetry
                ? (await new BootstrapIngestTelemetryFunction(_telemetry).Run(request)).HttpResponse!
                : await new BootstrapGetDiagnosticsUploadUrlFunction(_uploadUrl).Run(request);
        }

        public async Task<HttpResponseData> CallCertificateRouteAsync(string route)
        {
            // Hardware the default whitelist admits: the validator then has no refusal of its own
            // to confirm against the stored row.
            var request = Request("/api/agent/" + route, token: null,
                ("X-Device-Manufacturer", "Microsoft Corporation"), ("X-Device-Model", "Virtual Machine"));
            return route == Telemetry
                ? (await _telemetry.Run(request)).HttpResponse!
                : await _uploadUrl.Run(request);
        }

        // Telemetry names its tenant in the header and its session in the items, the upload URL
        // request names both in its body.
        private static HttpRequestData Request(string path, string? token, params (string Name, string Value)[] headers)
        {
            var all = new Dictionary<string, string> { ["X-Tenant-Id"] = TenantId };
            if (token != null)
                all["X-Bootstrap-Token"] = token;
            foreach (var (name, value) in headers)
                all[name] = value;

            var body = path.EndsWith("/" + Telemetry, StringComparison.Ordinal)
                ? $$"""[{"Kind":"Event","PartitionKey":"{{TenantId}}_{{SessionId}}","RowKey":"0000000001"}]"""
                : $$"""{"tenantId":"{{TenantId}}","sessionId":"{{SessionId}}","fileName":"AgentDiagnostics-test.zip"}""";
            return EndpointHarness.Request(TenantId, jsonBody: body, headers: all, path: path).Req;
        }

        private static BootstrapSession TokenOf(string tenantId, string token) => new()
        {
            TenantId = tenantId,
            ShortCode = "ABC123",
            Token = token,
            CreatedAt = DateTime.UtcNow.AddHours(-1),
            ExpiresAt = DateTime.UtcNow.AddHours(1),
            CreatedByUpn = "admin@contoso.example",
            Label = "",
        };
    }
}
