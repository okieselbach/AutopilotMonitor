using System.Net;
using System.Text.Json;
using AutopilotMonitor.Functions.Functions.Metrics;
using AutopilotMonitor.Functions.Functions.Sessions;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// GET metrics/peer-benchmark: who sees the comparison (the platform switch, a Global Admin, the tenant's
/// exclusion, read from the tenant configuration on every request) and how much of it the edition includes;
/// GET sessions/{id} names the session's group under the same rule.
/// </summary>
public class PeerBenchmarkRouteTests
{
    private const string Tenant = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";
    private const string Home = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";

    // ── callers ──────────────────────────────────────────────────────────────

    private static RequestContext Caller(string role) => role switch
    {
        "Member" => new()
        {
            TenantId = Tenant, TargetTenantId = Tenant, UserPrincipalName = "user@contoso.com", UserRole = Constants.TenantRoles.Viewer,
        },
        "TenantAdmin" => new()
        {
            TenantId = Tenant, TargetTenantId = Tenant, UserPrincipalName = "admin@contoso.com", IsTenantAdmin = true,
            UserRole = Constants.TenantRoles.Admin,
        },
        "GlobalAdmin" => new()
        {
            TenantId = Home, TargetTenantId = Tenant, UserPrincipalName = "ga@contoso.com", IsGlobalAdmin = true, UserRole = "GlobalAdmin",
        },
        "GlobalReader" => new()
        {
            TenantId = Home, TargetTenantId = Tenant, UserPrincipalName = "reader@contoso.com", IsGlobalReader = true, UserRole = "GlobalReader",
        },
        // What the middleware publishes for a delegated (MSP) reader of a managed tenant.
        "DelegatedReader" => new()
        {
            TenantId = Home, TargetTenantId = Tenant, UserPrincipalName = "msp@contoso.com", IsDelegatedReader = true,
            UserRole = Constants.DelegatedRoles.DelegatedReader, AllowedTenantIds = new[] { Tenant },
        },
        _ => throw new ArgumentOutOfRangeException(nameof(role)),
    };

    // ── visibility ───────────────────────────────────────────────────────────

    public static TheoryData<string, bool, bool, bool> Visibility => new()
    {
        // caller, switch on, tenant excluded, sees the comparison
        { "Member", false, false, false },
        { "Member", true, false, true },
        { "Member", true, true, false },
        { "TenantAdmin", false, false, false },
        { "TenantAdmin", true, false, true },
        { "GlobalAdmin", false, false, true },
        { "GlobalAdmin", true, false, true },
        { "GlobalAdmin", false, true, false },
        { "GlobalAdmin", true, true, false },
        { "GlobalReader", false, false, false },
        { "GlobalReader", true, false, true },
        { "GlobalReader", true, true, false },
        { "DelegatedReader", false, false, false },
        { "DelegatedReader", true, false, true },
        { "DelegatedReader", true, true, false },
    };

    [Theory]
    [MemberData(nameof(Visibility))]
    public async Task The_comparison_follows_the_switch_the_role_and_the_exclusion(string role, bool switchOn, bool excluded, bool visible)
    {
        var config = TenantConfiguration.CreateDefault(Tenant);
        config.PeerBenchmarkExcluded = excluded;

        var response = await RunAsync(Caller(role), switchOn, config, Stored());

        if (visible)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("user_driven", Body(response).GetProperty("groups")[0].GetProperty("group").GetString());
        }
        else
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal(Constants.ApiErrorCodes.PeerBenchmarkNotAvailable, EndpointHarness.ErrorCode(response));
        }
    }

    [Fact]
    public async Task A_hidden_comparison_never_reads_the_stored_figures()
    {
        var config = TenantConfiguration.CreateDefault(Tenant);
        config.PeerBenchmarkExcluded = true;
        var repo = new Mock<IPeerBenchmarkRepository>(MockBehavior.Strict);

        var response = await RunAsync(Caller("GlobalAdmin"), switchOn: true, config, repo);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task A_tenant_without_a_configuration_row_has_no_comparison_and_the_read_creates_none()
    {
        var configRepo = new Mock<IConfigRepository>();
        var store = configRepo.BackWithRow(null);

        var response = await RunAsync(Caller("GlobalAdmin"), switchOn: true, configRepo, Stored());

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(Constants.ApiErrorCodes.PeerBenchmarkNotAvailable, EndpointHarness.ErrorCode(response));
        Assert.Empty(store.Writes);
    }

    // ── edition ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Community_gets_the_figures_without_the_details()
    {
        var response = await RunAsync(Caller("Member"), switchOn: true, TenantConfiguration.CreateDefault(Tenant), Stored());

        var body = Body(response);
        Assert.False(body.GetProperty("detailsIncluded").GetBoolean());
        var group = body.GetProperty("groups")[0];
        Assert.False(group.TryGetProperty("details", out _));
        Assert.Equal(1820, group.GetProperty("duration").GetProperty("own").GetDouble());
        Assert.Equal(840, group.GetProperty("ownSegments")[0].GetProperty("medianSeconds").GetDouble());
    }

    [Fact]
    public async Task Pro_gets_the_details()
    {
        var config = TenantConfiguration.CreateDefault(Tenant);
        config.PlanTier = FeatureEntitlementCatalog.ProTierName;

        var response = await RunAsync(Caller("Member"), switchOn: true, config, Stored());

        var body = Body(response);
        Assert.True(body.GetProperty("detailsIncluded").GetBoolean());
        var details = body.GetProperty("groups")[0].GetProperty("details");
        Assert.Equal("esp_apps", details.GetProperty("segments")[0].GetProperty("segmentKey").GetString());
    }

    [Fact]
    public async Task Before_the_first_computation_the_comparison_is_empty()
    {
        var repo = new Mock<IPeerBenchmarkRepository>();
        repo.Setup(r => r.GetResultAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync((PeerBenchmarkTenantResult?)null);

        var response = await RunAsync(Caller("Member"), switchOn: true, TenantConfiguration.CreateDefault(Tenant), repo);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = Body(response);
        Assert.False(body.TryGetProperty("computedAtUtc", out _));
        Assert.Equal(0, body.GetProperty("groups").GetArrayLength());
        Assert.Equal(0, body.GetProperty("notCompared").GetArrayLength());
    }

    // ── view only ────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_view_only_tenant_sees_its_comparison_and_the_response_says_so()
    {
        var config = TenantConfiguration.CreateDefault(Tenant);
        config.PeerBenchmarkViewOnly = true;

        var response = await RunAsync(Caller("Member"), switchOn: true, config, Stored(viewOnly: true));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = Body(response);
        Assert.True(body.GetProperty("viewOnly").GetBoolean());
        Assert.Equal(0, body.GetProperty("virtualMachineEnrollments").GetInt32());
        Assert.Equal("user_driven", body.GetProperty("groups")[0].GetProperty("group").GetString());
    }

    [Fact]
    public async Task A_virtual_machine_session_of_a_view_only_tenant_names_its_class()
    {
        var config = TenantConfiguration.CreateDefault(Tenant);
        config.PeerBenchmarkViewOnly = true;
        var configRepo = new Mock<IConfigRepository>();
        configRepo.BackWithRow(config);
        var vm = new SessionSummary { Manufacturer = "Microsoft Corporation", Model = "Virtual Machine" };

        var body = await GetSessionAsync(Caller("Member"), switchOn: true, configRepo, vm);

        Assert.Equal("user_driven", body.GetProperty("peerBenchmarkGroup").GetString());
    }

    // ── the session's group ──────────────────────────────────────────────────

    public static TheoryData<string, bool, bool, string?> SessionGroup => new()
    {
        // caller, switch on, tenant excluded, the group the session response names
        { "Member", false, false, null },
        { "Member", true, false, "user_driven" },
        { "Member", true, true, null },
        { "GlobalAdmin", false, false, "user_driven" },
        { "GlobalAdmin", false, true, null },
        { "GlobalReader", false, false, null },
    };

    [Theory]
    [MemberData(nameof(SessionGroup))]
    public async Task The_session_names_its_group_only_to_a_caller_who_sees_the_comparison(
        string role, bool switchOn, bool excluded, string? group)
    {
        var config = TenantConfiguration.CreateDefault(Tenant);
        config.PeerBenchmarkExcluded = excluded;
        var configRepo = new Mock<IConfigRepository>();
        configRepo.BackWithRow(config);

        var body = await GetSessionAsync(Caller(role), switchOn, configRepo, new SessionSummary());

        Assert.Equal(group, body.TryGetProperty("peerBenchmarkGroup", out var value) ? value.GetString() : null);
    }

    [Fact]
    public async Task A_virtual_machine_session_names_no_group_and_a_cloud_pc_its_own()
    {
        var configRepo = new Mock<IConfigRepository>();
        configRepo.BackWithRow(TenantConfiguration.CreateDefault(Tenant));
        var vm = new SessionSummary { Manufacturer = "Microsoft Corporation", Model = "Virtual Machine" };
        var cloudPc = new SessionSummary { Manufacturer = "Microsoft Corporation", Model = "Virtual Machine", IsCloudPc = true };

        var vmBody = await GetSessionAsync(Caller("Member"), switchOn: true, configRepo, vm);
        var cloudPcBody = await GetSessionAsync(Caller("Member"), switchOn: true, configRepo, cloudPc);

        Assert.False(vmBody.TryGetProperty("peerBenchmarkGroup", out _));
        Assert.Equal("cloud_pc", cloudPcBody.GetProperty("peerBenchmarkGroup").GetString());
    }

    [Fact]
    public async Task A_failed_configuration_read_leaves_the_group_out_and_keeps_the_session()
    {
        var configRepo = new Mock<IConfigRepository>();
        configRepo.BackWithRow(TenantConfiguration.CreateDefault(Tenant)).ThrowOnRead = new InvalidOperationException("storage down");

        var body = await GetSessionAsync(Caller("Member"), switchOn: true, configRepo, new SessionSummary());

        Assert.Equal("s1", body.GetProperty("session").GetProperty("sessionId").GetString());
        Assert.False(body.TryGetProperty("peerBenchmarkGroup", out _));
    }

    private static async Task<JsonElement> GetSessionAsync(
        RequestContext caller, bool switchOn, Mock<IConfigRepository> configRepo, SessionSummary session)
    {
        session.SessionId = "s1";
        session.TenantId = Tenant;
        session.StartedAt = DateTime.UtcNow.AddHours(-1);
        session.Status = SessionStatus.Succeeded;
        var sessions = new Mock<ISessionRepository>();
        sessions.Setup(r => r.ResolveSessionTenantIdAsync("s1")).ReturnsAsync(Tenant);
        sessions.Setup(r => r.GetSessionAsync(Tenant, "s1")).ReturnsAsync(session);
        configRepo.Setup(r => r.GetAdminConfigurationAsync())
            .ReturnsAsync(new AdminConfiguration { PeerBenchmarkVisibleToTenants = switchOn });
        var function = new GetSessionFunction(
            NullLogger<GetSessionFunction>.Instance, sessions.Object, OptOutDoubles.None(), TenantConfig(configRepo), AdminConfig(configRepo));

        var response = await function.Run(Request(caller), "s1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Body(response);
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static Mock<IPeerBenchmarkRepository> Stored(bool viewOnly = false)
    {
        var repo = new Mock<IPeerBenchmarkRepository>();
        repo.Setup(r => r.GetResultAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync(() => new PeerBenchmarkTenantResult
        {
            TenantId = Tenant,
            ComputedAtUtc = new DateTime(2026, 12, 17, 2, 4, 0, DateTimeKind.Utc),
            ViewOnly = viewOnly,
            Groups =
            {
                new PeerBenchmarkGroupResult
                {
                    Group = PeerBenchmarkGroups.UserDriven, WindowDays = 30, MinEnrollments = 20, OwnSucceeded = 41, SmallGroup = true,
                    Duration = Metric(1820), SuccessRate = Metric(95),
                    OwnSegments = { new PeerBenchmarkOwnSegment { SegmentKey = TimeAttributionSegments.EspApps, MedianSeconds = 840 } },
                    Details = new PeerBenchmarkDetails
                    {
                        Segments = { new PeerBenchmarkSegmentComparison { SegmentKey = TimeAttributionSegments.EspApps, Duration = Metric(840) } },
                    },
                },
            },
        });
        return repo;
    }

    private static PeerBenchmarkMetric Metric(double own) => new()
    {
        Own = own, Typical = own, P25 = own, P75 = own, BetterThanPct = 50,
    };

    private static Task<HttpResponseData> RunAsync(
        RequestContext caller, bool switchOn, TenantConfiguration config, Mock<IPeerBenchmarkRepository> repo)
    {
        var configRepo = new Mock<IConfigRepository>();
        configRepo.BackWithRow(config);
        return RunAsync(caller, switchOn, configRepo, repo);
    }

    private static async Task<HttpResponseData> RunAsync(
        RequestContext caller, bool switchOn, Mock<IConfigRepository> configRepo, Mock<IPeerBenchmarkRepository> repo)
    {
        configRepo.Setup(r => r.GetAdminConfigurationAsync())
            .ReturnsAsync(new AdminConfiguration { PeerBenchmarkVisibleToTenants = switchOn });
        var function = new GetPeerBenchmarkFunction(
            NullLogger<GetPeerBenchmarkFunction>.Instance, repo.Object, TenantConfig(configRepo), AdminConfig(configRepo));

        return await function.Run(Request(caller));
    }

    private static TenantConfigurationService TenantConfig(Mock<IConfigRepository> configRepo)
        => new(configRepo.Object, NullLogger<TenantConfigurationService>.Instance, new MemoryCache(new MemoryCacheOptions()));

    private static AdminConfigurationService AdminConfig(Mock<IConfigRepository> configRepo)
        => new(configRepo.Object, NullLogger<AdminConfigurationService>.Instance, new MemoryCache(new MemoryCacheOptions()));

    private static HttpRequestData Request(RequestContext caller)
        => EndpointHarness.Request(
            caller.TenantId, queryString: caller.TargetTenantId == caller.TenantId ? string.Empty : "?tenantId=" + caller.TargetTenantId,
            requestContext: caller).Req;

    private static JsonElement Body(HttpResponseData response)
    {
        response.Body.Position = 0;
        using var doc = JsonDocument.Parse(response.Body);
        return doc.RootElement.Clone();
    }
}
