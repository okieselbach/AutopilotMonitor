using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;

namespace AutopilotMonitor.Functions.Helpers;

/// <summary>
/// Resolved request context populated by PolicyEnforcementMiddleware after authentication and policy evaluation.
/// Eliminates redundant IsGlobalAdminAsync / IsTenantAdminAsync service calls in function handlers.
/// Retrieved via <c>req.GetRequestContext()</c> or <c>context.GetRequestContext()</c>.
/// </summary>
public sealed record RequestContext
{
    internal const string ItemsKey = "RequestContext";

    /// <summary>
    /// The tenant the request acts in: the user's Azure AD tenant ID (JWT tid claim), or the viewed tenant
    /// under <see cref="ViewAs"/>. Where the caller's IDENTITY is meant (bindings, presence, attribution),
    /// use <see cref="RequestContextExtensions.IdentityTenantId"/>.
    /// </summary>
    public string TenantId { get; init; } = string.Empty;

    /// <summary>The user's UPN (from JWT upn/preferred_username claim). Display/audit/row-key use — mutable.</summary>
    public string UserPrincipalName { get; init; } = string.Empty;

    /// <summary>The user's Entra object id (JWT oid). Together with <see cref="TenantId"/> the immutable half of
    /// <see cref="Security.AdminIdentity"/>; empty when the token carried none (app-only) or no JWT at all.</summary>
    public string ObjectId { get; init; } = string.Empty;

    /// <summary>
    /// True when the caller's token was obtained by a foreign client application that the client-app
    /// binding admitted; <see cref="Security.AdminIdentity.FromRequestContext"/> carries it into every cap.
    /// </summary>
    public bool ClientCapped { get; init; }

    /// <summary>
    /// What the caller's token says about itself (when Entra issued it, and whether it leaves open that the caller is
    /// external to its tenant); null without a JWT. <see cref="Security.AdminIdentity.FromRequestContext"/> carries it
    /// to the identity-binding check (D-462).
    /// </summary>
    public Security.TokenFacts? Token { get; init; }

    /// <summary>
    /// Stable identity of the authenticated caller, for THROTTLING keys only — never authorization,
    /// never audit (use <see cref="UserPrincipalName"/> there; this may be a bare object id).
    /// <para>
    /// Empty ⇔ the request carried no JWT at all (device/bootstrap or anonymous route). Those routes
    /// bring their own limits — per cert thumbprint / per bootstrap token in SecurityValidator, per
    /// client IP on the public endpoints — so an empty value means "no user bucket applies here".
    /// </para>
    /// <para>
    /// It is deliberately NOT the same field as <see cref="UserPrincipalName"/>: a valid token need
    /// not carry a UPN (app-only/client-credentials tokens do not), and such a caller still reaches
    /// every AuthenticatedUser route. Keying the throttle off the UPN alone let those tokens through
    /// unlimited; keying audit off this would write object ids where a UPN is expected.
    /// </para>
    /// </summary>
    public string CallerId { get; init; } = string.Empty;

    /// <summary>
    /// True when the real caller holds the Global Admin platform role, whatever tier admitted THIS request — the
    /// throttle role beside <see cref="CallerId"/>, for the budgets only (per-minute limit, MCP quota), never
    /// authorization.
    /// <para>
    /// It differs from <see cref="IsGlobalAdmin"/> on plain AuthenticatedUser routes (the MCP access check, the
    /// health routes, auth/me, …), whose tier admits every valid token without looking a platform role up, and under
    /// <see cref="ViewAs"/>, which decides as an emulated member. Every route counts into the same bucket, so a
    /// budget read from <see cref="IsGlobalAdmin"/> limited a Global Admin like a customer on exactly those routes.
    /// </para>
    /// </summary>
    public bool CallerIsGlobalAdmin { get; init; }

    /// <summary>
    /// True if the tier admitted the caller as a Global Admin of the platform (full read + write). Plain
    /// AuthenticatedUser resolves no role, so a Global Admin is not one there; see <see cref="CallerIsGlobalAdmin"/>.
    /// </summary>
    public bool IsGlobalAdmin { get; init; }

    /// <summary>
    /// True if the user holds the Global Reader platform role: cross-tenant read visibility equal to a
    /// Global Admin but conferring no platform write/settings capability. Mutually exclusive with
    /// <see cref="IsGlobalAdmin"/>. Semantics are ADDITIVE — this role grants read and never removes a
    /// user's independent tenant-role rights, so a UPN that is both a Global Reader and a Tenant Admin of
    /// its own tenant still passes the tenant-scoped write tiers there (the write evaluators resolve the
    /// tenant role after the GA check). A pure Global Reader (no tenant role) is read-only everywhere.
    /// </summary>
    public bool IsGlobalReader { get; init; }

    /// <summary>
    /// True when the caller has platform-wide (cross-tenant) read scope — Global Admin OR Global Reader.
    /// Use for read/visibility decisions and cross-tenant gating; use <see cref="IsGlobalAdmin"/> for writes.
    /// </summary>
    public bool HasGlobalScope => IsGlobalAdmin || IsGlobalReader;

    /// <summary>
    /// True if the caller accessed THIS request's target tenant via a delegated-admin assignment at the
    /// read tier (the "scoped global" / MSP tier — read of a SUBSET of tenants). Set only when the target
    /// tenant is in the caller's delegated scope and the route is a tenant-scoped read. Mutually exclusive
    /// with <see cref="IsDelegatedAdmin"/> for this request. Phase 1: delegation only ever grants READ.
    /// </summary>
    public bool IsDelegatedReader { get; init; }

    /// <summary>
    /// True if the caller holds the DelegatedAdmin role for this request's target tenant. Reserved for the
    /// later scoped-write phase; in the read-only phase this still confers only read (no write tier admits
    /// a delegated caller), so treat it as read for now and gate writes explicitly when wiring Phase 5.
    /// </summary>
    public bool IsDelegatedAdmin { get; init; }

    /// <summary>True when the caller reached the target via any delegated assignment (reader or admin).</summary>
    public bool IsDelegated => IsDelegatedReader || IsDelegatedAdmin;

    /// <summary>
    /// True when the caller can see a fleet of tenants — full platform scope (GA/Reader) OR a delegated
    /// subset. Visibility/nav helper; does NOT itself authorize a specific tenant (the middleware gates that).
    /// </summary>
    public bool HasFleetScope => HasGlobalScope || IsDelegated;

    /// <summary>
    /// The set of tenant IDs (lowercase) the caller is authorized for via delegated assignments, or null
    /// when the caller is not a delegated admin (or full platform scope, which is unbounded = "all tenants").
    /// Populated on cross-tenant delegated reads; consumed by cross-tenant aggregation to bound the fan-out
    /// to the delegated subset (Phase 2). Null ⇒ no delegated bound applies.
    /// </summary>
    public IReadOnlyCollection<string>? AllowedTenantIds { get; init; }

    /// <summary>True if the user is a Tenant Admin of their own tenant.</summary>
    public bool IsTenantAdmin { get; init; }

    /// <summary>The resolved role string (e.g. "GlobalAdmin", "Admin", "Operator", "Viewer").</summary>
    public string UserRole { get; init; } = string.Empty;

    /// <summary>
    /// The validated target tenant ID for this request.
    /// For RouteParam routes: the {tenantId} from the URL (after cross-tenant validation by middleware).
    /// For all other routes: equals TenantId (the JWT tenant).
    /// Handlers should use this for data access instead of extracting tenantId from route params manually.
    /// </summary>
    public string TargetTenantId { get; init; } = string.Empty;

    /// <summary>
    /// Set when a Global Admin views <see cref="TenantId"/> as one of its members (read-only "view as"):
    /// every other field then describes that emulated member, while this keeps the real caller's home
    /// tenant. Null on every ordinary request.
    /// </summary>
    public ViewAsContext? ViewAs { get; init; }
}

/// <summary>The real caller behind a view-as request: its home tenant (JWT tid) and the emulated tenant role.</summary>
public sealed record ViewAsContext(string HomeTenantId, string Role);

/// <summary>
/// Extension methods for accessing the resolved RequestContext.
/// </summary>
public static class RequestContextExtensions
{
    /// <summary>
    /// The tenant the caller's identity is bound to: the JWT tenant, also under view-as. Use it where the
    /// caller is identified (SignalR user id, presence, telemetry attribution), never for the data scope.
    /// </summary>
    public static string IdentityTenantId(this RequestContext ctx)
        => ctx.ViewAs?.HomeTenantId ?? ctx.TenantId;

    /// <summary>
    /// Gets the resolved RequestContext from FunctionContext.Items.
    /// Populated by PolicyEnforcementMiddleware for authenticated requests.
    /// Returns an empty context (all defaults) for device/anonymous routes.
    /// </summary>
    public static RequestContext GetRequestContext(this FunctionContext context)
    {
        if (context.Items.TryGetValue(RequestContext.ItemsKey, out var ctx) && ctx is RequestContext requestCtx)
            return requestCtx;
        return new RequestContext();
    }

    /// <summary>
    /// Gets the resolved RequestContext via the HTTP request's FunctionContext.
    /// </summary>
    public static RequestContext GetRequestContext(this HttpRequestData req)
        => req.FunctionContext.GetRequestContext();

    /// <summary>
    /// True if the caller is a tenant member (any Admin/Operator/Viewer role) or a Global Admin.
    /// Only meaningful when the request was evaluated under a role-resolving policy tier
    /// (MemberRead / TenantAdminOrGA / AuthenticatedUserWithRole / …); under plain AuthenticatedUser
    /// the role is not resolved and this returns false.
    /// </summary>
    public static bool IsTenantMemberOrGlobalAdmin(this RequestContext ctx)
        => ctx.HasGlobalScope
            || ctx.IsTenantMemberRole();

    /// <summary>
    /// True if the caller holds an OWN-TENANT member role (Admin/Operator/Viewer) — independent of any
    /// platform (GA/Reader) or delegated scope. Use this when a check must bind to the caller's HOME
    /// tenant specifically (e.g. cross-tenant notification groups), so a home-tenant role is never
    /// mistaken for authority over a DIFFERENT tenant's group.
    /// </summary>
    public static bool IsTenantMemberRole(this RequestContext ctx)
        => ctx.UserRole == Constants.TenantRoles.Admin
            || ctx.UserRole == Constants.TenantRoles.Operator
            || ctx.UserRole == Constants.TenantRoles.Viewer;

    /// <summary>
    /// Resolves the effective tenantId for a session-scoped request (Fragilitätsaudit P5.3 —
    /// the one implementation of the former 15-site copy-paste fallback).
    /// <para>
    /// Non-global callers always keep <see cref="RequestContext.TargetTenantId"/> (the middleware
    /// already validated it; no cross-tenant reach). Global-scope callers resolve the session's
    /// owning tenant via <see cref="ISessionRepository.ResolveSessionTenantIdAsync"/> (point-read
    /// with legacy-scan fallback) and get the resolved tenant when it differs; an unknown session
    /// keeps <see cref="RequestContext.TargetTenantId"/> so each endpoint's own not-found handling
    /// (404 / empty 200 / 400) stays in charge.
    /// </para>
    /// </summary>
    /// <param name="requireGlobalAdmin">
    /// True on WRITE paths: gate the cross-tenant resolve on <see cref="RequestContext.IsGlobalAdmin"/>
    /// instead of <see cref="RequestContext.HasGlobalScope"/>, so a read-only Global Reader can never
    /// steer a write into a foreign tenant.
    /// </param>
    public static async Task<string> ResolveSessionScopeAsync(
        this RequestContext ctx, ISessionRepository sessionRepo, string sessionId, bool requireGlobalAdmin = false)
    {
        var canReachAcrossTenants = requireGlobalAdmin ? ctx.IsGlobalAdmin : ctx.HasGlobalScope;
        if (!canReachAcrossTenants)
            return ctx.TargetTenantId;

        var resolvedTenantId = await sessionRepo.ResolveSessionTenantIdAsync(sessionId);
        if (resolvedTenantId == null || string.Equals(resolvedTenantId, ctx.TargetTenantId, StringComparison.OrdinalIgnoreCase))
            return ctx.TargetTenantId;

        // WRITE paths corroborate the lookup against the Sessions row of the resolved tenant:
        // the lookup is first-writer-wins at registration (StoreSessionAsync), but a mapping
        // whose session does not exist must never steer a Global Admin write into that tenant.
        // Silent for the operator — a miss just keeps the target tenant, so the endpoint's own
        // not-found handling answers.
        if (requireGlobalAdmin && await sessionRepo.GetSessionAsync(resolvedTenantId, sessionId) == null)
            return ctx.TargetTenantId;

        return resolvedTenantId;
    }

    /// <summary>Gets the correlation ID for this request (set by CorrelationIdMiddleware).</summary>
    public static string GetCorrelationId(this FunctionContext context)
    {
        if (context.Items.TryGetValue("CorrelationId", out var id) && id is string correlationId)
            return correlationId;
        return string.Empty;
    }
}
