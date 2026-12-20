using System.Net;
using System.Text.Json;
using AutopilotMonitor.Functions.Functions.Raw;
using AutopilotMonitor.Functions.Functions.Sessions;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Pagination;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Tests.Push;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Pagination;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// A page that the scan budget ended early reaches the caller as <c>partial: true</c> next to the nextLink
/// that continues it, and the operator as one <see cref="ScanPageTelemetry.PartialEvent"/>. A page that
/// filled or drained carries neither.
/// </summary>
public class SessionSearchPartialPageTests
{
    private const string Tenant = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";

    private static readonly string Cursor = new ScanCursor("store-token", null, null, 0).Encode();

    private static RawPage<T> Page<T>(T item, bool partial) => new(
        new[] { item },
        partial ? Cursor : null,
        partial,
        new ScanStats(examinedRows: 5000, storePages: 6, elapsedMs: 1234, stopReason: partial ? "rows" : null));

    private static SessionSummary Session() => new() { SessionId = "s1", TenantId = Tenant, StartedAt = DateTime.UtcNow };

    private static IReadOnlyDictionary<string, object?> RawRow()
        => new Dictionary<string, object?> { ["PartitionKey"] = Tenant, ["SessionId"] = "s1" };

    private static async Task<(JsonElement Body, List<EventTelemetry> Events)> SearchAsync(bool partial, string query = "?isCloudPc=true")
    {
        var channel = new PushDeliveryServiceTests.CapturingChannel();
        var sessions = new Mock<ISessionRepository>();
        sessions.Setup(r => r.SearchSessionsPageAsync(It.IsAny<string?>(), It.IsAny<SessionSearchFilter>(), It.IsAny<int>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyCollection<string>>()))
            .ReturnsAsync(Page(Session(), partial));
        var function = new SearchSessionsFunction(
            NullLogger<SearchSessionsFunction>.Instance, sessions.Object, OptOutDoubles.None(), PushDeliveryServiceTests.Telemetry(channel));

        return (await BodyAsync(await function.Run(Request(query))), Events(channel));
    }

    private static async Task<(JsonElement Body, List<EventTelemetry> Events)> RawAsync(bool partial)
    {
        var channel = new PushDeliveryServiceTests.CapturingChannel();
        var sessions = new Mock<ISessionRepository>();
        sessions.Setup(r => r.SearchSessionsRawPageAsync(It.IsAny<string?>(), It.IsAny<SessionSearchFilter>(), It.IsAny<int>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyCollection<string>>()))
            .ReturnsAsync(Page(RawRow(), partial));
        var function = new QueryRawSessionsFunction(
            NullLogger<QueryRawSessionsFunction>.Instance, sessions.Object, OptOutDoubles.None(), PushDeliveryServiceTests.Telemetry(channel));

        return (await BodyAsync(await function.Run(Request("?isCloudPc=true"))), Events(channel));
    }

    [Fact]
    public async Task A_page_the_budget_ended_says_so_and_raises_one_event()
    {
        var (body, events) = await SearchAsync(partial: true);

        Assert.True(body.GetProperty("partial").GetBoolean());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("nextLink").GetString()));
        var e = Assert.Single(events);
        Assert.Equal("/api/search/sessions", e.Properties["route"]);
        Assert.Equal("search:tenant", e.Properties["scope"]);
        Assert.Equal("false", e.Properties["freeText"]);
        Assert.Equal("50", e.Properties["pageSize"]);
        Assert.Equal("1", e.Properties["items"]);
        Assert.Equal("rows", e.Properties["reason"]);
        Assert.Equal("5000", e.Properties["examinedRows"]);
        Assert.Equal("6", e.Properties["storePages"]);
        Assert.Equal("1234", e.Properties["elapsedMs"]);
    }

    [Fact]
    public async Task The_event_tells_free_text_apart_and_never_carries_the_text()
    {
        var (_, events) = await SearchAsync(partial: true, query: "?q=KIOSK-SECRET-42");

        var e = Assert.Single(events);
        Assert.Equal("true", e.Properties["freeText"]);
        Assert.DoesNotContain(e.Properties.Values, v => v.Contains("KIOSK", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_full_page_carries_no_partial_flag_and_raises_nothing()
    {
        var (body, events) = await SearchAsync(partial: false);

        Assert.False(body.TryGetProperty("partial", out _));
        Assert.Empty(events);
    }

    [Fact]
    public async Task The_raw_rows_say_so_the_same_way()
    {
        var (body, events) = await RawAsync(partial: true);
        Assert.True(body.GetProperty("partial").GetBoolean());
        Assert.Equal("/api/raw/sessions", Assert.Single(events).Properties["route"]);

        var (full, none) = await RawAsync(partial: false);
        Assert.False(full.TryGetProperty("partial", out _));
        Assert.Empty(none);
    }

    private static List<EventTelemetry> Events(PushDeliveryServiceTests.CapturingChannel channel)
        => channel.Items.OfType<EventTelemetry>().Where(e => e.Name == ScanPageTelemetry.PartialEvent).ToList();

    private static async Task<JsonElement> BodyAsync(HttpResponseData response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        response.Body.Position = 0;
        using var doc = JsonDocument.Parse(response.Body);
        return doc.RootElement.Clone();
    }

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
