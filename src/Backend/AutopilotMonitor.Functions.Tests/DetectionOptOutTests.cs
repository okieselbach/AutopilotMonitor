using System.Net;
using System.Text.Json;
using AutopilotMonitor.Functions.Functions.Annotations;
using AutopilotMonitor.Functions.Functions.Apps;
using AutopilotMonitor.Functions.Functions.Metrics;
using AutopilotMonitor.Functions.Functions.Raw;
using AutopilotMonitor.Functions.Functions.Sessions;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Vulnerability;
using AutopilotMonitor.Shared.Pagination;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Http;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Detection-improvement opt-out (DPA purpose 4): a platform-role read without a tenant filter leaves an opted-out
/// tenant's sessions out; a read that names the tenant (or a session) is the support path and keeps them; delegated
/// and tenant callers are never affected.
/// </summary>
public class DetectionOptOutTests
{
    private const string Visible = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
    private const string OptedOut = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
    private const string Home = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";

    // ── callers ──────────────────────────────────────────────────────────────

    private static RequestContext GlobalAdmin() => new()
    {
        TenantId = Home, TargetTenantId = Home, UserPrincipalName = "ga@contoso.com", IsGlobalAdmin = true, UserRole = "GlobalAdmin",
    };

    private static RequestContext GlobalReader() => new()
    {
        TenantId = Home, TargetTenantId = Home, UserPrincipalName = "reader@contoso.com", IsGlobalReader = true, UserRole = "GlobalReader",
    };

    private static RequestContext DelegatedReader() => new()
    {
        TenantId = Home, TargetTenantId = Home, UserPrincipalName = "msp@contoso.com", IsDelegatedReader = true,
        AllowedTenantIds = new[] { Visible, OptedOut },
    };

    private static RequestContext TenantAdmin(string tenantId) => new()
    {
        TenantId = tenantId, TargetTenantId = tenantId, UserPrincipalName = "admin@contoso.com", IsTenantAdmin = true,
        UserRole = Constants.TenantRoles.Admin,
    };

    // ── the service ──────────────────────────────────────────────────────────

    public static TheoryData<string> PlatformRoles => new() { "GlobalAdmin", "GlobalReader" };

    private static RequestContext PlatformRole(string role) => role == "GlobalAdmin" ? GlobalAdmin() : GlobalReader();

    [Theory]
    [MemberData(nameof(PlatformRoles))]
    public async Task HiddenTenants_PlatformRoleWithoutFilter_IsTheOptOutSet_AndTheResponseCountsIt(string role)
    {
        var http = new DefaultHttpContext();

        var hidden = await OptOutDoubles.Of(OptedOut).HiddenTenantsAsync(Req(PlatformRole(role), string.Empty, http), explicitTenantId: null);

        Assert.True(hidden.Contains(OptedOut.ToUpperInvariant()));
        Assert.False(hidden.Contains(Visible));
        Assert.Equal("1", http.Response.Headers[DetectionOptOutService.HiddenTenantsHeader].ToString());
        Assert.False(http.Response.Headers.ContainsKey(DetectionOptOutService.SupportOnlyHeader));
    }

    [Fact]
    public async Task HiddenTenants_NothingOptedOut_LeavesTheResponseWithoutHeader()
    {
        var http = new DefaultHttpContext();

        Assert.Empty(await OptOutDoubles.None().HiddenTenantsAsync(Req(GlobalAdmin(), string.Empty, http), explicitTenantId: null));
        Assert.False(http.Response.Headers.ContainsKey(DetectionOptOutService.HiddenTenantsHeader));
    }

    [Theory]
    [InlineData(OptedOut, true)]
    [InlineData(Visible, false)]
    public async Task HiddenTenants_PlatformRoleNamingATenant_HidesNothing_AndMarksAnOptedOutOneSupportOnly(string named, bool marked)
    {
        var http = new DefaultHttpContext();

        Assert.Empty(await OptOutDoubles.Of(OptedOut).HiddenTenantsAsync(Req(GlobalReader(), string.Empty, http), explicitTenantId: named.ToUpperInvariant()));
        Assert.Equal(marked, http.Response.Headers[DetectionOptOutService.SupportOnlyHeader].ToString() == "true");
        Assert.False(http.Response.Headers.ContainsKey(DetectionOptOutService.HiddenTenantsHeader));
    }

    [Fact]
    public async Task HiddenTenants_DelegatedOrTenantCaller_IsEmpty_WithoutReadingTheSnapshot_OrAHeader()
    {
        var reads = 0;
        var service = new DetectionOptOutService(() =>
        {
            reads++;
            return Task.FromResult<IReadOnlySet<string>>(new HashSet<string> { OptedOut });
        });
        var http = new DefaultHttpContext();

        Assert.Empty(await service.HiddenTenantsAsync(Req(DelegatedReader(), string.Empty, http), explicitTenantId: null));
        Assert.Empty(await service.HiddenTenantsAsync(Req(DelegatedReader(), string.Empty, http), explicitTenantId: OptedOut));
        Assert.Empty(await service.HiddenTenantsAsync(Req(TenantAdmin(OptedOut), string.Empty, http), explicitTenantId: null));
        Assert.Empty(await service.HiddenTenantsAsync(Req(TenantAdmin(OptedOut), string.Empty, http), explicitTenantId: OptedOut));
        Assert.Equal(0, reads);
        Assert.Empty(http.Response.Headers);
    }

    [Fact]
    public async Task HiddenTenants_UnreadableSnapshot_FailsClosed()
    {
        var service = new DetectionOptOutService(() => Task.FromException<IReadOnlySet<string>>(new InvalidOperationException("storage down")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.HiddenTenantsAsync(Req(GlobalAdmin(), string.Empty), explicitTenantId: null));
        // Naming a tenant reads the snapshot too (for the support-only marker), like a session read by id.
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.HiddenTenantsAsync(Req(GlobalAdmin(), string.Empty), explicitTenantId: Visible));
    }

    [Fact]
    public void Without_DropsHiddenRows_AndKeepsTheContinuation()
    {
        var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { OptedOut };
        var page = new RawPage<SessionSummary>(new List<SessionSummary> { Session(Visible), Session(OptedOut.ToUpperInvariant()) }, "next");

        var visible = DetectionOptOutService.Without(page, hidden, s => s.TenantId);

        Assert.Equal(Visible, Assert.Single(visible.Items).TenantId);
        Assert.Equal("next", visible.NextRawToken);
        Assert.Same(page, DetectionOptOutService.Without(page, new HashSet<string>(), s => s.TenantId));
    }

    [Fact]
    public void CacheKey_IsIndependentOfOrderAndCase_AndEmptyWithoutHiddenTenants()
    {
        var one = DetectionOptOutService.CacheKey(new HashSet<string> { OptedOut.ToUpperInvariant(), Visible });
        var two = DetectionOptOutService.CacheKey(new HashSet<string> { Visible, OptedOut });

        Assert.Equal(one, two);
        Assert.Equal(string.Empty, DetectionOptOutService.CacheKey(null));
        Assert.Equal(string.Empty, DetectionOptOutService.CacheKey(new HashSet<string>()));
    }

    // ── platform-scope routes: one setup per route, three callers each ──────

    public static TheoryData<string> Routes => new()
    {
        "global/sessions",
        "global/search/sessions",
        "global/raw/sessions",
        "global/raw/events",
        "global/search/sessions-by-event",
        "global/search/sessions-by-cve",
        "global/session-annotations",
        "global/metrics/geographic/sessions",
        "global/apps/sessions",
        "search/quick",
    };

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task PlatformRoleWithoutTenantFilter_LeavesTheOptedOutTenantOut(string route)
    {
        var http = new DefaultHttpContext();

        var tenants = await TenantsReachedAsync(route, GlobalAdmin(), tenantFilter: null, http);

        Assert.Contains(Visible, tenants);
        Assert.DoesNotContain(OptedOut, tenants, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("1", http.Response.Headers[DetectionOptOutService.HiddenTenantsHeader].ToString());
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task NamingTheTenant_IsTheSupportPath_AndKeepsIt(string route)
    {
        if (route == "search/quick") return; // the typeahead takes no tenant filter

        var http = new DefaultHttpContext();

        var tenants = await TenantsReachedAsync(route, GlobalAdmin(), tenantFilter: OptedOut, http);

        Assert.Contains(OptedOut, tenants);
        Assert.Equal("true", http.Response.Headers[DetectionOptOutService.SupportOnlyHeader].ToString());
        Assert.False(http.Response.Headers.ContainsKey(DetectionOptOutService.HiddenTenantsHeader));
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task DelegatedCaller_IsNeverFiltered(string route)
    {
        var http = new DefaultHttpContext();

        var tenants = await TenantsReachedAsync(route, DelegatedReader(), tenantFilter: null, http);

        Assert.Contains(OptedOut, tenants);
        Assert.False(http.Response.Headers.ContainsKey(DetectionOptOutService.HiddenTenantsHeader));
        Assert.False(http.Response.Headers.ContainsKey(DetectionOptOutService.SupportOnlyHeader));
    }

    /// <summary>
    /// Runs one route against repositories that hold a session of <see cref="Visible"/> and one of
    /// <see cref="OptedOut"/>, and returns the tenants whose data reached the caller; the response headers
    /// the handler set land on <paramref name="http"/>.
    /// </summary>
    private static async Task<IReadOnlyList<string>> TenantsReachedAsync(string route, RequestContext caller, string? tenantFilter, HttpContext http)
    {
        var optOut = OptOutDoubles.Of(OptedOut);
        var tenantQuery = tenantFilter == null ? string.Empty : $"tenantId={tenantFilter}";
        var sessions = new Mock<ISessionRepository>();

        switch (route)
        {
            case "global/sessions":
            {
                // The fan-out leaves the set out before the merge (CrossTenantFanOutTests); the double honours it
                // the same way, so what reaches the caller shows the handler handed over the right one.
                sessions.Setup(r => r.GetAllSessionsPageAsync(It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<int>(), It.IsAny<string?>(),
                        It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IEnumerable<string>?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((string? _, int? _, int _, string? _, IReadOnlyCollection<string>? _, IEnumerable<string>? _,
                            IReadOnlyCollection<string>? hidden, CancellationToken _) =>
                        DetectionOptOutService.Without(BothTenants(), HiddenSet(hidden ?? Array.Empty<string>()), s => s.TenantId));
                var function = new GetAllSessionsFunction(NullLogger<GetAllSessionsFunction>.Instance, sessions.Object, optOut);
                return TenantIds(await function.Run(Req(caller, tenantQuery, http)), "sessions");
            }
            case "global/search/sessions":
            {
                // The search skips the set while it fills the page (SessionSearchFillStorageTests); the double
                // honours it the same way, so what reaches the caller shows the handler handed over the right one.
                sessions.Setup(r => r.SearchSessionsPageAsync(It.IsAny<string?>(), It.IsAny<SessionSearchFilter>(), It.IsAny<int>(), It.IsAny<string?>(),
                        It.IsAny<IReadOnlyCollection<string>>()))
                    .ReturnsAsync((string? _, SessionSearchFilter _, int _, string? _, IReadOnlyCollection<string> hidden) =>
                        DetectionOptOutService.Without(BothTenants(), HiddenSet(hidden), s => s.TenantId));
                var function = new SearchSessionsFunction(NullLogger<SearchSessionsFunction>.Instance, sessions.Object, optOut, TelemetryDoubles.None());
                return TenantIds(await function.RunGlobal(Req(caller, tenantQuery, http)), "sessions");
            }
            case "global/raw/sessions":
            {
                sessions.Setup(r => r.SearchSessionsRawPageAsync(It.IsAny<string?>(), It.IsAny<SessionSearchFilter>(), It.IsAny<int>(), It.IsAny<string?>(),
                        It.IsAny<IReadOnlyCollection<string>>()))
                    .ReturnsAsync((string? _, SessionSearchFilter _, int _, string? _, IReadOnlyCollection<string> hidden) =>
                        DetectionOptOutService.Without(
                            new RawPage<IReadOnlyDictionary<string, object?>>(new[] { RawRow(Visible), RawRow(OptedOut) }, null),
                            HiddenSet(hidden), r => r["PartitionKey"] as string));
                var function = new QueryRawSessionsFunction(NullLogger<QueryRawSessionsFunction>.Instance, sessions.Object, optOut, TelemetryDoubles.None());
                return TenantIds(await function.RunGlobal(Req(caller, tenantQuery, http)), "sessions", "PartitionKey");
            }
            case "global/raw/events":
            {
                sessions.Setup(r => r.GetEventTypeIndexPageAsync(It.IsAny<string?>(), "agent_started", It.IsAny<string?>(), It.IsAny<string?>(),
                        It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<string?>()))
                    .ReturnsAsync(new RawPage<EventTypeIndexEntry>(new[] { new EventTypeIndexEntry(Visible, "s1"), new EventTypeIndexEntry(OptedOut, "s2") }, null));
                sessions.Setup(r => r.GetSessionEventsRawByTypeAsync(It.IsAny<string>(), It.IsAny<string>(), "agent_started", It.IsAny<int>(),
                        It.IsAny<DateTime?>(), It.IsAny<DateTime?>()))
                    .ReturnsAsync((string tenant, string _, string _, int _, DateTime? _, DateTime? _) =>
                        new List<IReadOnlyDictionary<string, object?>> { RawRow(tenant) });
                var function = new QueryRawEventsFunction(NullLogger<QueryRawEventsFunction>.Instance, sessions.Object, optOut);
                var query = string.Join("&", new[] { "eventType=agent_started", tenantQuery }.Where(p => p.Length > 0));
                return TenantIds(await function.RunGlobal(Req(caller, query, http)), "events", "PartitionKey");
            }
            case "global/search/sessions-by-event":
            {
                // The walk skips the set while it fills the page (SessionIndexJoinFillStorageTests); the double honours it.
                sessions.Setup(r => r.SearchSessionsByEventPageAsync(It.IsAny<string?>(), "agent_started", It.IsAny<int>(), It.IsAny<string?>(),
                        It.IsAny<IReadOnlyCollection<string>>()))
                    .ReturnsAsync((string? _, string _, int _, string? _, IReadOnlyCollection<string> hidden) =>
                        DetectionOptOutService.Without(BothTenants(), HiddenSet(hidden), s => s.TenantId));
                var function = new SearchSessionsByEventFunction(NullLogger<SearchSessionsByEventFunction>.Instance, sessions.Object, optOut, TelemetryDoubles.None());
                var query = string.Join("&", new[] { "eventType=agent_started", tenantQuery }.Where(p => p.Length > 0));
                return TenantIds(await function.RunGlobal(Req(caller, query, http)), "sessions");
            }
            case "global/search/sessions-by-cve":
            {
                sessions.Setup(r => r.SearchSessionsByCvePageAsync(It.IsAny<string?>(), "CVE-2024-12345", It.IsAny<double?>(), It.IsAny<string?>(),
                        It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>>()))
                    .ReturnsAsync((string? _, string _, double? _, string? _, int _, string? _, IReadOnlyCollection<string> hidden) =>
                        DetectionOptOutService.Without(
                            new RawPage<CveSessionHit>(
                                BothTenants().Items.Select(s => new CveSessionHit(s, new CveSessionExposure { CvssScore = 7.5 })).ToList(), null),
                            HiddenSet(hidden), h => h.Session.TenantId));
                var function = new SearchSessionsByCveFunction(NullLogger<SearchSessionsByCveFunction>.Instance, sessions.Object, optOut, TelemetryDoubles.None());
                var query = string.Join("&", new[] { "cveId=CVE-2024-12345", tenantQuery }.Where(p => p.Length > 0));
                return TenantIds(await function.RunGlobal(Req(caller, query, http)), "sessions");
            }
            case "global/session-annotations":
            {
                var annotations = new Mock<ISessionAnnotationRepository>();
                // The scan skips the set while it fills the page (SessionAnnotationFillStorageTests); the double honours it.
                annotations.Setup(r => r.QueryPageAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                        It.IsAny<string?>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<string?>(),
                        It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<bool>()))
                    .ReturnsAsync((string? _, string? _, string? _, string? _, string? _, DateTime? _, DateTime? _, int _, string? _,
                            IReadOnlyCollection<string> hidden, bool _) =>
                        DetectionOptOutService.Without(
                            new RawPage<SessionAnnotation>(new List<SessionAnnotation> { Annotation(Visible), Annotation(OptedOut) }, null),
                            HiddenSet(hidden), a => a.TenantId));
                var function = new ListSessionAnnotationsFunction(NullLogger<ListSessionAnnotationsFunction>.Instance, annotations.Object, optOut, TelemetryDoubles.None());
                return TenantIds(await function.Run(Req(caller, tenantQuery, http)), "annotations");
            }
            case "global/metrics/geographic/sessions":
            {
                var maintenance = new Mock<IMaintenanceRepository>();
                maintenance.Setup(r => r.GetSessionsByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new List<SessionSummary> { Session(Visible), Session(OptedOut) });
                var metrics = new Mock<IMetricsRepository>();
                metrics.Setup(r => r.GetGeoAppInstallSummariesAsync(It.IsAny<DateTime>(), It.IsAny<string?>()))
                    .ReturnsAsync(new List<AppInstallSummary>());
                var function = new GetGlobalGeographicLocationSessionsFunction(
                    NullLogger<GetGlobalGeographicLocationSessionsFunction>.Instance, maintenance.Object, metrics.Object, optOut);
                var query = string.Join("&", new[] { "country=DE", "full=1", tenantQuery }.Where(p => p.Length > 0));
                return TenantIds(await function.Run(Req(caller, query, http), CancellationToken.None), "sessions");
            }
            case "global/apps/sessions":
            {
                // What reaches the caller here is the session each install row joins to.
                var metrics = new Mock<IMetricsRepository>();
                metrics.Setup(r => r.GetAppsDashboardSummariesAsync(It.IsAny<DateTime>(), It.IsAny<string?>()))
                    .ReturnsAsync(new List<AppInstallSummary> { Install(Visible, "s1"), Install(OptedOut, "s2") });
                var read = new List<string>();
                sessions.Setup(r => r.GetSessionAsync(It.IsAny<string>(), It.IsAny<string>()))
                    .ReturnsAsync((string tenant, string _) => { lock (read) read.Add(tenant); return Session(tenant); });
                var function = new GetGlobalAppSessionsFunction(NullLogger<GetGlobalAppSessionsFunction>.Instance, metrics.Object, sessions.Object, optOut);
                var query = string.Join("&", new[] { "appName=Contoso%20App", tenantQuery }.Where(p => p.Length > 0));
                var response = await function.Run(Req(caller, query, http));
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                return read;
            }
            case "search/quick":
            {
                // The scan applies the set (CrossTenantFanOutTests); here: the handler hands over the right one.
                IReadOnlyCollection<string>? handedOver = null;
                sessions.Setup(r => r.QuickSearchSessionsAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IReadOnlyCollection<string>?>()))
                    .Callback((string? _, string _, int _, IReadOnlyCollection<string>? hidden) => handedOver = hidden)
                    .ReturnsAsync(new List<QuickSearchResult>());
                var rateLimiter = new RateLimitService(new MemoryCache(new MemoryCacheOptions()), NullLogger<RateLimitService>.Instance);
                var function = new QuickSearchSessionsFunction(NullLogger<QuickSearchSessionsFunction>.Instance, sessions.Object, rateLimiter, optOut);
                var response = await function.Run(Req(caller, "q=laptop", http));
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var hiddenSet = new HashSet<string>(handedOver ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
                return new[] { Visible, OptedOut }.Where(t => !hiddenSet.Contains(t)).ToList();
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(route), route, "no setup for this route");
        }
    }

    // ── the support path by session id ───────────────────────────────────────

    [Theory]
    [InlineData(OptedOut, true)]
    [InlineData(Visible, false)]
    public async Task GetSession_PlatformRole_IsMarkedSupportOnly_ForAnOptedOutTenant(string sessionTenant, bool marked)
    {
        var json = await GetSessionJsonAsync(GlobalAdmin(), sessionTenant);

        Assert.Equal(marked, json.TryGetProperty("tenantDetectionImprovementOptOut", out var flag) && flag.GetBoolean());
        Assert.Equal(sessionTenant, json.GetProperty("session").GetProperty("tenantId").GetString());
    }

    [Fact]
    public async Task GetSession_TenantCaller_NeverSeesTheMarker()
    {
        var json = await GetSessionJsonAsync(TenantAdmin(OptedOut), OptedOut);

        Assert.False(json.TryGetProperty("tenantDetectionImprovementOptOut", out _));
    }

    private static async Task<JsonElement> GetSessionJsonAsync(RequestContext caller, string sessionTenant)
    {
        var sessions = new Mock<ISessionRepository>();
        sessions.Setup(r => r.ResolveSessionTenantIdAsync("s1")).ReturnsAsync(sessionTenant);
        sessions.Setup(r => r.GetSessionAsync(sessionTenant, "s1")).ReturnsAsync(Session(sessionTenant));
        var configRepo = new Mock<IConfigRepository>();
        var function = new GetSessionFunction(NullLogger<GetSessionFunction>.Instance, sessions.Object, OptOutDoubles.Of(OptedOut),
            new TenantConfigurationService(configRepo.Object, NullLogger<TenantConfigurationService>.Instance, new MemoryCache(new MemoryCacheOptions())),
            new AdminConfigurationService(configRepo.Object, NullLogger<AdminConfigurationService>.Instance, new MemoryCache(new MemoryCacheOptions())));

        var response = await function.Run(Req(caller, string.Empty), "s1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Body(response);
    }

    // ── the live broadcast of new sessions ───────────────────────────────────

    [Fact]
    public async Task NewSessionBroadcast_SkipsOptedOutTenants_AndAnUnreadableSet()
    {
        var logger = NullLogger.Instance;
        var broken = new DetectionOptOutService(() => Task.FromException<IReadOnlySet<string>>(new InvalidOperationException("storage down")));

        Assert.True(await RegisterSessionFunction.BroadcastToGlobalAdminsAsync(OptOutDoubles.Of(OptedOut), Visible, logger));
        Assert.False(await RegisterSessionFunction.BroadcastToGlobalAdminsAsync(OptOutDoubles.Of(OptedOut), OptedOut, logger));
        Assert.False(await RegisterSessionFunction.BroadcastToGlobalAdminsAsync(broken, Visible, logger));
    }

    // ── query_table: every tenant key shape ──────────────────────────────────

    public static TheoryData<string, TableEntity, bool> RawRows => new()
    {
        { "PartitionKey = tenant", new TableEntity(OptedOut, "config"), true },
        { "composite PartitionKey", new TableEntity($"{OptedOut}_11111111-2222-3333-4444-555555555555", "0001"), true },
        { "RowKey = tenant", new TableEntity("2026-11-30", OptedOut), true },
        { "TenantId column", new TableEntity("reports", "r1") { ["TenantId"] = OptedOut.ToUpperInvariant() }, true },
        { "other tenant", new TableEntity(Visible, "config") { ["TenantId"] = Visible }, false },
        { "global row", new TableEntity("global", "summary"), false },
        { "non-string TenantId column", new TableEntity("reports", "r2") { ["TenantId"] = Guid.Parse(OptedOut) }, false },
    };

    [Theory]
    [MemberData(nameof(RawRows))]
    public void RawTableRow_IsHidden_ByAnyTenantKeyShape(string shape, TableEntity row, bool hidden)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { OptedOut };

        Assert.True(hidden == TableQueryFunction.IsHiddenRow(row, set), shape);
        Assert.False(TableQueryFunction.IsHiddenRow(row, new HashSet<string>()), shape);
    }

    [Theory]
    [InlineData(OptedOut, OptedOut)]
    [InlineData(OptedOut + "_11111111-2222-3333-4444-555555555555", OptedOut)]
    [InlineData("reports", null)]
    [InlineData("global_rule-1", null)]
    [InlineData(null, null)]
    public void RawTablePartitionKey_NamesATenantOrSession_OnlyAsAGuid(string? partitionKey, string? named)
        => Assert.Equal(named, TableQueryFunction.IdNamedBy(partitionKey));

    // ── helpers ──────────────────────────────────────────────────────────────

    /// <param name="http">The HTTP context the worker would hand over; the handler's response headers land on it.</param>
    private static HttpRequestData Req(RequestContext caller, string query, HttpContext? http = null)
    {
        var (req, context) = EndpointHarness.Request(caller.TenantId, queryString: query.Length == 0 ? string.Empty : "?" + query, requestContext: caller);
        if (http != null) context.Items["HttpRequestContext"] = http;
        return req;
    }

    private static SessionSummary Session(string tenantId) => new()
    {
        SessionId = tenantId == Visible ? "s1" : "s2",
        TenantId = tenantId,
        StartedAt = DateTime.UtcNow.AddHours(-1),
        Status = SessionStatus.Succeeded,
        GeoCountry = "DE",
    };

    private static RawPage<SessionSummary> BothTenants()
        => new(new List<SessionSummary> { Session(Visible), Session(OptedOut) }, null);

    private static IReadOnlySet<string> HiddenSet(IReadOnlyCollection<string> hidden)
        => new HashSet<string>(hidden, StringComparer.OrdinalIgnoreCase);

    private static IReadOnlyDictionary<string, object?> RawRow(string tenantId)
        => new Dictionary<string, object?> { ["PartitionKey"] = tenantId, ["RowKey"] = "row", ["TenantId"] = tenantId };

    private static SessionAnnotation Annotation(string tenantId) => new()
    {
        TenantId = tenantId, SessionId = tenantId == Visible ? "s1" : "s2", Lane = "operator", Verdict = "correct",
        AuthorUpn = "ga@contoso.com", CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
    };

    private static AppInstallSummary Install(string tenantId, string sessionId) => new()
    {
        TenantId = tenantId, SessionId = sessionId, AppName = "Contoso App", Source = AppInstallSources.Ime,
        StartedAt = DateTime.UtcNow.AddHours(-1), Status = "Succeeded",
    };

    private static JsonElement Body(HttpResponseData response)
    {
        response.Body.Position = 0;
        using var doc = JsonDocument.Parse(response.Body);
        return doc.RootElement.Clone();
    }

    private static IReadOnlyList<string> TenantIds(HttpResponseData response, string array, string tenantKey = "tenantId")
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Body(response).GetProperty(array).EnumerateArray()
            .Select(item => item.EnumerateObject().First(p => string.Equals(p.Name, tenantKey, StringComparison.OrdinalIgnoreCase)).Value.GetString()!)
            .ToList();
    }
}
