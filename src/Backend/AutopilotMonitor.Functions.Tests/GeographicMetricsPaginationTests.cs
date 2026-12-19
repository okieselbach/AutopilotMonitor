using System.Collections.Specialized;
using System.Net;
using System.Text.Json;
using AutopilotMonitor.Functions.Functions.Metrics;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Pagination;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Paging of the geographic metrics: without pageSize both routes answer as before (the portal
/// map); with it, the pages cut one fixed order without gap or duplicate, every page's window
/// ends at the instant the first page pinned, and a token opens only the request it was issued for.
/// </summary>
public class GeographicMetricsPaginationTests
{
    private const string HomeTenant = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string OtherTenant = "7b7b46b3-41c3-4a3a-8b2c-7e0a2b3c4d5e";
    private const string FleetTenant = "00000000-0000-0000-0000-000000000fe0";

    /// <summary>The physical locations in the order the answer must list them: count descending, then key.</summary>
    private static readonly string[] ExpectedOrder =
    {
        "Berlin, R, DE", "Hamburg, R, DE", "Munich, R, DE", "Cologne, R, DE", "Dresden, R, DE", "Essen, R, DE",
    };

    /// <summary>
    /// Ties are listed against key order here (Munich before Hamburg, Essen before Cologne), so a sort
    /// without the key tie-break would keep this insertion order and fail the expected order.
    /// </summary>
    private static List<SessionSummary> Fleet() =>
    [
        S("Munich"), S("Munich"), S("Essen"), S("Berlin"), S("Berlin"), S("Berlin"),
        S("Hamburg"), S("Hamburg"), S("Dresden"), S("Cologne"),
        S("Frankfurt", cloudPc: true), S("Amsterdam", cloudPc: true),
    ];

    private static SessionSummary S(string city, bool cloudPc = false, DateTime? startedAt = null) => new()
    {
        TenantId = FleetTenant,
        SessionId = Guid.NewGuid().ToString(),
        Status = SessionStatus.Succeeded,
        StartedAt = startedAt ?? DateTime.UtcNow.AddHours(-2),
        DurationSeconds = 1800,
        GeoCountry = "DE",
        GeoRegion = "R",
        GeoCity = city,
        GeoLoc = "50.1,8.6",
        IsCloudPc = cloudPc,
    };

    // ---------------------------------------------------------------- unpaged

    [Fact]
    public async Task Without_pageSize_the_answer_is_whole_and_carries_no_paging_keys()
    {
        var store = new GeoStore(Fleet());

        var response = await RunGlobal(store, GlobalAdmin(HomeTenant), "?days=30");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = Json(response);
        Assert.False(body.RootElement.TryGetProperty("nextLink", out _));
        Assert.False(body.RootElement.TryGetProperty("totalLocations", out _));
        Assert.Equal(ExpectedOrder, Keys(body, "locations"));
        Assert.Equal(new[] { "Amsterdam, R, DE", "Frankfurt, R, DE" }, Keys(body, "cloudPcLocations"));

        // The unpaged window keeps its end a day ahead of now, for agent clocks that run ahead.
        var (start, end) = Assert.Single(store.Windows);
        Assert.Equal(TimeSpan.FromDays(31), end - start);
    }

    [Fact]
    public void Groupings_and_the_continuation_rule_are_read_as_before()
    {
        Assert.Equal("country", GeographicMetricsPagination.ParseQuery(Query("groupBy=Country"), global: true).GroupBy);
        Assert.Equal("region", GeographicMetricsPagination.ParseQuery(Query("groupBy=region"), global: true).GroupBy);
        Assert.Equal("city", GeographicMetricsPagination.ParseQuery(Query("groupBy=street"), global: true).GroupBy);
        Assert.Equal("city", GeographicMetricsPagination.ParseQuery(Query(""), global: true).GroupBy);

        // A continuation without pageSize is dropped; a tenantId on the tenant route is no filter.
        Assert.Null(GeographicMetricsPagination.ParseQuery(Query("continuation=abc"), global: true).Continuation);
        Assert.Null(GeographicMetricsPagination.ParseQuery(Query($"tenantId={OtherTenant}"), global: false).FilterTenantId);
        Assert.NotNull(GeographicMetricsPagination.ParseQuery(Query("pageSize=0"), global: true).Error);
    }

    // ---------------------------------------------------------------- paged

    [Fact]
    public async Task Pages_cut_one_order_without_gap_or_duplicate()
    {
        var store = new GeoStore(Fleet());
        var caller = GlobalAdmin(HomeTenant);

        var page1 = await RunGlobal(store, caller, "?days=30&pageSize=2");
        using var body1 = Json(page1);
        Assert.Equal(ExpectedOrder[..2], Keys(body1, "locations"));
        Assert.Equal(6, body1.RootElement.GetProperty("totalLocations").GetInt32());
        Assert.Equal(2, Keys(body1, "cloudPcLocations").Length);
        var next1 = body1.RootElement.GetProperty("nextLink").GetString()!;
        Assert.StartsWith("/api/global/metrics/geographic?pageSize=2&continuation=", next1);
        Assert.EndsWith("&days=30&groupBy=city", next1);

        using var body2 = Json(await RunGlobal(store, caller, QueryOf(next1)));
        Assert.Equal(ExpectedOrder[2..4], Keys(body2, "locations"));
        Assert.Empty(Keys(body2, "cloudPcLocations"));
        var next2 = body2.RootElement.GetProperty("nextLink").GetString()!;

        using var body3 = Json(await RunGlobal(store, caller, QueryOf(next2)));
        Assert.Equal(ExpectedOrder[4..], Keys(body3, "locations"));
        Assert.False(body3.RootElement.TryGetProperty("nextLink", out _));
    }

    [Fact]
    public async Task A_session_that_starts_while_the_caller_pages_moves_no_row()
    {
        var store = new GeoStore(Fleet());
        var caller = GlobalAdmin(HomeTenant);

        using var body1 = Json(await RunGlobal(store, caller, "?days=30&pageSize=2"));
        var next = body1.RootElement.GetProperty("nextLink").GetString()!;

        // Three new enrollments in Essen would lift it from the last place to the first.
        store.Sessions.AddRange(Enumerable.Range(0, 3).Select(_ => S("Essen", startedAt: DateTime.UtcNow.AddSeconds(1))));

        using var body2 = Json(await RunGlobal(store, caller, QueryOf(next)));
        Assert.Equal(ExpectedOrder[2..4], Keys(body2, "locations"));
        Assert.Equal(store.Windows[0], store.Windows[1]);
    }

    [Fact]
    public async Task A_token_opens_only_the_request_it_was_issued_for()
    {
        var store = new GeoStore(Fleet());
        using var body1 = Json(await RunGlobal(store, GlobalAdmin(HomeTenant), "?days=30&pageSize=2"));
        var next = body1.RootElement.GetProperty("nextLink").GetString()!;
        var token = Query(QueryOf(next)[1..])["continuation"]!;

        // Another grouping, window or tenant filter, another caller, a changed token, the other route.
        Assert.Equal(HttpStatusCode.BadRequest, (await RunGlobal(store, GlobalAdmin(HomeTenant), QueryOf(next).Replace("groupBy=city", "groupBy=country"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await RunGlobal(store, GlobalAdmin(HomeTenant), QueryOf(next).Replace("days=30", "days=31"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await RunGlobal(store, GlobalAdmin(HomeTenant), QueryOf(next) + $"&tenantId={FleetTenant}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await RunGlobal(store, GlobalAdmin(OtherTenant), QueryOf(next))).StatusCode);
        var changed = token[..^2] + (token[^2] == 'A' ? 'B' : 'A') + token[^1];
        Assert.Equal(HttpStatusCode.BadRequest,
            (await RunGlobal(store, GlobalAdmin(HomeTenant), $"?pageSize=2&continuation={Uri.EscapeDataString(changed)}&days=30&groupBy=city")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await RunTenant(store, HomeTenant, QueryOf(next))).StatusCode);

        // Only the issued request was read: every refusal answered before the store.
        Assert.Single(store.Windows);
    }

    [Fact]
    public async Task The_tenant_route_pages_its_own_tenant_on_its_own_path()
    {
        var store = new GeoStore(Fleet().Select(s => { s.TenantId = HomeTenant; return s; }).ToList());

        using var body1 = Json(await RunTenant(store, HomeTenant, "?pageSize=4&groupBy=city"));
        Assert.Equal(ExpectedOrder[..4], Keys(body1, "locations"));
        var next = body1.RootElement.GetProperty("nextLink").GetString()!;
        Assert.StartsWith("/api/metrics/geographic?pageSize=4&continuation=", next);
        Assert.DoesNotContain("tenantId=", next);

        using var body2 = Json(await RunTenant(store, HomeTenant, QueryOf(next)));
        Assert.Equal(ExpectedOrder[4..], Keys(body2, "locations"));
        Assert.Equal(HttpStatusCode.BadRequest, (await RunTenant(store, OtherTenant, QueryOf(next))).StatusCode);
    }

    // ---------------------------------------------------------------- fixture

    /// <summary>Session reads that apply the window the way the SessionsIndex key range does: StartedAt in [start, end).</summary>
    private sealed class GeoStore(List<SessionSummary> sessions)
    {
        public List<SessionSummary> Sessions { get; } = sessions;
        public List<(DateTime Start, DateTime End)> Windows { get; } = new();

        public Mock<IMaintenanceRepository> Maintenance()
        {
            var repo = new Mock<IMaintenanceRepository>(MockBehavior.Strict);
            repo.Setup(r => r.GetGeoWindowSessionsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((DateTime start, DateTime end, string? tenantId, CancellationToken _) =>
                {
                    Windows.Add((start, end));
                    return Sessions.Where(s => s.StartedAt >= start && s.StartedAt < end && (tenantId == null || s.TenantId == tenantId)).ToList();
                });
            return repo;
        }

        public static Mock<IMetricsRepository> Metrics()
        {
            var repo = new Mock<IMetricsRepository>(MockBehavior.Strict);
            repo.Setup(r => r.GetGeoAppInstallSummariesAsync(It.IsAny<DateTime>(), It.IsAny<string?>()))
                .ReturnsAsync(new List<AppInstallSummary>());
            return repo;
        }
    }

    private static RequestContext GlobalAdmin(string tenant) => new()
    {
        TenantId = tenant, TargetTenantId = tenant, UserPrincipalName = "ga@contoso.com",
        IsGlobalAdmin = true, UserRole = Constants.GlobalRoles.GlobalAdmin,
    };

    private static Task<HttpResponseData> RunGlobal(GeoStore store, RequestContext caller, string queryString)
    {
        var (req, _) = EndpointHarness.Request(caller.TenantId, requestContext: caller, queryString: queryString,
            path: GeographicMetricsPagination.GlobalBasePath);
        return new GetGlobalGeographicMetricsFunction(
                NullLogger<GetGlobalGeographicMetricsFunction>.Instance, store.Maintenance().Object, GeoStore.Metrics().Object)
            .Run(req, CancellationToken.None);
    }

    private static Task<HttpResponseData> RunTenant(GeoStore store, string tenant, string queryString)
    {
        var caller = new RequestContext
        {
            TenantId = tenant, TargetTenantId = tenant, UserPrincipalName = "admin@contoso.com",
            IsTenantAdmin = true, UserRole = Constants.TenantRoles.Admin,
        };
        var (req, _) = EndpointHarness.Request(tenant, requestContext: caller, queryString: queryString,
            path: GeographicMetricsPagination.TenantBasePath);
        var config = new Mock<TenantConfigurationService>(
            Mock.Of<IConfigRepository>(), Mock.Of<ILogger<TenantConfigurationService>>(), Mock.Of<IMemoryCache>()) { CallBase = false };
        config.Setup(c => c.GetConfigurationAsync(It.IsAny<string>())).ReturnsAsync(TenantConfiguration.CreateDefault(tenant));
        return new GetGeographicMetricsFunction(
                NullLogger<GetGeographicMetricsFunction>.Instance, store.Maintenance().Object, GeoStore.Metrics().Object, config.Object)
            .Run(req, CancellationToken.None);
    }

    /// <summary>The query part of a nextLink, the way a client sends it back.</summary>
    private static string QueryOf(string nextLink) => nextLink[nextLink.IndexOf('?')..];

    private static NameValueCollection Query(string query) => System.Web.HttpUtility.ParseQueryString(query);

    private static JsonDocument Json(HttpResponseData response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        response.Body.Position = 0;
        return JsonDocument.Parse(response.Body);
    }

    private static string[] Keys(JsonDocument body, string list) =>
        body.RootElement.GetProperty(list).EnumerateArray().Select(l => l.GetProperty("locationKey").GetString()!).ToArray();
}
