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
/// exclusion, read from the tenant configuration on every request) and how much of it the edition includes,
/// the finished months among it; GET sessions/{id} names the session's group under the same rule.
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

    // ── months ───────────────────────────────────────────────────────────────

    private static TenantConfiguration ProConfig(int retentionDays = 90)
    {
        var config = TenantConfiguration.CreateDefault(Tenant);
        config.PlanTier = FeatureEntitlementCatalog.ProTierName;
        config.DataRetentionDays = retentionDays;
        return config;
    }

    /// <summary>A finished month of user-driven as the history stores it; without <paramref name="own"/> its own row is gone.</summary>
    private static PeerBenchmarkMonthPoint Finished(int year, int month, bool own = true, string group = PeerBenchmarkGroups.UserDriven) => new()
    {
        TenantId = Tenant, Group = group, MonthEndUtc = new DateTime(year, month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1),
        OtherOrganizations = 14, OwnSucceeded = own ? 30 : null, OwnFailed = own ? 1 : null,
        Duration = new PeerBenchmarkTrendMetric { Own = own ? 1700 : null, Typical = 1900, P25 = 1500, P75 = 2300, BetterThanPct = own ? 60 : null },
        SuccessRate = new PeerBenchmarkTrendMetric { Own = own ? 96.8 : null, Typical = 95, P25 = 90, P75 = 98, BetterThanPct = own ? 55 : null },
    };

    private static Mock<IPeerBenchmarkRepository> StoredWithMonths(DateTime? computedAtUtc, params PeerBenchmarkMonthPoint[] months)
    {
        var repo = Stored(computedAtUtc: computedAtUtc);
        repo.Setup(r => r.GetMonthsAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync(months.ToList());
        return repo;
    }

    private static List<string> MonthKeys(JsonElement months) => months.EnumerateArray().Select(m => m.GetProperty("month").GetString()!).ToList();

    [Fact]
    public async Task Pro_gets_the_finished_months_and_the_current_month_so_far()
    {
        var repo = StoredWithMonths(null,
            Finished(2026, 10), Finished(2026, 11, own: false), Finished(2026, 11, group: PeerBenchmarkGroups.PreProvisioning));

        var body = Body(await RunAsync(Caller("Member"), switchOn: true, ProConfig(), repo));

        Assert.Equal(90, body.GetProperty("retentionDays").GetInt32());
        var months = body.GetProperty("groups")[0].GetProperty("months");
        Assert.Equal(new[] { "2026-10", "2026-11", "2026-12" }, MonthKeys(months));
        Assert.False(months[0].GetProperty("soFar").GetBoolean());
        Assert.Equal(30, months[0].GetProperty("ownSucceeded").GetInt32());
        Assert.Equal(1700, months[0].GetProperty("duration").GetProperty("own").GetDouble());
        Assert.Equal(60, months[0].GetProperty("duration").GetProperty("betterThanPct").GetDouble());
        // November's own row went with the retention: the other organizations stay, the own value is absent.
        Assert.False(months[1].TryGetProperty("ownSucceeded", out _));
        Assert.False(months[1].GetProperty("duration").TryGetProperty("own", out _));
        Assert.False(months[1].GetProperty("duration").TryGetProperty("betterThanPct", out _));
        Assert.Equal(1900, months[1].GetProperty("duration").GetProperty("typical").GetDouble());
        // December is the comparison of the tiles.
        Assert.True(months[2].GetProperty("soFar").GetBoolean());
        Assert.Equal(41, months[2].GetProperty("ownSucceeded").GetInt32());
        Assert.Equal(1820, months[2].GetProperty("duration").GetProperty("own").GetDouble());
        Assert.Equal(95, months[2].GetProperty("successRate").GetProperty("own").GetDouble());
    }

    [Fact]
    public async Task Community_gets_neither_months_nor_the_retention_and_reads_no_month()
    {
        var repo = StoredWithMonths(null, Finished(2026, 11));

        var body = Body(await RunAsync(Caller("Member"), switchOn: true, TenantConfiguration.CreateDefault(Tenant), repo));

        Assert.False(body.TryGetProperty("retentionDays", out _));
        Assert.False(body.GetProperty("groups")[0].TryGetProperty("months", out _));
        repo.Verify(r => r.GetMonthsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_finished_month_replaces_a_comparison_computed_before_its_end()
    {
        // The last computation could not write the comparison after November ended.
        var repo = StoredWithMonths(new DateTime(2026, 11, 30, 2, 4, 0, DateTimeKind.Utc), Finished(2026, 10), Finished(2026, 11));

        var body = Body(await RunAsync(Caller("Member"), switchOn: true, ProConfig(), repo));

        var months = body.GetProperty("groups")[0].GetProperty("months");
        Assert.Equal(new[] { "2026-10", "2026-11" }, MonthKeys(months));
        Assert.All(months.EnumerateArray(), m => Assert.False(m.GetProperty("soFar").GetBoolean()));
        Assert.Equal(1700, months[1].GetProperty("duration").GetProperty("own").GetDouble());
    }

    [Theory]
    [InlineData(12)]
    [InlineData(14)]
    public async Task Pro_gets_at_most_twelve_points_the_newest_eleven_finished_months_and_the_current_one(int finishedMonths)
    {
        // Finished months up to November: as many as the history can keep, and more.
        var finished = Enumerable.Range(1, finishedMonths)
            .Select(i => new DateTime(2026, 12, 1).AddMonths(-i))
            .Select(m => Finished(m.Year, m.Month))
            .ToArray();

        var body = Body(await RunAsync(Caller("Member"), switchOn: true, ProConfig(), StoredWithMonths(null, finished)));

        var months = body.GetProperty("groups")[0].GetProperty("months");
        var keys = MonthKeys(months);
        Assert.Equal(12, keys.Count);
        Assert.Equal("2026-01", keys[0]);
        Assert.Equal("2026-11", keys[^2]);
        Assert.Equal("2026-12", keys[^1]);
        Assert.Equal(11, months.EnumerateArray().Count(m => !m.GetProperty("soFar").GetBoolean()));
        Assert.True(months[11].GetProperty("soFar").GetBoolean());
    }

    [Fact]
    public async Task A_tenant_that_never_deletes_has_a_retention_of_zero()
    {
        var body = Body(await RunAsync(Caller("Member"), switchOn: true, ProConfig(retentionDays: 0), StoredWithMonths(null)));

        Assert.Equal(0, body.GetProperty("retentionDays").GetInt32());
        Assert.Equal(new[] { "2026-12" }, MonthKeys(body.GetProperty("groups")[0].GetProperty("months")));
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

    private static Mock<IPeerBenchmarkRepository> Stored(bool viewOnly = false, DateTime? computedAtUtc = null)
    {
        var repo = new Mock<IPeerBenchmarkRepository>();
        repo.Setup(r => r.GetResultAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync(() => new PeerBenchmarkTenantResult
        {
            TenantId = Tenant,
            ComputedAtUtc = computedAtUtc ?? new DateTime(2026, 12, 17, 2, 4, 0, DateTimeKind.Utc),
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
