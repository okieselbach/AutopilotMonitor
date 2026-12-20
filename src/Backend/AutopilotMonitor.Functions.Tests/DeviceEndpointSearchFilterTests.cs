using System.Net;
using System.Text.Json;
using AutopilotMonitor.Functions.Functions.Raw;
using AutopilotMonitor.Functions.Functions.Sessions;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Pagination;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Pagination;
using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.Extensibility;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The session search narrows by the address a device reported to and names the address and the
/// reason of a fallback in a projection. The filter has to hold on every path: pushed to OData
/// on the index scan, applied again to the scanned rows, and applied on the device-snapshot
/// path, whose rows never pass the OData filter.
/// </summary>
public class DeviceEndpointSearchFilterTests
{
    private const string Tenant = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
    private const string Preferred = "devices.example.net";
    private const string Fallback = "fallback.example.net";

    private static SessionSummary Session(string? endpoint, string? reason = null, string id = "s") => new()
    {
        SessionId = id,
        TenantId = Tenant,
        StartedAt = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
        Status = SessionStatus.Succeeded,
        DeviceEndpoint = endpoint,
        EndpointFallbackReason = reason,
    };

    private static SessionSearchFilter For(string? endpoint) => new() { DeviceEndpoint = endpoint };

    // ── the predicate ────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, Preferred)]
    [InlineData("", Preferred)]
    [InlineData("   ", Fallback)]
    public void Without_a_host_to_look_for_every_session_matches(string? asked, string? stored)
        => Assert.True(TableStorageService.MatchesDeviceEndpoint(Session(stored), For(asked)));

    [Theory]
    [InlineData(Preferred, Preferred, true)]
    [InlineData("DEVICES.Example.NET", Preferred, true)]
    [InlineData("  devices.example.net ", Preferred, true)]
    [InlineData(Preferred, Fallback, false)]
    [InlineData(Preferred, "x" + Preferred, false)]
    [InlineData("example.net", Preferred, false)]
    [InlineData(Preferred, null, false)] // registered before the address was recorded
    public void A_host_to_look_for_matches_that_host_only(string asked, string? stored, bool expected)
        => Assert.Equal(expected, TableStorageService.MatchesDeviceEndpoint(Session(stored), For(asked)));

    // ── what the index scan asks the table ───────────────────────────────────

    [Theory]
    [InlineData("https://devices.example.net/api/agent/register-session", "devices.example.net")]
    [InlineData("https://DEVICES.Example.NET/api/agent/register-session", "Devices.Example.NET")]
    [InlineData("https://devices.example.net/api/agent/register-session", "  DEVICES.EXAMPLE.NET ")]
    public void The_index_scan_asks_for_the_host_as_the_registration_stored_it(string registeredThrough, string asked)
    {
        // The stored form comes from the writer, so a change there shows up here.
        var stored = RegisterSessionFunction
            .BuildServerFacts(RegisterSessionServerFactsTests.Request(new Uri(registeredThrough)), new SecurityValidationResult())
            .DeviceEndpoint;

        Assert.Equal($"DeviceEndpoint eq '{stored}'", TableStorageService.BuildSearchScanFilter(tenantId: null, For(asked)));
    }

    [Fact]
    public void The_host_joins_the_other_filters_the_scan_pushes_down()
        => Assert.Equal(
            $"PartitionKey eq '{Tenant}' and Status eq 'Failed' and DeviceEndpoint eq '{Fallback}'",
            TableStorageService.BuildSearchScanFilter(Tenant, new SessionSearchFilter { Status = "Failed", DeviceEndpoint = Fallback }));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Without_a_host_the_scan_asks_for_nothing(string? asked)
        => Assert.Null(TableStorageService.BuildSearchScanFilter(tenantId: null, For(asked)));

    [Fact]
    public void A_quote_in_the_host_cannot_end_the_literal()
        => Assert.Equal(
            "DeviceEndpoint eq 'x'' or ''1'' eq ''1'",
            TableStorageService.BuildSearchScanFilter(tenantId: null, For("x' or '1' eq '1")));

    // ── every path applies it ────────────────────────────────────────────────

    [Fact]
    public void The_scan_paths_drop_a_row_of_another_host_even_when_the_table_returned_it()
    {
        var noText = SessionSearchQuery.Parse(null);

        Assert.True(TableStorageService.MatchesScanClientFilters(Session(Preferred), For(Preferred), noText));
        Assert.False(TableStorageService.MatchesScanClientFilters(Session(Fallback), For(Preferred), noText));
        Assert.False(TableStorageService.MatchesScanClientFilters(Session(null), For(Preferred), noText));
        Assert.True(TableStorageService.MatchesScanClientFilters(Session(Fallback), new SessionSearchFilter(), noText));
    }

    [Fact]
    public void The_device_snapshot_path_keeps_the_sessions_of_the_host_only()
    {
        var read = new List<SessionSummary> { Session(Preferred, id: "a"), Session(Fallback, id: "b"), Session(null, id: "c") };
        var withDeviceProperty = new SessionSearchFilter
        {
            DeviceEndpoint = Preferred,
            DeviceProperties = new Dictionary<string, string> { ["tpm_status.specVersion"] = "2.0" },
        };

        Assert.Equal(new[] { "a" }, TableStorageService.ApplyBasicFilters(read, withDeviceProperty).Select(s => s.SessionId));
        Assert.Equal(new[] { "a", "b", "c" }, TableStorageService.ApplyBasicFilters(read, new SessionSearchFilter()).Select(s => s.SessionId));
    }

    // ── the cursor is bound to it ────────────────────────────────────────────

    [Fact]
    public void A_cursor_of_one_host_is_refused_for_another_host_and_for_none()
    {
        var fingerprint = SearchSessionsPagination.Fingerprint("search:tenant", Tenant, filterTenantId: null, For(Preferred));
        var inner = new ScanCursor("store-token", FromPartitionKey: null, FromRowKey: null, RowsBefore: 0).Encode();
        var cursor = ContinuationToken.Encode(inner, Tenant, fingerprint);

        Assert.True(SearchSessionsPagination.TryAcceptContinuation(
            cursor, "search:tenant", Tenant, filterTenantId: null, For(Preferred), out var accepted, out _));
        Assert.Equal(inner, accepted);

        Assert.False(SearchSessionsPagination.TryAcceptContinuation(
            cursor, "search:tenant", Tenant, filterTenantId: null, For(Fallback), out _, out var otherHost));
        Assert.Equal("filter_mismatch", otherHost);

        Assert.False(SearchSessionsPagination.TryAcceptContinuation(
            cursor, "search:tenant", Tenant, filterTenantId: null, new SessionSearchFilter(), out _, out var noHost));
        Assert.Equal("filter_mismatch", noHost);
    }

    // ── the two routes take the parameter ────────────────────────────────────

    public static TheoryData<string, string?> HostParameters => new()
    {
        { "?deviceEndpoint=devices.example.net", "devices.example.net" },
        { "?deviceEndpoint=%20Devices.Example.NET%20", "Devices.Example.NET" },
        { "?deviceEndpoint=", null },
        { "?deviceEndpoint=%20%20", null },
        { "?status=Failed", null },
        { "", null },
    };

    [Theory]
    [MemberData(nameof(HostParameters))]
    public async Task The_search_route_hands_the_host_to_the_search(string query, string? expected)
    {
        SessionSearchFilter? handed = null;
        var sessions = new Mock<ISessionRepository>();
        sessions.Setup(r => r.SearchSessionsPageAsync(It.IsAny<string?>(), It.IsAny<SessionSearchFilter>(), It.IsAny<int>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyCollection<string>>()))
            .Callback((string? _, SessionSearchFilter filter, int _, string? _, IReadOnlyCollection<string> _) => handed = filter)
            .ReturnsAsync(new RawPage<SessionSummary>(new List<SessionSummary>(), null));
        var function = new SearchSessionsFunction(
            NullLogger<SearchSessionsFunction>.Instance, sessions.Object, OptOutDoubles.None(), NoTelemetry());

        var response = await function.Run(Request(query));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(handed);
        Assert.Equal(expected, handed!.DeviceEndpoint);
    }

    [Theory]
    [MemberData(nameof(HostParameters))]
    public async Task The_raw_route_hands_the_host_to_the_search(string query, string? expected)
    {
        SessionSearchFilter? handed = null;
        var sessions = new Mock<ISessionRepository>();
        sessions.Setup(r => r.SearchSessionsRawPageAsync(It.IsAny<string?>(), It.IsAny<SessionSearchFilter>(), It.IsAny<int>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyCollection<string>>()))
            .Callback((string? _, SessionSearchFilter filter, int _, string? _, IReadOnlyCollection<string> _) => handed = filter)
            .ReturnsAsync(new RawPage<IReadOnlyDictionary<string, object?>>(new List<IReadOnlyDictionary<string, object?>>(), null));
        var function = new QueryRawSessionsFunction(
            NullLogger<QueryRawSessionsFunction>.Instance, sessions.Object, OptOutDoubles.None(), NoTelemetry());

        var response = await function.Run(Request(query));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(handed);
        Assert.Equal(expected, handed!.DeviceEndpoint);
    }

    // ── the projection names both ────────────────────────────────────────────

    [Fact]
    public async Task The_projection_names_the_host_and_the_reason_of_a_fallback()
    {
        var rows = await ProjectedAsync(
            "?fields=sessionId,deviceEndpoint,endpointFallbackReason",
            Session(Fallback, reason: "dns", id: "a"), Session(Preferred, id: "b"));

        Assert.Equal(
            new[] { "deviceEndpoint", "endpointFallbackReason", "sessionId" },
            rows[0].EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
        Assert.Equal(Fallback, rows[0].GetProperty("deviceEndpoint").GetString());
        Assert.Equal("dns", rows[0].GetProperty("endpointFallbackReason").GetString());

        Assert.Equal(Preferred, rows[1].GetProperty("deviceEndpoint").GetString());
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("endpointFallbackReason").ValueKind);
    }

    [Theory]
    [InlineData("deviceEndpoint")]
    [InlineData("endpointFallbackReason")]
    public async Task Each_of_the_two_keys_is_a_projection_of_its_own(string key)
    {
        var rows = await ProjectedAsync("?fields=" + key, Session(Fallback, reason: "dns"));

        // A key the projection does not know falls back to the default set, which names neither.
        Assert.Equal(new[] { key }, rows[0].EnumerateObject().Select(p => p.Name));
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static async Task<List<JsonElement>> ProjectedAsync(string query, params SessionSummary[] found)
    {
        var sessions = new Mock<ISessionRepository>();
        sessions.Setup(r => r.SearchSessionsPageAsync(It.IsAny<string?>(), It.IsAny<SessionSearchFilter>(), It.IsAny<int>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyCollection<string>>()))
            .ReturnsAsync(new RawPage<SessionSummary>(found.ToList(), null));
        var function = new SearchSessionsFunction(
            NullLogger<SearchSessionsFunction>.Instance, sessions.Object, OptOutDoubles.None(), NoTelemetry());

        var response = await function.Run(Request(query));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        response.Body.Position = 0;
        using var doc = JsonDocument.Parse(response.Body);
        return doc.RootElement.GetProperty("sessions").EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private static TelemetryClient NoTelemetry() => new(new TelemetryConfiguration { DisableTelemetry = true });

    private static HttpRequestData Request(string query)
        => EndpointHarness.Request(Tenant, queryString: query, requestContext: new RequestContext
        {
            TenantId = Tenant,
            TargetTenantId = Tenant,
            UserPrincipalName = "admin@contoso.com",
            IsTenantAdmin = true,
            UserRole = Constants.TenantRoles.Admin,
        }).Req;
}
