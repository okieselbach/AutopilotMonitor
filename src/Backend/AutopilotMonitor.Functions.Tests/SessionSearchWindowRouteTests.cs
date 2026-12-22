using System.Net;
using System.Text.Json;
using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Functions.Functions.Sessions;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Pagination;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Vulnerability;
using AutopilotMonitor.Shared.Pagination;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// <c>startedAfter</c> / <c>startedBefore</c> on the session searches by event and by CVE: the window reaches the
/// search, the nextLink alone continues inside the same window with the cursor the search handed out (behind a merge
/// watermark platform-wide by event, behind a store token otherwise), and a token never continues in another window.
/// </summary>
public class SessionSearchWindowRouteTests
{
    private const string Tenant = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string Cve = "CVE-2026-21001";
    private const string Window = "startedAfter=2026-12-20T00:00:00Z&startedBefore=2026-12-22T00:00:00Z";

    private static readonly string Scan = new ScanCursor("store-token", null, null, 0).Encode();
    private static readonly string Merge = new ScanCursor(
        PerPartitionFanOutMerge.EncodeWatermark(new PerPartitionFanOutMerge.Watermark("2516044031999999999_x", $"{Tenant}_t")), null, null, 0).Encode();

    private static readonly RequestContext GlobalAdmin = new()
    {
        TenantId = Tenant, TargetTenantId = Tenant, UserPrincipalName = "ga@contoso.com", IsGlobalAdmin = true, UserRole = "GlobalAdmin",
    };

    private static readonly SessionSummary Session = new() { SessionId = "11111111-2222-4333-8444-555555555555", TenantId = Tenant };

    private sealed record Asked(DateTime? After, DateTime? Before, string? Cursor);

    /// <summary>Calls the platform route of one search; the search answers one session and <paramref name="cursor"/>.</summary>
    private static async Task<HttpResponseData> CallAsync(bool byEvent, string query, string cursor, List<Asked> asked)
    {
        var repo = new Mock<ISessionRepository>();
        repo.Setup(r => r.SearchSessionsByEventPageAsync(It.IsAny<string?>(), "app_install_failed", It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>>()))
            .ReturnsAsync((string? _, string _, DateTime? after, DateTime? before, int _, string? token, IReadOnlyCollection<string> _) =>
            {
                asked.Add(new Asked(after, before, token));
                return new RawPage<SessionSummary>(new[] { Session }, cursor);
            });
        repo.Setup(r => r.SearchSessionsByCvePageAsync(It.IsAny<string?>(), Cve, It.IsAny<double?>(), It.IsAny<string?>(),
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>>()))
            .ReturnsAsync((string? _, string _, double? _, string? _, DateTime? after, DateTime? before, int _, string? token, IReadOnlyCollection<string> _) =>
            {
                asked.Add(new Asked(after, before, token));
                return new RawPage<CveSessionHit>(new[] { new CveSessionHit(Session, new CveSessionExposure()) }, cursor);
            });
        var req = EndpointHarness.Request(Tenant, queryString: "?" + query, requestContext: GlobalAdmin).Req;
        return byEvent
            ? await new SearchSessionsByEventFunction(NullLogger<SearchSessionsByEventFunction>.Instance, repo.Object, OptOutDoubles.None(), TelemetryDoubles.None()).RunGlobal(req)
            : await new SearchSessionsByCveFunction(NullLogger<SearchSessionsByCveFunction>.Instance, repo.Object, OptOutDoubles.None(), TelemetryDoubles.None()).RunGlobal(req);
    }

    private static string NextQuery(HttpResponseData response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        response.Body.Position = 0;
        using var doc = JsonDocument.Parse(response.Body);
        var link = doc.RootElement.GetProperty("nextLink").GetString()!;
        return link[(link.IndexOf('?') + 1)..];
    }

    public static TheoryData<bool, string, bool> Searches => new()
    {
        { true, "eventType=app_install_failed", true },
        { true, $"eventType=app_install_failed&tenantId={Tenant}", false },
        { false, $"cveId={Cve}", false },
    };

    [Theory]
    [MemberData(nameof(Searches))]
    public async Task The_next_link_alone_continues_in_the_same_window(bool byEvent, string search, bool merges)
    {
        var asked = new List<Asked>();
        var cursor = merges ? Merge : Scan;

        var next = NextQuery(await CallAsync(byEvent, $"{search}&{Window}", cursor, asked));
        await CallAsync(byEvent, next, cursor, asked);

        var (after, before) = (new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(new[] { new Asked(after, before, null), new Asked(after, before, cursor) }, asked);
    }

    [Theory]
    [MemberData(nameof(Searches))]
    public async Task A_token_does_not_continue_in_another_window(bool byEvent, string search, bool merges)
    {
        var asked = new List<Asked>();
        var next = NextQuery(await CallAsync(byEvent, $"{search}&{Window}", merges ? Merge : Scan, asked));

        var moved = await CallAsync(byEvent, next.Replace("2026-12-20", "2026-12-01"), Scan, asked);
        var opened = await CallAsync(byEvent, string.Join("&", next.Split('&').Where(p => !p.StartsWith("started"))), Scan, asked);

        Assert.Equal(HttpStatusCode.BadRequest, moved.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, opened.StatusCode);
        Assert.Single(asked);
    }

    [Theory]
    [InlineData(true, "eventType=app_install_failed&startedAfter=yesterday", "startedAfter")]
    [InlineData(false, "cveId=" + Cve + "&startedBefore=2026-13-01", "startedBefore")]
    public async Task A_bound_that_is_no_date_is_refused_instead_of_ignored(bool byEvent, string query, string names)
    {
        var asked = new List<Asked>();
        var response = await CallAsync(byEvent, query, Scan, asked);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        response.Body.Position = 0;
        Assert.Contains(names, await new StreamReader(response.Body).ReadToEndAsync());
        Assert.Empty(asked);
    }

    [Fact]
    public async Task A_scan_cursor_does_not_pass_for_a_merge_watermark()
    {
        // Minted for the merged search, but not by it: refused, the caller starts again.
        var asked = new List<Asked>();
        var next = NextQuery(await CallAsync(true, $"eventType=app_install_failed&{Window}", Scan, asked));

        Assert.Equal(HttpStatusCode.BadRequest, (await CallAsync(true, next, Scan, asked)).StatusCode);
        Assert.Single(asked);
    }
}
