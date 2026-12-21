using System.Net;
using AutopilotMonitor.Functions.Extensions;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Middleware;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Middleware;

/// <summary>
/// Per-caller rate limiting for authenticated (JWT) requests.
/// Runs after PolicyEnforcementMiddleware so RequestContext (CallerId, CallerIsGlobalAdmin) is already resolved.
/// Buckets on RequestContext.CallerId — the throttle identity, which is the Entra object id for a human caller
/// (unique per account, so identical UPN strings from different tenants never share a bucket) and the
/// UPN / token subject (sub/appid) for a token that carries none. Device/bootstrap and anonymous
/// routes resolve to an EMPTY CallerId and are skipped here; they carry their own limits (per cert
/// thumbprint / per bootstrap token in SecurityValidator, per client IP on the public endpoints).
/// Keying on CallerId rather than UserPrincipalName is what keeps BOTH holes shut: the agent fleet out
/// of one shared bucket, and app-only tokens inside a bucket at all.
/// </summary>
public class UserRateLimitMiddleware : IFunctionsWorkerMiddleware
{
    /// <summary>
    /// <c>FunctionContext.Items</c> key under which the resolved <see cref="ThrottleSurface"/> name
    /// ("portal" / "integration") is left for RequestTelemetryMiddleware's request dimension.
    /// </summary>
    public const string ThrottleSurfaceItemKey = "ThrottleSurface";

    /// <summary>Start of the Warning line every refused request writes; the MCP usage overview finds the refusals by it.</summary>
    internal const string ThrottledLogPrefix = "[UserRateLimit] THROTTLED";

    private const string ThrottledLogTemplate = ThrottledLogPrefix
        + " caller={Caller} surface={Surface} requests={Count}/{Max} retryAfter={RetryAfter}s";

    private readonly RateLimitService _rateLimitService;
    private readonly AdminConfigurationService _adminConfigService;
    private readonly TenantConfigurationService _tenantConfigService;
    private readonly TenantEntitlementService _entitlementService;
    private readonly ILogger<UserRateLimitMiddleware> _logger;

    public UserRateLimitMiddleware(
        RateLimitService rateLimitService,
        AdminConfigurationService adminConfigService,
        TenantConfigurationService tenantConfigService,
        TenantEntitlementService entitlementService,
        ILogger<UserRateLimitMiddleware> logger)
    {
        _rateLimitService = rateLimitService;
        _adminConfigService = adminConfigService;
        _tenantConfigService = tenantConfigService;
        _entitlementService = entitlementService;
        _logger = logger;
    }

    /// <summary>
    /// Pure: the per-minute limit of an admitted caller. Global Admins get the GA budget on every surface; a portal
    /// session gets the portal default; everyone else (standard users AND read-only Global Readers) gets the
    /// integration default (tenant override for tenant-scoped callers, raised to the edition floor when no override
    /// is set). The GA budget keys on <see cref="RequestContext.CallerIsGlobalAdmin"/>: all routes of a surface share
    /// one bucket, so a route that resolves no role (the MCP access check) must not judge that bucket by the
    /// customer limit.
    /// </summary>
    internal static int ResolveLimit(
        RequestContext requestContext, ThrottleSurface surface, AdminConfiguration config, int? tenantOverride, int? entitlementFloor)
        => RateLimitResolver.ResolveUserLimit(
            surface,
            requestContext.CallerIsGlobalAdmin,
            tenantOverride,
            config.UserRateLimitRequestsPerMinute,
            config.PortalUserRateLimitRequestsPerMinute,
            config.GlobalAdminRateLimitRequestsPerMinute,
            entitlementFloor);

    public async Task Invoke(FunctionContext context, FunctionExecutionDelegate next)
    {
        var httpContext = context.GetHttpContext();
        if (httpContext == null)
        {
            await next(context);
            return;
        }

        var requestContext = context.GetRequestContext();
        if (string.IsNullOrEmpty(requestContext.CallerId))
        {
            // No JWT on this request — device-auth or anonymous route. Those limit themselves
            // (per cert thumbprint / bootstrap token in SecurityValidator, per client IP on the
            // public endpoints). Gate on CallerId, NOT UserPrincipalName: a valid app-only token
            // carries no upn, and skipping on that would exempt it from throttling entirely.
            await next(context);
            return;
        }

        // Which budget class the caller belongs to, from the SIGNED client-authentication claim
        // (appidacr/azpacr), never from a header: a public-client token (the portal SPA) is the
        // portal surface, a confidential client (the MCP server, an integration) or an app-only
        // principal is the integration surface; a missing claim fails closed to integration. Left
        // in Items so the request row carries it next to the self-declared ClientSource header.
        var surface = context.GetUser()?.GetThrottleSurface() ?? ThrottleSurface.Integration;
        context.Items[ThrottleSurfaceItemKey] = surface.ToDimension();

        // Fail-open: if rate limiting logic throws, let the request through.
        // A broken rate limiter must never take down the application.
        RateLimitResult result;
        try
        {
            var config = await _adminConfigService.GetConfigurationAsync();

            // Tenant override and edition floor belong to the integration budget only; the portal
            // budget is one global knob (RateLimitResolver), so those two reads are skipped there.
            int? tenantOverride = null;
            int? entitlementFloor = null;
            if (surface == ThrottleSurface.Integration)
            {
                // Per-tenant overrides apply ONLY to genuinely tenant-scoped callers. Platform roles with
                // cross-tenant scope (Global Admin AND Global Reader — HasGlobalScope) must not be limited by
                // any single tenant's override, since they aren't bound to one tenant. Delegated admins remain
                // scoped to their target tenant, so they still observe that tenant's override.
                // The tenant-config read is served from a 5-minute in-memory cache. Use the strict point-read
                // (GetConfigurationIfExistsAsync) — NOT GetConfigurationAsync, which auto-creates+persists a
                // default row. A valid JWT from an unregistered tenant hitting a read/self-service endpoint must
                // never materialize a tenant config row. No row → inherit global.
                if (!requestContext.HasGlobalScope && !string.IsNullOrEmpty(requestContext.TargetTenantId))
                {
                    var tenantConfig = await _tenantConfigService.GetConfigurationIfExistsAsync(requestContext.TargetTenantId);
                    tenantOverride = tenantConfig?.CustomUserRateLimitRequestsPerMinute;
                }

                // Edition entitlement floor (Pro: 150/min): follows the caller's HOME tenant
                // (JWT tid) — an MSP/delegated user rides on the edition of the tenant that pays for
                // their seat, not the tenant they happen to be viewing. Resolution is fail-closed
                // (any error → Community → null floor → admin default applies) and served from the
                // same 5-minute config cache. Global-scope callers have their own budgets — no floor.
                if (!requestContext.HasGlobalScope && !string.IsNullOrEmpty(requestContext.TenantId))
                {
                    var entitlements = await _entitlementService.GetEntitlementsAsync(requestContext.TenantId);
                    entitlementFloor = entitlements.UserRateLimitPerMinute;
                }
            }

            var limit = ResolveLimit(requestContext, surface, config, tenantOverride, entitlementFloor);

            // One bucket per surface: a user's portal tabs and their MCP session never count against
            // each other.
            var key = $"user_ratelimit_{surface.ToDimension()}_{requestContext.CallerId.ToLowerInvariant()}";
            result = _rateLimitService.CheckRateLimit(key, limit);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[UserRateLimit] Rate limit check failed for caller={Caller}, allowing request (fail-open)",
                requestContext.CallerId);
            await next(context);
            return;
        }

        // Always set rate limit headers for authenticated requests
        var remaining = Math.Max(0, result.MaxRequests - result.RequestsInWindow);
        var resetEpoch = DateTimeOffset.UtcNow.Add(result.WindowDuration).ToUnixTimeSeconds();

        httpContext.Response.Headers["X-RateLimit-Limit"] = result.MaxRequests.ToString();
        httpContext.Response.Headers["X-RateLimit-Remaining"] = remaining.ToString();
        httpContext.Response.Headers["X-RateLimit-Reset"] = resetEpoch.ToString();

        if (result.IsAllowed)
        {
            await next(context);
            return;
        }

        // Throttled — return 429
        var retryAfterSeconds = result.RetryAfter.HasValue
            ? (int)result.RetryAfter.Value.TotalSeconds
            : 60;

        _logger.LogWarning(
            ThrottledLogTemplate,
            requestContext.CallerId, surface.ToDimension(), result.RequestsInWindow, result.MaxRequests, retryAfterSeconds);

        // Envelope with the retry window; the counters ride in the X-RateLimit-* headers above.
        await ApiErrorWriter.WriteAsync(
            httpContext, context.GetCorrelationId(), HttpStatusCode.TooManyRequests,
            Constants.ApiErrorCodes.RateLimited,
            $"Rate limit exceeded: {result.MaxRequests} requests per minute",
            retryAfterSeconds: retryAfterSeconds);
    }
}
