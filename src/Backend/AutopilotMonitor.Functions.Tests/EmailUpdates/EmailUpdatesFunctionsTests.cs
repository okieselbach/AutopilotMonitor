using System.Net;
using AutopilotMonitor.Functions.Functions.Notifications;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.EmailUpdates;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using static AutopilotMonitor.Functions.Tests.EmailUpdates.EmailUpdatesHarness;

namespace AutopilotMonitor.Functions.Tests.EmailUpdates;

/// <summary>
/// The HTTP surface of e-mail updates: who the caller of a portal route is (the person in their home
/// tenant, also under view-as; never an application), how each service outcome answers, and the two
/// anonymous routes behind the mail links (the token from the query only, one 404 for every unusable
/// link, the per-IP throttle).
/// </summary>
public class EmailUpdatesFunctionsTests
{
    private const string ViewedTenant = "33333333-3333-3333-3333-333333333333";

    private static RequestContext Member(string tenantId = HomeTenant, string objectId = AnnaOid, string upn = "anna@contoso.invalid") => new()
    {
        TenantId = tenantId,
        TargetTenantId = tenantId,
        UserPrincipalName = upn,
        ObjectId = objectId,
        UserRole = Constants.TenantRoles.Viewer,
    };

    private static HttpRequestData Portal(RequestContext ctx, string? jsonBody = null)
        => EndpointHarness.Request(ctx.TenantId, ctx.UserPrincipalName, jsonBody, requestContext: ctx).Req;

    private static HttpRequestData Anonymous(string? jsonBody = null, string queryString = "", string clientIp = "203.0.113.7")
        => EndpointHarness.Request("", "", jsonBody, queryString,
            headers: new Dictionary<string, string> { ["X-Forwarded-For"] = clientIp }).Req;

    private static EmailUpdatesFunctions Functions(EmailUpdatesHarness h)
        => new(h.Sut, new RateLimitService(new MemoryCache(new MemoryCacheOptions()), NullLogger<RateLimitService>.Instance),
            NullLogger<EmailUpdatesFunctions>.Instance);

    // ── Who the caller is ────────────────────────────────────────────────────

    [Fact]
    public void The_caller_is_the_person_in_their_home_tenant()
    {
        Assert.Equal(new EmailUpdatesCaller(HomeTenant, AnnaOid, "anna@contoso.invalid"),
            EmailUpdatesFunctions.Caller(Portal(Member())));
    }

    [Fact]
    public void Under_view_as_the_caller_is_still_the_global_admin_in_their_home_tenant()
    {
        var ctx = Member(tenantId: ViewedTenant, upn: "ops@fabrikam.invalid") with
        {
            ViewAs = new ViewAsContext(HomeTenant, Constants.TenantRoles.Viewer),
        };

        Assert.Equal(new EmailUpdatesCaller(HomeTenant, AnnaOid, "ops@fabrikam.invalid"), EmailUpdatesFunctions.Caller(Portal(ctx)));
    }

    [Fact]
    public void An_application_is_no_caller_even_with_an_object_id()
    {
        var app = Member(upn: Constants.PrincipalKeys.ForApplication("0a0a0a0a-0000-0000-0000-00000000000a"));

        Assert.Null(EmailUpdatesFunctions.Caller(Portal(app)));
    }

    [Fact]
    public void A_token_without_an_object_id_or_upn_is_no_caller()
    {
        Assert.Null(EmailUpdatesFunctions.Caller(Portal(Member(objectId: ""))));
        Assert.Null(EmailUpdatesFunctions.Caller(Portal(Member(upn: ""))));
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task Every_portal_route_refuses_an_application_and_touches_nothing(string method)
    {
        var h = new EmailUpdatesHarness();
        var functions = Functions(h);
        var req = Portal(Member(upn: Constants.PrincipalKeys.ForApplication("0a0a0a0a-0000-0000-0000-00000000000a")),
            """{"email":"anna@contoso.invalid","whatsNew":true,"announcements":true}""");

        var response = method switch
        {
            "GET" => await functions.Get(req),
            "PUT" => await functions.Subscribe(req),
            _ => await functions.End(req),
        };

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("E-mail updates are for people signed in to the portal.", EndpointHarness.Text(response, "error"));
        Assert.Empty(h.Repo.Rows);
        Assert.Empty(h.Provider.Sent);
    }

    // ── Portal round trip ────────────────────────────────────────────────────

    [Fact]
    public async Task Subscribe_answers_the_pending_status_and_get_reads_it_back()
    {
        var h = new EmailUpdatesHarness();
        var functions = Functions(h);

        var put = await functions.Subscribe(Portal(Member(),
            """{"email":"anna@contoso.invalid","whatsNew":true,"announcements":false,"resend":false}"""));
        var get = await functions.Get(Portal(Member()));

        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.Equal(Constants.EmailUpdates.Status.Pending, EndpointHarness.Text(put, "status"));
        Assert.Equal(Constants.EmailUpdates.Status.Pending, EndpointHarness.Text(get, "status"));
        Assert.Equal("anna@contoso.invalid", EndpointHarness.Text(get, "email"));
        Assert.Single(h.Provider.Sent);
    }

    [Fact]
    public async Task End_answers_the_status_none()
    {
        var h = new EmailUpdatesHarness();
        await h.SubscribeConfirmedAsync();

        var response = await Functions(h).End(Portal(Member()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Constants.EmailUpdates.Status.None, EndpointHarness.Text(response, "status"));
        Assert.Null(EndpointHarness.Text(response, "email"));
    }

    // ── The links in the mails ───────────────────────────────────────────────

    [Fact]
    public async Task Confirm_takes_the_code_from_the_body()
    {
        var h = new EmailUpdatesHarness();
        var code = await h.SubscribeAsync(Request(announcements: false));

        var response = await Functions(h).Confirm(Anonymous($$"""{"code":"{{code}}"}"""));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("anna@contoso.invalid", EndpointHarness.Text(response, "email"));
        Assert.Equal(Constants.EmailUpdates.Status.Confirmed, h.Repo.Row(HomeTenant, AnnaOid)!.Status);
    }

    [Fact]
    public async Task Unsubscribe_takes_the_token_from_the_query_and_never_reads_the_body()
    {
        var h = new EmailUpdatesHarness();
        var token = await h.SubscribeConfirmedAsync();
        h.Clock.Advance(TimeSpan.FromDays(3));

        // What a mail client posts for RFC 8058: a form body, not JSON.
        var response = await Functions(h).Unsubscribe(Anonymous("List-Unsubscribe=One-Click", queryString: "?t=" + token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("anna@contoso.invalid", EndpointHarness.Text(response, "email"));
        Assert.Null(h.Repo.Row(HomeTenant, AnnaOid));
    }

    [Fact]
    public async Task Every_unusable_link_answers_the_same_404()
    {
        var h = new EmailUpdatesHarness();
        var token = await h.SubscribeConfirmedAsync();
        await h.Sut.UnsubscribeAsync(token);
        var functions = Functions(h);

        var responses = new[]
        {
            await functions.Confirm(Anonymous("""{"code":"AAAAAAAAAAAAAAAAAAAAAA"}""")),   // unknown
            await functions.Confirm(Anonymous("""{"code":"not-a-code"}""")),               // malformed
            await functions.Unsubscribe(Anonymous(queryString: "?t=" + token)),           // used
            await functions.Unsubscribe(Anonymous()),                                       // missing
        };

        Assert.All(responses, r =>
        {
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
            Assert.Equal(Constants.ApiErrorCodes.EmailUpdatesLinkUnusable, EndpointHarness.ErrorCode(r));
            Assert.Equal("This link is unknown, expired or already used.", EndpointHarness.Text(r, "error"));
        });
    }

    [Fact]
    public async Task The_anonymous_routes_share_a_throttle_of_ten_a_minute_per_ip()
    {
        var h = new EmailUpdatesHarness();
        var functions = Functions(h);
        const string body = """{"code":"AAAAAAAAAAAAAAAAAAAAAA"}""";

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.NotFound, (await functions.Confirm(Anonymous(body))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await functions.Unsubscribe(Anonymous(queryString: "?t=x"))).StatusCode);
        }
        var throttled = await functions.Confirm(Anonymous(body));
        var otherIp = await functions.Confirm(Anonymous(body, clientIp: "198.51.100.9"));

        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
        Assert.Equal(Constants.ApiErrorCodes.RateLimited, EndpointHarness.ErrorCode(throttled));
        Assert.True(throttled.Headers.TryGetValues("Retry-After", out _));
        Assert.Equal(HttpStatusCode.NotFound, otherIp.StatusCode);
    }

    // ── How each outcome answers ─────────────────────────────────────────────

    [Fact]
    public async Task The_confirmation_limit_answers_429_with_the_wait_in_body_and_header()
    {
        var response = await EmailUpdatesFunctions.RespondAsync(Portal(Member()),
            EmailUpdatesResult<EmailUpdatesStatusResponse>.Fail(EmailUpdatesError.Limited, "Wait a while.", retryAfterSeconds: 3600));

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(Constants.ApiErrorCodes.EmailUpdatesConfirmationLimit, EndpointHarness.ErrorCode(response));
        Assert.Equal("Wait a while.", EndpointHarness.Text(response, "error"));
        response.Body.Position = 0;
        using var doc = System.Text.Json.JsonDocument.Parse(response.Body);
        Assert.Equal(3600, doc.RootElement.GetProperty("retryAfterSeconds").GetInt32());
        Assert.True(response.Headers.TryGetValues("Retry-After", out var retryAfter));
        Assert.Equal("3600", Assert.Single(retryAfter));
    }

    [Theory]
    [InlineData(EmailUpdatesError.Invalid, HttpStatusCode.BadRequest, Constants.ApiErrorCodes.BadRequest)]
    [InlineData(EmailUpdatesError.LinkUnusable, HttpStatusCode.NotFound, Constants.ApiErrorCodes.EmailUpdatesLinkUnusable)]
    [InlineData(EmailUpdatesError.NotSent, HttpStatusCode.BadGateway, Constants.ApiErrorCodes.UpstreamError)]
    [InlineData(EmailUpdatesError.Conflict, HttpStatusCode.Conflict, Constants.ApiErrorCodes.Conflict)]
    public async Task Each_failure_answers_its_status_and_code(EmailUpdatesError error, HttpStatusCode status, string code)
    {
        var response = await EmailUpdatesFunctions.RespondAsync(Portal(Member()),
            EmailUpdatesResult<EmailUpdatesStatusResponse>.Fail(error, "Some text."));

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, EndpointHarness.ErrorCode(response));
        Assert.False(response.Headers.TryGetValues("Retry-After", out _));
    }
}
