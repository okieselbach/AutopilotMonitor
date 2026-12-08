using System.Net;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.EmailUpdates;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Notifications;

/// <summary>
/// E-mail updates (plan email-updates-subscription). Three portal routes (<c>MemberRead</c>, JWT
/// scope) on the caller's own subscription, keyed by home tenant and object id, so a Global Admin
/// viewing a tenant sees their own. Two anonymous routes behind the links in the mails: the code
/// and the token are the only authority, one identical 404 answers every unusable link, a per-IP
/// throttle sits in front, and neither ever acts on a GET (link scanners fetch mail links).
/// </summary>
public class EmailUpdatesFunctions
{
    private const int AnonymousLimitPerMinute = 10;
    private const long MaxBodyBytes = 4 * 1024;

    private readonly EmailUpdatesService _service;
    private readonly RateLimitService _rateLimit;
    private readonly ILogger<EmailUpdatesFunctions> _logger;

    public EmailUpdatesFunctions(EmailUpdatesService service, RateLimitService rateLimit, ILogger<EmailUpdatesFunctions> logger)
    {
        _service = service;
        _rateLimit = rateLimit;
        _logger = logger;
    }

    // ── Portal ───────────────────────────────────────────────────────────────

    [Function("GetEmailUpdates")]
    public async Task<HttpResponseData> Get(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "notifications/email-updates")] HttpRequestData req)
    {
        try
        {
            if (Caller(req) is not { } caller)
                return await NotAPersonAsync(req);
            return await req.OkAsync(await _service.GetStatusAsync(caller));
        }
        catch (Exception ex)
        {
            return await req.InternalServerErrorAsync(_logger, ex, "GetEmailUpdates");
        }
    }

    [Function("SubscribeEmailUpdates")]
    public async Task<HttpResponseData> Subscribe(
        [HttpTrigger(AuthorizationLevel.Anonymous, "put", Route = "notifications/email-updates")] HttpRequestData req)
    {
        try
        {
            if (Caller(req) is not { } caller)
                return await NotAPersonAsync(req);

            var read = await req.ReadAsync<EmailUpdatesSubscribeRequest>(MaxBodyBytes);
            if (read.Error != null) return read.Error;

            return await RespondAsync(req, await _service.SubscribeAsync(caller, read.Value!));
        }
        catch (Exception ex)
        {
            return await req.InternalServerErrorAsync(_logger, ex, "SubscribeEmailUpdates");
        }
    }

    [Function("EndEmailUpdates")]
    public async Task<HttpResponseData> End(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "notifications/email-updates")] HttpRequestData req)
    {
        try
        {
            if (Caller(req) is not { } caller)
                return await NotAPersonAsync(req);
            return await RespondAsync(req, await _service.EndAsync(caller));
        }
        catch (Exception ex)
        {
            return await req.InternalServerErrorAsync(_logger, ex, "EndEmailUpdates");
        }
    }

    // ── Anonymous: the links in the mails ────────────────────────────────────

    [Function("ConfirmEmailUpdates")]
    public async Task<HttpResponseData> Confirm(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "notifications/email-updates/confirm")] HttpRequestData req)
    {
        try
        {
            if (await ThrottleAsync(req) is { } throttled) return throttled;

            var read = await req.ReadAsync<EmailUpdatesConfirmRequest>(MaxBodyBytes);
            if (read.Error != null) return read.Error;

            return await RespondAsync(req, await _service.ConfirmAsync(read.Value!.Code));
        }
        catch (Exception ex)
        {
            return await req.InternalServerErrorAsync(_logger, ex, "ConfirmEmailUpdates");
        }
    }

    /// <summary>
    /// The unsubscribe page and the one-click POST of mail clients (RFC 8058), which send
    /// <c>List-Unsubscribe=One-Click</c> as a form body: the token is read from the query only,
    /// and the body is never read.
    /// </summary>
    [Function("UnsubscribeEmailUpdates")]
    public async Task<HttpResponseData> Unsubscribe(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "notifications/email-updates/unsubscribe")] HttpRequestData req)
    {
        try
        {
            if (await ThrottleAsync(req) is { } throttled) return throttled;
            return await RespondAsync(req, await _service.UnsubscribeAsync(req.Query["t"]));
        }
        catch (Exception ex)
        {
            return await req.InternalServerErrorAsync(_logger, ex, "UnsubscribeEmailUpdates");
        }
    }

    // ── Plumbing ─────────────────────────────────────────────────────────────

    /// <summary>
    /// The person calling a portal route: home tenant (also under view-as) and object id. Null for an
    /// application principal or a token without an object id: e-mail updates are for people.
    /// </summary>
    internal static EmailUpdatesCaller? Caller(HttpRequestData req)
    {
        var ctx = req.GetRequestContext();
        var homeTenantId = ctx.IdentityTenantId();
        if (string.IsNullOrEmpty(ctx.ObjectId) || string.IsNullOrEmpty(homeTenantId)
            || string.IsNullOrEmpty(ctx.UserPrincipalName) || Constants.PrincipalKeys.IsApplication(ctx.UserPrincipalName))
            return null;
        return new EmailUpdatesCaller(homeTenantId, ctx.ObjectId, ctx.UserPrincipalName);
    }

    private static Task<HttpResponseData> NotAPersonAsync(HttpRequestData req)
        => req.ForbiddenAsync("E-mail updates are for people signed in to the portal.");

    internal static Task<HttpResponseData> RespondAsync<T>(HttpRequestData req, EmailUpdatesResult<T> result)
        where T : class, IApiResponse
        => result.Error switch
        {
            EmailUpdatesError.None => req.OkAsync(result.Value!),
            EmailUpdatesError.Invalid => req.BadRequestAsync(result.Message ?? "The request is not valid."),
            EmailUpdatesError.LinkUnusable => req.NotFoundAsync("This link is unknown, expired or already used.",
                Constants.ApiErrorCodes.EmailUpdatesLinkUnusable),
            EmailUpdatesError.Limited => req.ErrorAsync(HttpStatusCode.TooManyRequests, Constants.ApiErrorCodes.EmailUpdatesConfirmationLimit,
                result.Message ?? "Too many confirmation e-mails.", retryAfterSeconds: result.RetryAfterSeconds),
            EmailUpdatesError.NotSent => req.ErrorAsync(HttpStatusCode.BadGateway, Constants.ApiErrorCodes.UpstreamError,
                result.Message ?? "The confirmation e-mail could not be sent."),
            _ => req.ConflictAsync(result.Message ?? "The subscription changed at the same time. Try again."),
        };

    /// <summary>
    /// Second layer only: the first is the 128-bit secret, which no guessing reaches. Ten a minute per
    /// IP: a person clicks once, and mail providers that post one-click unsubscribes for many people
    /// from one address stay far below it at the volume of an update mail.
    /// </summary>
    private async Task<HttpResponseData?> ThrottleAsync(HttpRequestData req)
    {
        var clientIp = ClientIpExtractor.GetTrustedClientIp(req);
        var result = _rateLimit.CheckRateLimit($"email-updates:{clientIp}", AnonymousLimitPerMinute);
        if (result.IsAllowed)
            return null;

        return await req.ErrorAsync(HttpStatusCode.TooManyRequests, Constants.ApiErrorCodes.RateLimited,
            "Too many requests. Try again in a minute.",
            retryAfterSeconds: result.RetryAfter is { } retryAfter ? (int)Math.Ceiling(retryAfter.TotalSeconds) : 60);
    }
}
