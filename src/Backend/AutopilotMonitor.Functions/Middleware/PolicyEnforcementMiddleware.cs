using System.Net;
using System.Security.Claims;
using AutopilotMonitor.Functions.Extensions;
using AutopilotMonitor.Functions.Functions.Admin;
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
/// Policy enforcement middleware that evaluates the EndpointAccessPolicyCatalog against each request
/// and blocks requests that don't meet the required policy. Fail-closed: unregistered routes are denied.
///
/// Phase 3 of the auth refactor: replaces both PolicyAuditMiddleware (logging-only) and
/// MemberAuthorizationMiddleware (coarse member check) with catalog-driven enforcement.
///
/// Middleware order: AuthenticationMiddleware → PolicyEnforcementMiddleware → Function
/// </summary>
public class PolicyEnforcementMiddleware : IFunctionsWorkerMiddleware
{
    /// <summary>
    /// Throttle bucket for an authenticated token that carries no identifying claim at all (no upn,
    /// oid, sub, appid or azp). Every real Entra token has at least a <c>sub</c>, so this is a
    /// fail-closed backstop rather than a live code path: such callers share one bucket instead of
    /// escaping the limiter. Deliberately NOT "anonymous" — that value is reserved for the log
    /// rendering of unauthenticated calls and must never become a rate-limit key again.
    /// </summary>
    internal const string UnidentifiedCallerBucket = "unidentified-token";

    private readonly ILogger<PolicyEnforcementMiddleware> _logger;
    private readonly GlobalAdminService _globalAdminService;
    private readonly DelegatedAdminService _delegatedAdminService;
    private readonly AdminIdentityBindingService _identityBindings;
    private readonly TenantMemberRoleResolver _memberRoleResolver;
    private readonly TenantConfigurationService _tenantConfigService;
    private readonly IPrivilegedDenialReporter _denialReporter;

    /// <summary>Longest header value that lands in a denial record; anything beyond is caller noise.</summary>
    private const int MaxDenialHeaderLength = 64;

    /// <summary>Log reason of a certificate route refused by the app that serves none (421).</summary>
    internal const string DeviceRouteOnPortalRoleReason = "DeviceRouteOnPortalRole";

    /// <summary>Log reason of any other route refused by the app that serves devices only (421).</summary>
    internal const string NonDeviceRouteOnDeviceRoleReason = "NonDeviceRouteOnDeviceRole";

    /// <summary>
    /// What this app serves. A property, so a test decides one instance as another app without the
    /// process-wide setting.
    /// </summary>
    internal BackendRole Role { get; init; } = BackendRoleSetting.Current;

    /// <summary>
    /// Why an app of the given role refuses a catalogued route (421), or null when it serves it.
    /// Two stages share this one answer and must never disagree: the authentication stage lets a
    /// refused route pass without validating a sign-in, and <see cref="DecideAsync"/> refuses it.
    /// <list type="bullet">
    /// <item>An app whose platform verifies no client certificate never serves the routes a
    /// certificate authenticates; a bootstrap token sent to one of them is refused as well.</item>
    /// <item>The app for devices serves the certificate routes and the health probe, nothing else.
    /// Its platform asks every caller for a client certificate, so a route that authenticates
    /// another way has no caller there, and a portal query or a bootstrap call can never run on
    /// the instances that serve devices.</item>
    /// </list>
    /// </summary>
    internal static string? RoleRefusalReason(EndpointPolicyEntry entry, BackendRole role)
    {
        if (entry.AuthenticatesByClientCertificate)
            return role.ServesCertificateRoutes() ? null : DeviceRouteOnPortalRoleReason;
        if (entry.ServedByEveryApp || role.ServesRoutesWithoutCertificate())
            return null;
        return NonDeviceRouteOnDeviceRoleReason;
    }

    public PolicyEnforcementMiddleware(
        ILogger<PolicyEnforcementMiddleware> logger,
        GlobalAdminService globalAdminService,
        DelegatedAdminService delegatedAdminService,
        AdminIdentityBindingService identityBindings,
        TenantMemberRoleResolver memberRoleResolver,
        TenantConfigurationService tenantConfigService,
        IPrivilegedDenialReporter denialReporter)
    {
        _logger = logger;
        _globalAdminService = globalAdminService;
        _delegatedAdminService = delegatedAdminService;
        _identityBindings = identityBindings;
        _memberRoleResolver = memberRoleResolver;
        _tenantConfigService = tenantConfigService;
        _denialReporter = denialReporter;
    }

    public async Task Invoke(FunctionContext context, FunctionExecutionDelegate next)
    {
        var httpContext = context.GetHttpContext();
        if (httpContext == null)
        {
            // Non-HTTP trigger (e.g. timer, queue) — no auth needed
            await next(context);
            return;
        }

        var requestPath = httpContext.Request.Path.Value ?? string.Empty;
        var httpMethod = httpContext.Request.Method;
        // Joined like the handlers' req.Query, which comma-joins a repeated key (empty values included): the
        // cross-tenant decision is taken on the very string the handler reads, never on the first of several values.
        var queryTenantId = httpContext.Request.Query.TryGetValue("tenantId", out var tenantIdValues)
            ? string.Join(",", tenantIdValues.ToArray())
            : null;

        // Sanitized copies for logging only — never used for routing/authorization decisions.
        var logPath = LogSanitizer.Clean(requestPath);
        var logMethod = LogSanitizer.Clean(httpMethod);

        // Authenticated principal set by AuthenticationMiddleware (null on anonymous/device routes).
        // Read from FunctionContext.Items (reliable in the isolated worker) rather than httpContext.User.
        ClaimsPrincipal? principal = null;
        if (context.Items.TryGetValue("ClaimsPrincipal", out var principalObj)
            && principalObj is ClaimsPrincipal cp
            && cp.Identity?.IsAuthenticated == true)
        {
            principal = cp;
        }

        var viewAs = ViewAsTarget.FromHeaders(
            httpContext.Request.Headers[ViewAsHeaders.Tenant].FirstOrDefault(),
            httpContext.Request.Headers[ViewAsHeaders.Role].FirstOrDefault());

        // A signed-in caller that has just written a tenant configuration asks for the stored row
        // (StoredConfigHeader); the request row counts how often that happens.
        var readStoredConfig = principal != null && StoredConfigHeader.IsSet(httpContext);
        if (readStoredConfig)
            context.Items[RequestRowMarkers.ConfigRefreshKey] = RequestRowMarkers.ConfigRefreshHint;

        // All authorization + RequestContext construction is the transport-agnostic DecideAsync seam.
        // Fail-closed on service errors: return 503 (not 500) so clients can retry.
        PolicyResult result;
        try
        {
            result = await DecideAsync(httpMethod, requestPath, queryTenantId, principal, ClientSourceHeader.IsMcp(httpContext), viewAs, readStoredConfig);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[PolicyEnforcement] Service error evaluating policy for {Method} {Path}", logMethod, logPath);
            await ApiErrorWriter.WriteAsync(
                httpContext, context.GetCorrelationId(), HttpStatusCode.ServiceUnavailable,
                Constants.ApiErrorCodes.ServiceUnavailable,
                "Authorization service temporarily unavailable. Please retry.",
                retryAfterSeconds: 5);
            return;
        }

        if (result.Allowed)
        {
            context.Items[RequestContext.ItemsKey] = result.Context!;
            if (result.Context!.ViewAs != null)
                Telemetry.ViewAsTelemetryProcessor.Enter(result.Context.TenantId);
            _logger.LogDebug("[PolicyEnforcement] ALLOW {Method} {Path} user={User} role={Role}",
                logMethod, logPath, LogSanitizer.Clean(result.UserIdentifier), result.UserRole);
            await next(context);
            return;
        }

        // Caller-supplied headers: sanitized + truncated before they reach a log line or a table row.
        var clientSource = DenialHeader(httpContext, "X-Client-Source");
        var mcpToolName = DenialHeader(httpContext, "X-MCP-Tool-Name");
        _logger.LogWarning("[PolicyEnforcement] DENIED {Method} {Path} status={Status} user={User} role={Role} reason={Reason} oid={Oid} tid={Tid} clientSource={ClientSource} mcpTool={McpTool}",
            logMethod, logPath, result.StatusCode, LogSanitizer.Clean(result.UserIdentifier), result.UserRole, result.LogReason,
            LogSanitizer.Clean(principal?.GetObjectId()), LogSanitizer.Clean(principal?.GetTenantId()), clientSource, mcpToolName);
        await ReportPrivilegedDenialAsync(context, result, httpMethod, requestPath, principal, clientSource, mcpToolName, viewAs != null);
        // Envelope: the human message is `error`, the policy code (Forbidden, CrossTenantAccessDenied,
        // TenantSuspended, McpDisabled, AuthenticationRequired, InsufficientPermissions, FreshTokenRequired) is `code`.
        await ApiErrorWriter.WriteAsync(
            httpContext, context.GetCorrelationId(), (HttpStatusCode)result.StatusCode,
            result.ErrorCode ?? Constants.ApiErrorCodes.Forbidden, result.ErrorMessage ?? "Access denied.");
    }

    private static string? DenialHeader(HttpContext httpContext, string name)
    {
        var raw = LogSanitizer.Clean(httpContext.Request.Headers[name].FirstOrDefault());
        return string.IsNullOrEmpty(raw) ? null : Truncate(raw, MaxDenialHeaderLength);
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    /// <summary>
    /// ASSUME-BREACH layer for the Global-Admin-only surface. A 403 on a <c>GlobalAdminOnly</c> route by
    /// an authenticated caller is the one denial that must never pass silently: it is either an operator
    /// on the wrong account, a Global Reader overreaching, or someone probing the raw table/log proxies.
    /// The event carries the backend's own view of the JWT (upn/oid/tid) plus the MCP tool name when the
    /// call came through the MCP's access probe. 401s (no JWT / no upn) are not probes and stay log-only,
    /// as do unregistered routes (anonymous scanner noise). The role lookup here is cached and only runs
    /// on this rare path; it distinguishes a known Global Reader (Warning) from an outsider (Critical).
    /// </summary>
    private async Task ReportPrivilegedDenialAsync(
        FunctionContext context, PolicyResult result, string httpMethod, string requestPath,
        ClaimsPrincipal? principal, string? clientSource, string? mcpToolName, bool viewAsRequested)
    {
        if (!IsPrivilegedDenial(result, viewAsRequested) || principal == null)
            return;
        try
        {
            var globalRole = await _globalAdminService.GetGlobalRoleAsync(AdminIdentity.FromPrincipal(principal));
            var denial = BuildPrivilegedDenial(result, httpMethod, requestPath, principal, globalRole,
                clientSource, mcpToolName, context.GetCorrelationId());
            _denialReporter.Report(denial);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[PolicyEnforcement] privileged-denial reporting failed");
        }
    }

    /// <summary>
    /// A 403 by an authenticated caller on a GlobalAdminOnly route — the only denial that is reported. Under
    /// view-as the emulated member's denials are the expected picture and stay silent; the report is then the
    /// refused view-as itself (someone without Global Admin sending the header).
    /// </summary>
    internal static bool IsPrivilegedDenial(PolicyResult result, bool viewAsRequested = false)
        => !result.Allowed
            && result.StatusCode == (int)HttpStatusCode.Forbidden
            && (viewAsRequested
                ? result.ErrorCode == Constants.ApiErrorCodes.ViewAsNotAllowed
                : result.Policy == EndpointPolicy.GlobalAdminOnly);

    /// <summary>Longest request path kept in a denial record; the route catalog has nothing longer.</summary>
    private const int MaxDenialPathLength = 256;

    /// <summary>
    /// Pure projection of a denial into the record the reporter writes; separated so tests can pin it
    /// without an HttpContext. Method and path are caller-controlled too (the path is percent-DECODED,
    /// so %0A arrives as a newline) and the record's text reaches log lines, the ops-events table and
    /// the alert channels — sanitized and capped here, once, before any of that.
    /// </summary>
    internal static PrivilegedDenial BuildPrivilegedDenial(
        PolicyResult result, string httpMethod, string requestPath, ClaimsPrincipal principal, string? globalRole,
        string? clientSource, string? mcpToolName, string? correlationId)
        => new(
            Method: LogSanitizer.Clean(httpMethod) ?? string.Empty,
            Path: Truncate(LogSanitizer.Clean(requestPath) ?? string.Empty, MaxDenialPathLength),
            StatusCode: result.StatusCode,
            Reason: result.LogReason,
            Policy: result.Policy?.ToString() ?? string.Empty,
            CallerId: principal.GetCallerId() ?? UnidentifiedCallerBucket,
            Upn: principal.GetUserPrincipalName(),
            ObjectId: principal.GetObjectId(),
            TenantId: principal.GetTenantId(),
            CallerRole: globalRole ?? "None",
            ClientSource: clientSource,
            McpToolName: mcpToolName,
            CorrelationId: string.IsNullOrEmpty(correlationId) ? null : correlationId);

    /// <summary>
    /// Transport-agnostic authorization decision: catalog lookup → policy evaluation → cross-tenant
    /// enforcement → RequestContext construction. Returns an allow (carrying the resolved RequestContext)
    /// or a deny (carrying the HTTP status + error payload). Extracted from <see cref="Invoke"/> so the
    /// full decision — including the additive tenant-role resolution that drives RequestContext.IsTenantAdmin —
    /// is unit-testable without faking the worker's HttpContext feature. <see cref="Invoke"/> is a thin
    /// adapter that reads the request, calls this, and writes the response.
    /// <paramref name="isMcpClient"/> is the self-declared <c>X-Client-Source: mcp</c> marker: it only ever
    /// narrows (the tenant MCP switch), never grants. <paramref name="viewAs"/> (the view-as headers) only
    /// ever narrows too: a Global Admin is decided as the emulated member of the viewed tenant, read-only.
    /// <paramref name="readStoredConfig"/> (<see cref="StoredConfigHeader"/>) reads the stored configuration of
    /// the acting and the target tenant into this instance's cache first, so this decision and the function
    /// behind it see what the caller has just written through another instance.
    /// </summary>
    internal async Task<PolicyResult> DecideAsync(
        string httpMethod, string requestPath, string? queryTenantId, ClaimsPrincipal? principal,
        bool isMcpClient = false, ViewAsTarget? viewAs = null, bool readStoredConfig = false)
    {
        // Sanitized copies for logging only — never used for routing/authorization decisions.
        var logPath = LogSanitizer.Clean(requestPath);
        var logMethod = LogSanitizer.Clean(httpMethod);

        var catalogEntry = EndpointAccessPolicyCatalog.FindPolicy(httpMethod, requestPath);
        if (catalogEntry == null)
        {
            // Fail-closed: unregistered route → 403
            _logger.LogError("[PolicyEnforcement] BLOCKED unregistered route: {Method} {Path} — not in catalog (fail-closed)",
                logMethod, logPath);
            return PolicyResult.Deny((int)HttpStatusCode.Forbidden, "Forbidden", "Access denied.", "anonymous", "N/A", "Unregistered");
        }

        // A route this app's role does not serve is refused before any credential is looked at: the
        // authentication stage lets it pass unvalidated on the same answer (RoleRefusalReason), so
        // this refusal is what stands between such a request and its function.
        var roleRefusal = RoleRefusalReason(catalogEntry, Role);
        if (roleRefusal != null)
        {
            var message = roleRefusal == DeviceRouteOnPortalRoleReason
                ? BackendRoleSetting.DeviceRouteRefusedMessage
                : BackendRoleSetting.NonDeviceRouteRefusedMessage;
            return PolicyResult.Deny((int)HttpStatusCode.MisdirectedRequest, Constants.ApiErrorCodes.Forbidden,
                message, "anonymous", "N/A", roleRefusal, catalogEntry.Policy);
        }

        // View as tenant: admitted first, then decided by the same evaluators over an emulated member of the
        // viewed tenant — everything below runs in that tenant (cross-tenant check, suspension gate, context).
        // Routes without a JWT tier ignore the headers.
        var jwtTenantId = principal?.GetTenantId() ?? string.Empty;
        ViewAsTarget? viewing = null;
        if (viewAs != null && catalogEntry.Policy is not (EndpointPolicy.PublicAnonymous or EndpointPolicy.DeviceOrBootstrapAuth))
        {
            var refusal = await AdmitViewAsAsync(viewAs, principal, isMcpClient, catalogEntry);
            if (refusal != null)
                return refusal;
            viewing = viewAs;
        }
        var actingTenantId = viewing?.TenantId ?? jwtTenantId;

        // Before the roles and the suspension gate below, which read this tenant's configuration too.
        readStoredConfig = readStoredConfig && principal != null;
        if (readStoredConfig)
            await _tenantConfigService.RefreshFromStoreAsync(actingTenantId);

        var roles = viewing == null ? CallerRoles.Real(this, principal) : CallerRoles.Emulated(viewing.Role);

        var decision = await EvaluateCatalogPolicyAsync(principal, catalogEntry, roles, actingTenantId);

        var upn = principal?.GetUserPrincipalName();
        var isGlobalAdmin = decision.IsAllowed && decision.UserRole == Constants.GlobalRoles.GlobalAdmin;
        var isGlobalReader = decision.IsAllowed && decision.UserRole == Constants.GlobalRoles.GlobalReader;
        // Platform-wide read scope (GA or Reader) governs cross-tenant visibility; write power is GA only.
        var hasGlobalScope = isGlobalAdmin || isGlobalReader;

        // Resolve the target tenant for tenant-scoped routes ({tenantId} in path, or ?tenantId= query).
        // crossTenant = the route names a tenant OTHER than the caller's JWT tenant.
        var (targetTenantId, namedTarget) = ResolveTarget(catalogEntry, requestPath, queryTenantId, actingTenantId);
        var crossTenant = namedTarget != null
            && !string.Equals(namedTarget, actingTenantId, StringComparison.OrdinalIgnoreCase);

        // Delegated ("scoped global" / MSP) resolution. A delegated admin reaches a SUBSET of tenants —
        // ONLY on tenant-scoped read routes where the named target is in its scope. We resolve lazily:
        // skip when the caller already has full platform scope, is anonymous, or the request is not a
        // cross-tenant scoped route (own-tenant + non-scoped routes never need a delegated grant). This
        // keeps the common authenticated path free of the extra table read.
        string? delegatedRole = null;
        IReadOnlyCollection<string>? allowedTenantIds = null;
        var isScopedRoute = catalogEntry.TenantScoping is TenantScoping.RouteParam or TenantScoping.QueryParam;
        if (!hasGlobalScope && !string.IsNullOrEmpty(upn) && isScopedRoute && crossTenant)
        {
            // Full identity (upn + tid + oid): the scope resolves only for the bound identity, and the home
            // tenant (JWT tid) gates it — MSP seats require a Pro home tenant.
            var scope = await roles.DelegatedScopeAsync();
            delegatedRole = scope.RoleFor(namedTarget);
            if (delegatedRole != null)
                allowedTenantIds = scope.TenantIds;
        }
        // A delegated grant only applies to the READ tiers — never to write tiers (TenantAdminOrGA,
        // GlobalAdminOnly, …). This is the single fact that keeps delegation read-only in this phase and
        // prevents a delegated READER from crossing into a write on a tenant they merely read.
        // ExcludeDelegated routes (platform-operational GA/Reader-only reads whose {tenantId} template forces
        // RouteParam) opt OUT of the delegated rescue entirely — the None-equivalent for a scoped route.
        var delegatedGrantsRead = delegatedRole != null && IsDelegatedReadTier(catalogEntry.Policy)
            && !catalogEntry.ExcludeDelegated;

        // Policy-tier admission. If the evaluator denied a delegated-only caller (no own-tenant membership,
        // no platform role) but they ARE a delegated reader of this read route's target, rescue the denial.
        if (!decision.IsAllowed)
        {
            if (delegatedGrantsRead)
            {
                decision = CatalogDecisionResult.Allow(decision.UserIdentifier, Constants.DelegatedRoles.DelegatedReader, "DelegatedScope");
            }
            else
            {
                var status = decision.Reason is "NoJWT" or "MissingClaims"
                    ? HttpStatusCode.Unauthorized
                    : HttpStatusCode.Forbidden;
                var (code, message) = status == HttpStatusCode.Unauthorized
                    ? ("AuthenticationRequired", "Authentication required. Please provide a valid JWT token.")
                    : ("InsufficientPermissions", "Access denied. You do not have permission to access this resource.");
                return PolicyResult.Deny((int)status, code, message, decision.UserIdentifier, decision.UserRole, decision.Reason, catalogEntry.Policy);
            }
        }

        // Cross-tenant enforcement: a caller may reach a tenant other than its own ONLY with full platform
        // scope OR a delegated READ grant for that exact target. Applies to RouteParam/QueryParam routes.
        if (crossTenant && !hasGlobalScope && !delegatedGrantsRead)
        {
            _logger.LogWarning("[PolicyEnforcement] BLOCKED cross-tenant access: user={User} jwtTenant={JwtTenant} target={Target} scoping={Scoping} path={Path}",
                LogSanitizer.Clean(decision.UserIdentifier), LogSanitizer.Clean(actingTenantId), LogSanitizer.Clean(namedTarget), catalogEntry.TenantScoping, logPath);
            return PolicyResult.Deny((int)HttpStatusCode.Forbidden, "CrossTenantAccessDenied",
                "Access denied. You can only access your own tenant's resources.",
                decision.UserIdentifier, decision.UserRole, "CrossTenant", catalogEntry.Policy);
        }

        // The target of an admitted cross-tenant call (Global Admin, delegated reader) likewise; only
        // past the cross-tenant check, so nobody makes this instance read a tenant it may not reach.
        if (readStoredConfig && !string.Equals(targetTenantId, actingTenantId, StringComparison.OrdinalIgnoreCase))
            await _tenantConfigService.RefreshFromStoreAsync(targetTenantId);

        // Tenant suspension gate — the operator kill-switch (TenantConfiguration.Disabled/DisabledUntil) and
        // the offboarding tombstone. Enforced HERE, on the shared authorization path, so it covers every
        // tenant-scoped API call and not just the SPA's auth/me login probe (which also carries it, for the
        // richer client payload). Both the caller's HOME tenant (JWT tid) and the request's TARGET tenant are
        // checked: a suspended tenant's members lose everything, including delegated reach into other tenants,
        // and nobody without platform scope reaches a suspended target. Platform operators (GA/Reader) bypass —
        // they must still administer the suspended tenant. Anonymous/device routes bring their own gate
        // (SecurityValidator → 403 TenantDisabled). Cached, side-effect-free read; a missing row is not disabled.
        // An AllowedDuringOffboarding route ignores the offboarding tombstone alone (the departing admin's
        // farewell feedback arrives after their own tenant was tombstoned); any other suspension still holds.
        if (principal != null && !hasGlobalScope)
        {
            var gateConfigs = await LoadGateConfigsAsync(actingTenantId, targetTenantId);
            var suspended = gateConfigs.FirstOrDefault(c => c.IsCurrentlyDisabled()
                && !(catalogEntry.AllowedDuringOffboarding && TenantOffboardFunction.IsOffboardingTombstone(c)));
            if (suspended != null)
            {
                _logger.LogWarning("[PolicyEnforcement] BLOCKED suspended tenant: user={User} tenant={Tenant} path={Path}",
                    LogSanitizer.Clean(decision.UserIdentifier), LogSanitizer.Clean(suspended.TenantId), logPath);
                return PolicyResult.Deny((int)HttpStatusCode.Forbidden, "TenantSuspended",
                    !string.IsNullOrEmpty(suspended.DisabledReason)
                        ? suspended.DisabledReason
                        : "Your tenant has been suspended. Please contact support for more information.",
                    decision.UserIdentifier, decision.UserRole, "TenantSuspended", catalogEntry.Policy);
            }

            // Tenant MCP switch (TenantConfiguration.McpDisabled, operator control) — the per-request half of
            // the gate McpUserService applies at the MCP front door. Same reach as the suspension gate, but only
            // for requests the MCP server forwards: a member of a closed tenant loses MCP everywhere, and no
            // MCP call reaches a closed tenant as its target (delegated / MSP reads included). Direct portal
            // or API use with a personal token is untouched — the switch closes the AI channel, not the data.
            if (isMcpClient)
            {
                var mcpClosed = gateConfigs.FirstOrDefault(c => c.McpDisabled);
                if (mcpClosed != null)
                {
                    _logger.LogWarning("[PolicyEnforcement] BLOCKED MCP-disabled tenant: user={User} tenant={Tenant} path={Path}",
                        LogSanitizer.Clean(decision.UserIdentifier), LogSanitizer.Clean(mcpClosed.TenantId), logPath);
                    return PolicyResult.Deny((int)HttpStatusCode.Forbidden, "McpDisabled",
                        McpUserService.McpDisabledMessage(mcpClosed),
                        decision.UserIdentifier, decision.UserRole, "McpDisabled", catalogEntry.Policy);
                }
            }
        }

        // Merge delegated state from the two delegated admission paths:
        //  • scoped-route (RouteParam/QueryParam): a single-tenant cross-tenant read — delegatedRole +
        //    allowedTenantIds were set above.
        //  • GlobalReadOrDelegatedSubset tier (aggregate, no single target): the evaluator carried the
        //    managed tenant set on the decision instead. Either way the caller is a delegated reader here.
        var admittedViaDelegatedSubset = decision.AllowedTenantIds != null;
        var effectiveAllowedTenantIds = allowedTenantIds ?? decision.AllowedTenantIds;
        // The bounded (MSP) set seen through MCP loses every tenant that closed its MCP surface — otherwise a
        // closed customer's data would still flow into the MSP's fleet aggregate. Narrowing only ever shrinks
        // the bound and never turns it into null (null = unbounded for the repository); an empty set is fine.
        if (isMcpClient && effectiveAllowedTenantIds != null)
            effectiveAllowedTenantIds = await WithoutMcpDisabledAsync(effectiveAllowedTenantIds);

        // The budgets follow the real caller, not the tier that admitted it: plain AuthenticatedUser admits without a
        // platform-role lookup and view-as decides as an emulated member, so the real role is asked here (a cache hit
        // wherever a tier or the view-as admission looked it up already).
        var callerIsGlobalAdmin = isGlobalAdmin
            || (principal != null && await CallerRoles.Real(this, principal).IsGlobalAdminAsync());

        var requestContext = new RequestContext
        {
            TenantId = actingTenantId,
            TargetTenantId = targetTenantId,
            ViewAs = viewing == null ? null : new ViewAsContext(jwtTenantId, viewing.Role),
            // ONLY a genuine JWT UPN lands here — never the "anonymous" placeholder that
            // decision.UserIdentifier carries on device/anonymous routes. The placeholder used to be
            // published here, which collapsed the entire agent fleet (every tenant) into one shared
            // user_ratelimit_anonymous bucket and 429'd agent telemetry fleet-wide. It stays on
            // decision.UserIdentifier for log lines, where "anonymous" is the useful rendering.
            UserPrincipalName = upn ?? string.Empty,
            ObjectId = principal?.GetObjectId() ?? string.Empty,
            ClientCapped = principal?.IsClientCapped() ?? false,
            Token = principal == null ? null : TokenFacts.Of(principal),
            // Throttle identity — NOT the same thing as the UPN. Empty only when the request carried
            // no JWT at all (device/anonymous routes, which bring their own limits). An authenticated
            // caller ALWAYS gets a non-empty value, including app-only tokens that carry no upn:
            // those authenticate fine and reach every AuthenticatedUser route, so keying the throttle
            // off the UPN alone would let them through unlimited. Fail closed if a token somehow
            // carries no identifying claim at all — a shared bucket is the safe answer there.
            CallerId = principal is null
                ? string.Empty
                : (principal.GetCallerId() ?? UnidentifiedCallerBucket),
            CallerIsGlobalAdmin = callerIsGlobalAdmin,
            IsGlobalAdmin = isGlobalAdmin,
            IsGlobalReader = isGlobalReader,
            // Delegated flags reflect the caller's role for THIS request (null unless a delegated grant
            // applied — either a single-tenant scoped read or the bounded-subset aggregate tier). Read only:
            // no write tier admits a delegated caller.
            IsDelegatedReader = delegatedRole == Constants.DelegatedRoles.DelegatedReader || admittedViaDelegatedSubset,
            IsDelegatedAdmin = delegatedRole == Constants.DelegatedRoles.DelegatedAdmin,
            AllowedTenantIds = effectiveAllowedTenantIds,
            // Additive: a caller's tenant-admin status is its OWN-TENANT role, independent of any
            // platform role. Evaluators that admit via a platform-role branch still surface the
            // resolved tenant role on decision.TenantRole; pure-tenant branches leave it null and
            // carry the role in UserRole — so fall back to UserRole when TenantRole is unset.
            IsTenantAdmin = (decision.TenantRole ?? decision.UserRole) == Constants.TenantRoles.Admin,
            UserRole = decision.UserRole
        };

        return PolicyResult.Allow(requestContext, decision.UserIdentifier, decision.UserRole);
    }

    /// <summary>
    /// Returns the configuration of the first currently-suspended tenant among the caller's home tenant and
    /// the request target (null when neither is suspended). <see cref="TenantConfigurationService.TryGetConfigurationAsync"/>
    /// is cached (5 min TTL, same as the agent gate) and never persists a default row.
    /// <see cref="TenantConfiguration.IsCurrentlyDisabled"/> already treats an elapsed DisabledUntil as
    /// re-enabled, so the gate lifts on its own; auth/me persists the flip on the next login.
    /// </summary>
    private async Task<IReadOnlyList<TenantConfiguration>> LoadGateConfigsAsync(string jwtTenantId, string targetTenantId)
    {
        var (homeConfig, _) = await _tenantConfigService.TryGetConfigurationAsync(jwtTenantId);
        if (string.Equals(targetTenantId, jwtTenantId, StringComparison.OrdinalIgnoreCase))
            return new[] { homeConfig };

        var (targetConfig, _) = await _tenantConfigService.TryGetConfigurationAsync(targetTenantId);
        return new[] { homeConfig, targetConfig };
    }

    /// <summary>
    /// The bound minus every tenant whose MCP surface is closed (cached, side-effect-free reads — one per
    /// managed tenant, only on delegated MCP requests). Never null: see the isolation invariant at the call site.
    /// </summary>
    private async Task<IReadOnlyCollection<string>> WithoutMcpDisabledAsync(IReadOnlyCollection<string> tenantIds)
    {
        var admitted = new List<string>(tenantIds.Count);
        foreach (var tenantId in tenantIds)
        {
            var (config, _) = await _tenantConfigService.TryGetConfigurationAsync(tenantId);
            if (!config.McpDisabled)
                admitted.Add(tenantId);
        }
        return admitted;
    }

    /// <summary>
    /// Admission of a view-as request before any policy evaluation: usable headers, a Global Admin in person
    /// (an MCP call never; a foreign client app's capped identity holds no platform role), an onboarded
    /// tenant, and a route that only reads. Null = admitted.
    /// </summary>
    private async Task<PolicyResult?> AdmitViewAsAsync(
        ViewAsTarget viewAs, ClaimsPrincipal? principal, bool isMcpClient, EndpointPolicyEntry entry)
    {
        var user = principal?.GetUserPrincipalName() ?? "anonymous";
        if (principal == null)
            return PolicyResult.Deny((int)HttpStatusCode.Unauthorized, Constants.ApiErrorCodes.AuthenticationRequired,
                "Authentication required. Please provide a valid JWT token.", user, "N/A", "NoJWT", entry.Policy);

        if (!viewAs.IsValid)
            return PolicyResult.Deny((int)HttpStatusCode.BadRequest, Constants.ApiErrorCodes.ViewAsInvalid,
                "View as: the tenant must be a tenant ID and the role Admin, Operator or Viewer.", user, "N/A", "ViewAsInvalid", entry.Policy);

        var identity = AdminIdentity.FromPrincipal(principal);
        var globalRole = isMcpClient ? null : await _globalAdminService.GetGlobalRoleAsync(identity);
        if (globalRole != Constants.GlobalRoles.GlobalAdmin)
        {
            // A token the caller's identity binding predates (a grant or a rebind after it, D-462) shows no platform role
            // yet. auth/me carries the view-as headers, so a 403 here would hide auth/me's own 401, drop the view and
            // report a privileged denial against the Global Admin: ask for the new token instead, the portal fetches it.
            if (!isMcpClient && await _identityBindings.AwaitsFreshTokenAsync(identity))
                return PolicyResult.Deny((int)HttpStatusCode.Unauthorized, Constants.ApiErrorCodes.FreshTokenRequired,
                    McpAccessCheckResult.FreshTokenReason, user, "N/A", "FreshTokenRequired", entry.Policy);
            return PolicyResult.Deny((int)HttpStatusCode.Forbidden, Constants.ApiErrorCodes.ViewAsNotAllowed,
                "Viewing a tenant as its member is reserved for Global Admins.", user, globalRole ?? "N/A", "ViewAsNotAllowed", entry.Policy);
        }

        var (_, exists) = await _tenantConfigService.TryGetConfigurationAsync(viewAs.TenantId);
        if (!exists)
            return PolicyResult.Deny((int)HttpStatusCode.NotFound, Constants.ApiErrorCodes.ViewAsTenantNotFound,
                "View as: no onboarded tenant has this ID.", user, globalRole, "ViewAsTenantNotFound", entry.Policy);

        if (entry.ViewAsAccess == ViewAsAccess.Write)
            return PolicyResult.Deny((int)HttpStatusCode.Forbidden, Constants.ApiErrorCodes.ViewAsReadOnly,
                ViewAsTarget.ReadOnlyMessage, user, globalRole, "ViewAsReadOnly", entry.Policy);

        return null;
    }

    /// <summary>
    /// Resolves the request's target tenant. Returns the effective TargetTenantId (defaults to the JWT
    /// tenant) and the explicitly-named tenant from the route/query (null when the route does not name one,
    /// so the caller can distinguish "no target named" from "target == own tenant"). Pure — no auth.
    /// </summary>
    private static (string targetTenantId, string? namedTarget) ResolveTarget(
        EndpointPolicyEntry catalogEntry, string requestPath, string? queryTenantId, string jwtTenantId)
    {
        if (catalogEntry.TenantScoping == TenantScoping.RouteParam)
        {
            var normalizedPath = requestPath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
                ? requestPath.Substring(5)
                : requestPath;
            var routeTenantId = catalogEntry.RouteRegex.Match(normalizedPath).Groups["tenantId"].Value;
            if (!string.IsNullOrEmpty(routeTenantId))
                return (routeTenantId, routeTenantId);
        }
        else if (catalogEntry.TenantScoping == TenantScoping.QueryParam && !string.IsNullOrWhiteSpace(queryTenantId))
        {
            return (queryTenantId, queryTenantId);
        }

        return (jwtTenantId, null);
    }

    /// <summary>
    /// The READ policy tiers a delegated (scoped-global / MSP) assignment may satisfy for a tenant in its
    /// scope. Deliberately excludes every write tier (TenantAdminOrGA, BootstrapManagerOrGA, GlobalAdminOnly).
    ///
    /// GlobalReadOrAdmin is included (Phase 2a) BUT a delegated grant only ever fires on a tenant-SCOPED
    /// route (RouteParam / QueryParam) for a target in the caller's allowed set — see the
    /// <c>isScopedRoute &amp;&amp; crossTenant</c> guard in <see cref="DecideAsync"/>. A delegated caller therefore
    /// reaches a GlobalReadOrAdmin endpoint ONLY on its single-tenant (?tenantId=X / {tenantId}) path, never
    /// the no-tenantId AGGREGATE path (which fans out over ALL tenants). The catalog enforces the other half
    /// of this invariant: ONLY GlobalReadOrAdmin routes that strictly restrict to the named tenant carry
    /// QueryParam/RouteParam scoping; aggregate-only routes stay TenantScoping.None and are thus unreachable
    /// by delegated callers. Bounded cross-tenant aggregation for the fleet view is a separate later step.
    /// </summary>
    private static bool IsDelegatedReadTier(EndpointPolicy policy)
        => policy is EndpointPolicy.MemberRead
            or EndpointPolicy.TenantAdminOrGlobalReader
            or EndpointPolicy.GlobalReadOrAdmin
            // Subset-tier routes (global/sessions, global/stats/sessions) admit a delegated caller for the
            // bounded AGGREGATE (no tenantId, handler bounds to AllowedTenantIds); the single-tenant ?tenantId=
            // DRILL still flows through the scoped-route cross-tenant guard, which requires this tier to count
            // as a delegated read tier so RoleFor(target) can rescue the cross-tenant block.
            or EndpointPolicy.GlobalReadOrDelegatedSubset;

    private static async Task<CatalogDecisionResult> EvaluateCatalogPolicyAsync(
        ClaimsPrincipal? principal, EndpointPolicyEntry entry, CallerRoles roles, string actingTenantId)
    {
        // principal is the authenticated ClaimsPrincipal (set by AuthenticationMiddleware), or null on
        // anonymous/device routes — resolved by the caller (Invoke / DecideAsync). Every role below comes
        // from `roles`, the tenant from actingTenantId (the JWT tenant, or the viewed one under view-as).
        var tenantId = principal == null ? null : actingTenantId;
        var upn = principal?.GetUserPrincipalName();
        var userIdentifier = upn ?? "anonymous";

        // An application principal (app-only token) is a member, a delegated reader or nothing — never
        // "some authenticated person". The roleless tiers admit any valid token, so they are closed to
        // applications unless the catalog entry opted in (auth/mcp). Every role-gated tier below already
        // resolves the app:<client-id> key through the same tables as a person, with its caps applied.
        // A person reached through an admitted foreign client is capped the same way.
        if (principal != null && principal.IsCappedPrincipal() && entry.IsRolelessTier && !entry.ApplicationAllowed)
            return CatalogDecisionResult.Deny(userIdentifier, "Application", "ApplicationPrincipalNotAllowed");

        switch (entry.Policy)
        {
            case EndpointPolicy.PublicAnonymous:
            case EndpointPolicy.DeviceOrBootstrapAuth:
                // These are always allowed at the middleware level
                // (device auth is enforced in functions via ValidateSecurityAsync)
                return CatalogDecisionResult.Allow(userIdentifier, "N/A", "PolicyDoesNotRequireJWT");

            case EndpointPolicy.AuthenticatedUser:
                if (principal != null)
                    return CatalogDecisionResult.Allow(userIdentifier, "Authenticated", "ValidJWT");
                return CatalogDecisionResult.Deny(userIdentifier, "N/A", "NoJWT");

            case EndpointPolicy.AuthenticatedUserWithRole:
                return await EvaluateAuthenticatedUserWithRoleAsync(tenantId, upn, principal, roles, userIdentifier);

            case EndpointPolicy.MemberRead:
                return await EvaluateMemberReadAsync(tenantId, upn, roles, userIdentifier);

            case EndpointPolicy.TenantAdminOrGlobalReader:
                return await EvaluateTenantAdminOrGlobalReaderAsync(tenantId, upn, roles, userIdentifier);

            case EndpointPolicy.TenantAdminOrOperator:
                return await EvaluateTenantAdminOrOperatorAsync(tenantId, upn, roles, userIdentifier);

            case EndpointPolicy.TenantAdminOrGA:
                return await EvaluateTenantAdminOrGAAsync(tenantId, upn, roles, userIdentifier);

            case EndpointPolicy.BootstrapManagerOrGA:
                return await EvaluateBootstrapManagerOrGAAsync(tenantId, upn, roles, userIdentifier);

            case EndpointPolicy.GlobalReadOrAdmin:
                return await EvaluateGlobalReadOrAdminAsync(upn, roles, userIdentifier);

            case EndpointPolicy.GlobalReadOrDelegatedSubset:
                return await EvaluateGlobalReadOrDelegatedSubsetAsync(upn, roles, userIdentifier);

            case EndpointPolicy.GlobalAdminOnly:
                return await EvaluateGlobalAdminOnlyAsync(upn, roles, userIdentifier);

            default:
                return CatalogDecisionResult.Deny(userIdentifier, "N/A", $"UnknownPolicy:{entry.Policy}");
        }
    }

    /// <summary>
    /// Allows ANY authenticated caller (valid JWT) but still resolves their Global-Admin status and
    /// effective tenant role so the downstream function can make fine-grained, per-resource decisions
    /// (the resolved values flow onto RequestContext.IsGlobalAdmin/IsTenantAdmin/UserRole). A caller
    /// with no special role is admitted as "Authenticated" (role flags stay false) — non-member end
    /// users are intentionally allowed here; the function gates the privileged resources.
    /// </summary>
    private static async Task<CatalogDecisionResult> EvaluateAuthenticatedUserWithRoleAsync(
        string? tenantId, string? upn, ClaimsPrincipal? principal, CallerRoles roles, string userIdentifier)
    {
        if (principal == null)
            return CatalogDecisionResult.Deny(userIdentifier, "N/A", "NoJWT");

        // A platform role (GlobalAdmin or read-only GlobalReader) is surfaced as the primary role so
        // per-resource gates inside the function can tell GA from Reader (e.g. cross-tenant SignalR
        // group joins). ADDITIVE: we ALSO resolve the caller's own-tenant role and carry it separately,
        // so a user who is both GlobalReader and TenantAdmin still has IsTenantAdmin=true in the context
        // (admin notification group, admin-audience notifications).
        if (!string.IsNullOrEmpty(upn))
        {
            var globalRole = await roles.GlobalRoleAsync();
            if (globalRole != null)
                return await AllowPlatformRoleAsync(tenantId, upn, roles, userIdentifier, globalRole, "ValidJWT+GlobalScope");
        }

        // Resolve the effective tenant role (may be null for non-members). A resolved role is
        // surfaced so the function can distinguish members from roleless end users; either way
        // the request is allowed at the middleware tier.
        if (!string.IsNullOrEmpty(tenantId) && !string.IsNullOrEmpty(upn))
        {
            var role = await roles.TenantRoleAsync(tenantId, upn);
            if (role?.Role != null)
                return CatalogDecisionResult.Allow(userIdentifier, role.Role, "ValidJWT+Member", role.Role);
        }

        // Authenticated but not a member and not a GA — still allowed (the function decides which
        // groups, if any, this caller may join).
        return CatalogDecisionResult.Allow(userIdentifier, "Authenticated", "ValidJWT");
    }

    private static async Task<CatalogDecisionResult> EvaluateMemberReadAsync(
        string? tenantId, string? upn, CallerRoles roles, string userIdentifier)
    {
        if (string.IsNullOrEmpty(tenantId) || string.IsNullOrEmpty(upn))
            return CatalogDecisionResult.Deny(userIdentifier, "N/A", "MissingClaims");

        // Any platform role (GlobalAdmin or read-only GlobalReader) satisfies a member-read. ADDITIVE:
        // also resolve the own-tenant role and carry it separately so IsTenantAdmin stays correct for a
        // GlobalReader who is also their tenant's admin (drives admin-audience on /api/notifications).
        var globalRole = await roles.GlobalRoleAsync();
        if (globalRole != null)
            return await AllowPlatformRoleAsync(tenantId, upn, roles, userIdentifier, globalRole, "GlobalScopeBypass");

        var role = await roles.TenantRoleAsync(tenantId, upn);
        if (role == null)
            return CatalogDecisionResult.Deny(userIdentifier, "NonMember", "NotInTenant");

        // MemberRead allows Admin, Operator, AND Viewer
        return CatalogDecisionResult.Allow(userIdentifier, role.Role, "TenantMember", role.Role);
    }

    /// <summary>
    /// Admin-tier tenant READ: own-tenant Admin, OR any platform role (GlobalAdmin / GlobalReader).
    /// Used on GET routes that expose admin-tier tenant data (e.g. config) so the read-only GlobalReader
    /// gains visibility without write power, while tenant Operators/Viewers remain excluded. ADDITIVE:
    /// when admitted via the platform-role branch the caller's own-tenant role is ALSO resolved and
    /// carried, so a GlobalReader who is also their tenant's Admin keeps IsTenantAdmin=true (config GET
    /// then serves them the FULL config for their own tenant, redacting only the read-only-reader view).
    /// </summary>
    private static async Task<CatalogDecisionResult> EvaluateTenantAdminOrGlobalReaderAsync(
        string? tenantId, string? upn, CallerRoles roles, string userIdentifier)
    {
        if (string.IsNullOrEmpty(tenantId) || string.IsNullOrEmpty(upn))
            return CatalogDecisionResult.Deny(userIdentifier, "N/A", "MissingClaims");

        var globalRole = await roles.GlobalRoleAsync();
        if (globalRole != null)
            return await AllowPlatformRoleAsync(tenantId, upn, roles, userIdentifier, globalRole, "GlobalScopeBypass");

        var role = await roles.TenantRoleAsync(tenantId, upn);
        if (role?.Role == Constants.TenantRoles.Admin)
            return CatalogDecisionResult.Allow(userIdentifier, Constants.TenantRoles.Admin, "TenantAdmin", Constants.TenantRoles.Admin);

        return CatalogDecisionResult.Deny(userIdentifier, role?.Role ?? "NonMember", "NotAdminOrGlobalScope");
    }

    private static Task<CatalogDecisionResult> EvaluateTenantAdminOrGAAsync(
        string? tenantId, string? upn, CallerRoles roles, string userIdentifier)
        => EvaluateGlobalAdminOrMemberAsync(tenantId, upn, roles, userIdentifier, role =>
            role?.Role == Constants.TenantRoles.Admin
                ? CatalogDecisionResult.Allow(userIdentifier, Constants.TenantRoles.Admin, "TenantAdmin")
                : CatalogDecisionResult.Deny(userIdentifier, role?.Role ?? "NonMember", "NotAdminOrGA"));

    /// <summary>
    /// Operational write tier: own-tenant Admin or Operator (no Viewer), or Global Admin.
    /// The admitted member's role flows onto RequestContext.UserRole so a function that
    /// serves multiple operation kinds can re-gate the admin-only ones on IsTenantAdmin.
    /// The read-only Global Reader is deliberately NOT admitted — this is a write tier.
    /// </summary>
    private static Task<CatalogDecisionResult> EvaluateTenantAdminOrOperatorAsync(
        string? tenantId, string? upn, CallerRoles roles, string userIdentifier)
        => EvaluateGlobalAdminOrMemberAsync(tenantId, upn, roles, userIdentifier, role =>
            role?.Role == Constants.TenantRoles.Admin || role?.Role == Constants.TenantRoles.Operator
                ? CatalogDecisionResult.Allow(userIdentifier, role.Role, "TenantAdminOrOperator")
                : CatalogDecisionResult.Deny(userIdentifier, role?.Role ?? "NonMember", "NotAdminOperatorOrGA"));

    private static Task<CatalogDecisionResult> EvaluateBootstrapManagerOrGAAsync(
        string? tenantId, string? upn, CallerRoles roles, string userIdentifier)
        => EvaluateGlobalAdminOrMemberAsync(tenantId, upn, roles, userIdentifier, role =>
        {
            var canManageBootstrap = role != null &&
                (role.Role == Constants.TenantRoles.Admin ||
                 (role.Role == Constants.TenantRoles.Operator && role.CanManageBootstrapTokens));

            return canManageBootstrap
                ? CatalogDecisionResult.Allow(userIdentifier, "BootstrapManager", "CanManageBootstrap")
                : CatalogDecisionResult.Deny(userIdentifier, role?.Role ?? "NonMember", "NoBootstrapPermission");
        });

    /// <summary>
    /// The head of every tier that admits a Global Admin or an own-tenant member, and no Global Reader: a
    /// request without tenant or UPN is denied, a Global Admin is admitted, and only then the tier's member
    /// rule decides on the caller's own-tenant role (null for a non-member).
    /// </summary>
    private static async Task<CatalogDecisionResult> EvaluateGlobalAdminOrMemberAsync(
        string? tenantId, string? upn, CallerRoles roles, string userIdentifier,
        Func<MemberRoleInfo?, CatalogDecisionResult> memberRule)
    {
        if (string.IsNullOrEmpty(tenantId) || string.IsNullOrEmpty(upn))
            return CatalogDecisionResult.Deny(userIdentifier, "N/A", "MissingClaims");

        if (await roles.IsGlobalAdminAsync())
            return await AllowPlatformRoleAsync(
                tenantId, upn, roles, userIdentifier, Constants.GlobalRoles.GlobalAdmin, "GABypass");

        return memberRule(await roles.TenantRoleAsync(tenantId, upn));
    }

    /// <summary>
    /// Admits a caller through a platform role and carries their own-tenant role beside it. Every tier that
    /// decides inside a tenant admits its platform-role branch through here: RequestContext.IsTenantAdmin is the
    /// own-tenant role, independent of the platform role, and a tier that drops it makes a write route refuse
    /// what the read route of the same resource offered to the same caller.
    /// </summary>
    private static async Task<CatalogDecisionResult> AllowPlatformRoleAsync(
        string? tenantId, string? upn, CallerRoles roles, string userIdentifier, string platformRole, string reason)
    {
        var tenantRole = !string.IsNullOrEmpty(tenantId) && !string.IsNullOrEmpty(upn)
            ? (await roles.TenantRoleAsync(tenantId, upn))?.Role
            : null;
        return CatalogDecisionResult.Allow(userIdentifier, platformRole, reason, tenantRole);
    }

    /// <summary>
    /// The role lookups a policy decision reads. An ordinary request resolves them from the platform, member
    /// and delegation tables; a view-as request answers "no platform role, no delegated scope, member role R
    /// of the viewed tenant". The evaluators take their roles only from here, so one rule set decides both.
    /// </summary>
    private sealed class CallerRoles
    {
        private readonly PolicyEnforcementMiddleware? _owner;
        private readonly ClaimsPrincipal? _principal;
        private readonly MemberRoleInfo? _emulated;

        private CallerRoles(PolicyEnforcementMiddleware? owner, ClaimsPrincipal? principal, MemberRoleInfo? emulated)
        {
            _owner = owner;
            _principal = principal;
            _emulated = emulated;
        }

        public static CallerRoles Real(PolicyEnforcementMiddleware owner, ClaimsPrincipal? principal)
            => new(owner, principal, null);

        /// <summary>A member with this tenant role and nothing else — no bootstrap-token right, no platform role.</summary>
        public static CallerRoles Emulated(string tenantRole)
            => new(null, null, new MemberRoleInfo { Role = tenantRole, CanManageBootstrapTokens = false });

        public Task<string?> GlobalRoleAsync()
            => _emulated != null
                ? Task.FromResult<string?>(null)
                : _owner!._globalAdminService.GetGlobalRoleAsync(AdminIdentity.FromPrincipal(_principal));

        public Task<bool> IsGlobalAdminAsync()
            => _emulated != null
                ? Task.FromResult(false)
                : _owner!._globalAdminService.IsGlobalAdminAsync(AdminIdentity.FromPrincipal(_principal));

        /// <summary>
        /// Effective tenant member role (table first, Entra app-role claim as the gated fallback) — see
        /// <see cref="TenantMemberRoleResolver"/>, which the MCP access check shares so "member" means the same
        /// thing on every path.
        /// </summary>
        public async Task<MemberRoleInfo?> TenantRoleAsync(string tenantId, string upn)
            => _emulated ?? (await _owner!._memberRoleResolver.ResolveAsync(
                tenantId, upn, _principal?.GetAppRoles(), _principal?.IsClientCapped() ?? false,
                AdminIdentity.FromPrincipal(_principal))).Role;

        /// <summary>Full identity (upn + tid + oid): the scope resolves only for the bound identity.</summary>
        public Task<DelegatedScope> DelegatedScopeAsync()
            => _emulated != null
                ? Task.FromResult(DelegatedScope.Empty)
                : _owner!._delegatedAdminService.GetScopeAsync(AdminIdentity.FromPrincipal(_principal));
    }

    /// <summary>
    /// Platform-wide cross-tenant READ: admits GlobalAdmin and the read-only GlobalReader. The
    /// resolved role string flows onto RequestContext so the function still distinguishes GA from
    /// Reader (e.g. for any in-function write gate).
    /// </summary>
    private static async Task<CatalogDecisionResult> EvaluateGlobalReadOrAdminAsync(
        string? upn, CallerRoles roles, string userIdentifier)
    {
        if (string.IsNullOrEmpty(upn))
            return CatalogDecisionResult.Deny(userIdentifier, "N/A", "MissingClaims");

        var globalRole = await roles.GlobalRoleAsync();
        if (globalRole != null)
            return CatalogDecisionResult.Allow(userIdentifier, globalRole, "GlobalScope");

        return CatalogDecisionResult.Deny(userIdentifier, "NonGlobal", "NotGlobalScope");
    }

    /// <summary>
    /// Cross-tenant READ that is BOUNDABLE to a subset. A Global Admin / Global Reader is admitted unbounded
    /// (no AllowedTenantIds — the handler sees all tenants). A delegated ("MSP") admin with a non-empty scope
    /// is admitted too, but carries its managed tenant set on the result so the middleware can publish it as
    /// RequestContext.AllowedTenantIds; the HANDLER is then responsible for restricting the aggregate
    /// response to that set. A pure delegated reader of nothing, or any non-global non-delegated caller, is
    /// denied. Used by aggregate endpoints whose body can be filtered per tenant (e.g. config/all).
    /// </summary>
    private static async Task<CatalogDecisionResult> EvaluateGlobalReadOrDelegatedSubsetAsync(
        string? upn, CallerRoles roles, string userIdentifier)
    {
        if (string.IsNullOrEmpty(upn))
            return CatalogDecisionResult.Deny(userIdentifier, "N/A", "MissingClaims");

        var globalRole = await roles.GlobalRoleAsync();
        if (globalRole != null)
            return CatalogDecisionResult.Allow(userIdentifier, globalRole, "GlobalScope");

        // Full identity (upn + tid + oid): the scope resolves only for the bound identity, and the home
        // tenant (JWT tid) gates it — MSP seats require a Pro home tenant.
        var scope = await roles.DelegatedScopeAsync();
        if (!scope.IsEmpty)
            return CatalogDecisionResult.Allow(
                userIdentifier, Constants.DelegatedRoles.DelegatedReader, "DelegatedSubset",
                allowedTenantIds: scope.TenantIds);

        return CatalogDecisionResult.Deny(userIdentifier, "NonGlobal", "NotGlobalOrDelegated");
    }

    private static async Task<CatalogDecisionResult> EvaluateGlobalAdminOnlyAsync(
        string? upn, CallerRoles roles, string userIdentifier)
    {
        if (string.IsNullOrEmpty(upn))
            return CatalogDecisionResult.Deny(userIdentifier, "N/A", "MissingClaims");

        if (await roles.IsGlobalAdminAsync())
            return CatalogDecisionResult.Allow(userIdentifier, Constants.GlobalRoles.GlobalAdmin, "IsGA");

        return CatalogDecisionResult.Deny(userIdentifier, "NonGA", "NotGlobalAdmin");
    }

    /// <summary>
    /// Outcome of <see cref="DecideAsync"/>: either an allow carrying the resolved
    /// <see cref="RequestContext"/>, or a deny carrying the HTTP status + error payload that
    /// <see cref="Invoke"/> writes. Internal so the middleware decision is unit-testable.
    /// </summary>
    internal sealed class PolicyResult
    {
        public bool Allowed { get; private init; }
        public RequestContext? Context { get; private init; }
        public int StatusCode { get; private init; }
        public string? ErrorCode { get; private init; }
        public string? ErrorMessage { get; private init; }
        public string UserIdentifier { get; private init; } = "anonymous";
        public string UserRole { get; private init; } = "N/A";
        public string LogReason { get; private init; } = "";
        /// <summary>
        /// Policy tier of the denied catalog entry; null when the route is unregistered (fail-closed deny).
        /// Lets <see cref="Invoke"/> single out GlobalAdminOnly denials for the assume-breach report.
        /// </summary>
        public EndpointPolicy? Policy { get; private init; }

        public static PolicyResult Allow(RequestContext context, string user, string role)
            => new() { Allowed = true, Context = context, UserIdentifier = user, UserRole = role, LogReason = "Allow" };

        public static PolicyResult Deny(int statusCode, string errorCode, string errorMessage,
            string user, string role, string logReason, EndpointPolicy? policy = null)
            => new()
            {
                Allowed = false,
                StatusCode = statusCode,
                ErrorCode = errorCode,
                ErrorMessage = errorMessage,
                UserIdentifier = user,
                UserRole = role,
                LogReason = logReason,
                Policy = policy,
            };
    }

    /// <summary>
    /// Result of evaluating a catalog policy against the current request context.
    /// </summary>
    private sealed class CatalogDecisionResult
    {
        public bool IsAllowed { get; private init; }
        public string UserIdentifier { get; private init; } = "anonymous";
        public string UserRole { get; private init; } = "N/A";
        public string Reason { get; private init; } = "";

        /// <summary>
        /// The caller's independently-resolved tenant role ("Admin"/"Operator"/"Viewer"), when known.
        /// Carried SEPARATELY from <see cref="UserRole"/> so additive semantics survive: a caller admitted
        /// via a platform-role branch (e.g. GlobalReader) still surfaces their own-tenant role here, so
        /// RequestContext.IsTenantAdmin is correct for a user who is both GlobalReader and TenantAdmin.
        /// Null when not resolved (the allow-path then falls back to <see cref="UserRole"/>).
        /// </summary>
        public string? TenantRole { get; private init; }

        /// <summary>
        /// For the GlobalReadOrDelegatedSubset tier: a delegated caller's managed tenant set, which the
        /// middleware publishes as RequestContext.AllowedTenantIds so the handler can bound its aggregate
        /// response. Null for unbounded (Global Admin / Reader) admits and all other tiers.
        /// </summary>
        public IReadOnlyCollection<string>? AllowedTenantIds { get; private init; }

        public static CatalogDecisionResult Allow(string user, string role, string reason, string? tenantRole = null,
            IReadOnlyCollection<string>? allowedTenantIds = null)
            => new() { IsAllowed = true, UserIdentifier = user, UserRole = role, Reason = reason, TenantRole = tenantRole, AllowedTenantIds = allowedTenantIds };

        public static CatalogDecisionResult Deny(string user, string role, string reason)
            => new() { IsAllowed = false, UserIdentifier = user, UserRole = role, Reason = reason };
    }
}
