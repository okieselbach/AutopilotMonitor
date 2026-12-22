using System.Net;
using System.Text.Json;
using System.Web;
using AutopilotMonitor.Functions.Functions.Annotations;
using AutopilotMonitor.Functions.Functions.Sessions;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Pagination;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Tests.Push;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Vulnerability;
using AutopilotMonitor.Shared.Pagination;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The routes whose pages a scan fills besides the session search (sessions by event type and by CVE, the
/// annotation list, the filtered timeline): a page the scan budget ended reaches the caller as
/// <c>partial: true</c> next to the nextLink that continues it, and the operator as one
/// <see cref="ScanPageTelemetry.PartialEvent"/> naming the route; a page that filled or drained carries neither.
/// </summary>
public class ScanPagePartialRoutesTests
{
    private const string Tenant = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string SessionId = "11111111-2222-4333-8444-555555555555";

    private static readonly string Cursor = new ScanCursor("store-token", null, null, 0).Encode();

    private static readonly Dictionary<string, (string Route, string Scope)> Expected = new()
    {
        ["event"] = ("/api/search/sessions-by-event", "search-by-event:tenant"),
        ["cve"] = ("/api/search/sessions-by-cve", "search-by-cve:tenant"),
        ["annotations"] = (SessionAnnotationsPagination.TenantBasePath, "annotations:tenant"),
        ["timeline"] = ("/api/sessions/{sessionId}/events", "session-events"),
    };

    public static TheoryData<string> Routes() => new() { "event", "cve", "annotations", "timeline" };

    private static RawPage<T> Page<T>(T item, bool partial) => new(
        new[] { item },
        partial ? Cursor : null,
        partial,
        new ScanStats(examinedRows: 5000, storePages: 6, elapsedMs: 1234, stopReason: partial ? "rows" : null));

    private static SessionSummary Session() => new() { SessionId = SessionId, TenantId = Tenant, StartedAt = DateTime.UtcNow };

    private static async Task<(JsonElement Body, List<EventTelemetry> Events, Mock<ISessionRepository> Sessions)> CallAsync(
        string route, bool partial, string timelineQuery = "?pageSize=50&eventType=app_install_failed")
    {
        var channel = new PushDeliveryServiceTests.CapturingChannel();
        var telemetry = PushDeliveryServiceTests.Telemetry(channel);
        var sessions = new Mock<ISessionRepository>();
        HttpResponseData response;
        switch (route)
        {
            case "event":
                sessions.Setup(r => r.SearchSessionsByEventPageAsync(
                        It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>>()))
                    .ReturnsAsync(Page(Session(), partial));
                response = await new SearchSessionsByEventFunction(
                        NullLogger<SearchSessionsByEventFunction>.Instance, sessions.Object, OptOutDoubles.None(), telemetry)
                    .Run(Request("?eventType=app_install_failed"));
                break;
            case "cve":
                sessions.Setup(r => r.SearchSessionsByCvePageAsync(
                        It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<double?>(), It.IsAny<string?>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(),
                        It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>>()))
                    .ReturnsAsync(Page(new CveSessionHit(Session(), new CveSessionExposure { CvssScore = 9.8 }), partial));
                response = await new SearchSessionsByCveFunction(
                        NullLogger<SearchSessionsByCveFunction>.Instance, sessions.Object, OptOutDoubles.None(), telemetry)
                    .Run(Request("?cveId=CVE-2026-21001"));
                break;
            case "annotations":
                var annotations = new Mock<ISessionAnnotationRepository>();
                annotations.Setup(r => r.QueryPageAsync(
                        It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                        It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<string?>(),
                        It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<bool>()))
                    .ReturnsAsync(Page(
                        new SessionAnnotation { TenantId = Tenant, SessionId = SessionId, Lane = AnnotationLanes.TenantAdmin, Note = "wifi" },
                        partial));
                response = await new ListTenantSessionAnnotationsFunction(
                        NullLogger<ListTenantSessionAnnotationsFunction>.Instance, annotations.Object, telemetry)
                    .Run(Request("?ruleId=ANALYZE-APP-001"));
                break;
            default:
                var item = new EnrollmentEvent { TenantId = Tenant, SessionId = SessionId, EventType = "app_install_failed", Sequence = 4 };
                sessions.Setup(r => r.GetSessionEventsScanPageAsync(
                        It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<EnrollmentEvent, bool>>(), It.IsAny<int>(), It.IsAny<string?>()))
                    .ReturnsAsync(Page(item, partial));
                sessions.Setup(r => r.GetSessionEventsPageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string?>()))
                    .ReturnsAsync(new RawPage<EnrollmentEvent>(new[] { item }, "store-token"));
                response = await new GetSessionEventsFunction(NullLogger<GetSessionEventsFunction>.Instance, sessions.Object, telemetry)
                    .Run(Request(timelineQuery), SessionId);
                break;
        }

        return (await BodyAsync(response), Events(channel), sessions);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_page_the_budget_ended_says_so_and_raises_one_event_naming_its_route(string route)
    {
        var (body, events, _) = await CallAsync(route, partial: true);

        Assert.True(body.GetProperty("partial").GetBoolean());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("nextLink").GetString()));
        var e = Assert.Single(events);
        Assert.Equal(Expected[route].Route, e.Properties["route"]);
        Assert.Equal(Expected[route].Scope, e.Properties["scope"]);
        Assert.Equal("rows", e.Properties["reason"]);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_full_page_carries_no_partial_flag_and_raises_nothing(string route)
    {
        var (body, events, _) = await CallAsync(route, partial: false);

        Assert.False(body.TryGetProperty("partial", out _));
        Assert.Empty(events);
    }

    [Fact]
    public async Task A_filtered_timeline_fills_its_page_by_the_scan_and_its_nextLink_alone_continues_it()
    {
        var (body, _, sessions) = await CallAsync("timeline", partial: true, timelineQuery: "?pageSize=50&eventType=app_install_failed&source=IME");

        sessions.Verify(r => r.GetSessionEventsScanPageAsync(Tenant, SessionId, It.IsAny<Func<EnrollmentEvent, bool>>(), 50, null), Times.Once());
        sessions.Verify(r => r.GetSessionEventsPageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string?>()), Times.Never());

        // The link carries the filters, and its token is bound to them.
        var link = body.GetProperty("nextLink").GetString()!;
        var next = HttpUtility.ParseQueryString(link[(link.IndexOf('?') + 1)..]);
        Assert.Equal("app_install_failed", next["eventType"]);
        Assert.Equal("IME", next["source"]);
        Assert.True(SessionEventsPagination.TryAcceptContinuation(
            next["continuation"]!, Tenant, SessionId, next["eventType"], next["severity"], next["source"], out var cursor, out _));
        Assert.Equal(Cursor, cursor);
        Assert.False(SessionEventsPagination.TryAcceptContinuation(
            next["continuation"]!, Tenant, SessionId, next["eventType"], severity: null, source: null, out _, out _));
    }

    [Fact]
    public async Task An_unfiltered_timeline_stays_the_store_page_and_is_never_partial()
    {
        var (body, events, sessions) = await CallAsync("timeline", partial: true, timelineQuery: "?pageSize=50");

        sessions.Verify(r => r.GetSessionEventsPageAsync(Tenant, SessionId, 50, null), Times.Once());
        sessions.Verify(r => r.GetSessionEventsScanPageAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<EnrollmentEvent, bool>>(), It.IsAny<int>(), It.IsAny<string?>()), Times.Never());
        Assert.False(body.TryGetProperty("partial", out _));
        Assert.Empty(events);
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
