using System.Text.RegularExpressions;

namespace AutopilotMonitor.Functions.Security;

/// <summary>
/// Tenant scoping mode for endpoint access control.
/// Determines how the middleware enforces tenant isolation.
/// </summary>
public enum TenantScoping
{
    /// <summary>No tenant scoping needed (public, device-auth, global-admin-only routes).</summary>
    None,

    /// <summary>TenantId comes from JWT tid claim (inherently safe, no middleware check needed).</summary>
    Jwt,

    /// <summary>TenantId comes from {tenantId} route parameter. Middleware enforces cross-tenant check.</summary>
    RouteParam,

    /// <summary>
    /// TenantId comes from ?tenantId= query parameter (optional, falls back to JWT tenant). Middleware enforces cross-tenant check.
    /// On a delegated read tier (GlobalReadOrAdmin included) this also admits a delegated (MSP) reader of the named tenant —
    /// a platform route whose ?tenantId= is only a handler-side filter stays <see cref="None"/>.
    /// </summary>
    QueryParam,
}

/// <summary>
/// Authorization policy tiers for endpoint access control.
/// Ordered from least restrictive to most restrictive.
/// </summary>
public enum EndpointPolicy
{
    /// <summary>No authentication required. Fully public.</summary>
    PublicAnonymous,

    /// <summary>Device certificate or bootstrap token auth. No JWT.</summary>
    DeviceOrBootstrapAuth,

    /// <summary>Valid JWT token required. Any authenticated user.</summary>
    AuthenticatedUser,

    /// <summary>
    /// Valid JWT required (admits ANY authenticated user, including non-members), but the
    /// middleware still resolves the caller's Global-Admin status and effective tenant role and
    /// publishes them on <see cref="Helpers.RequestContext"/>. Use for endpoints that must admit
    /// non-member end users yet whose function performs fine-grained, per-resource authorization
    /// needing the role/GA flags — e.g. SignalR group join/leave: an end user may join their own
    /// tenant's progress/session groups, but global-admins / cross-tenant / notify-admin /
    /// notify-member groups are gated inside the function on the resolved role. Differs from
    /// <see cref="AuthenticatedUser"/>, which short-circuits and leaves
    /// IsGlobalAdmin/IsTenantAdmin/UserRole unpopulated (always-false / empty).
    /// </summary>
    AuthenticatedUserWithRole,

    /// <summary>
    /// Tenant member with Admin, Operator, or Viewer role, OR any platform role (Global Admin /
    /// Global Reader). Tenant-scoped read access.
    /// </summary>
    MemberRead,

    /// <summary>
    /// Own-tenant Admin or Operator (no Viewer), OR Global Admin. Tenant-scoped OPERATIONAL write
    /// access: actions a troubleshooting operator may take on a session/device without holding
    /// config-level admin power. Routes on this tier whose function accepts multiple operation
    /// kinds MUST re-gate the admin-only kinds in the function on
    /// <c>RequestContext.IsTenantAdmin || IsGlobalAdmin</c> (see QueueSessionActionFunction).
    /// </summary>
    TenantAdminOrOperator,

    /// <summary>
    /// Own-tenant Admin, OR a platform role (Global Admin / Global Reader). Tenant-scoped admin-tier
    /// READ access (e.g. GET tenants/{tenantId}/graph-permissions/status). Like
    /// <see cref="TenantAdminOrGA"/> but additionally admits the read-only Global Reader — used on
    /// GET routes (and read-in-effect POSTs like rules/analyze/dryrun) so the reader gets
    /// visibility without write power, while tenant Operators/Viewers stay excluded. (GET config/{tenantId} moved OFF this tier to MemberRead:
    /// its handler redacts secrets for every non-admin caller, so member-tier read is safe there.)
    /// </summary>
    TenantAdminOrGlobalReader,

    /// <summary>Tenant Admin or Global Admin. Tenant-scoped write access.</summary>
    TenantAdminOrGA,

    /// <summary>Admin (always) or Operator with CanManageBootstrapTokens permission, or Global Admin.</summary>
    BootstrapManagerOrGA,

    /// <summary>
    /// Global Admin OR Global Reader. Platform-wide cross-tenant READ access (sessions, metrics, audit,
    /// config read, reports, …). The read-only counterpart to <see cref="GlobalAdminOnly"/>: every
    /// mutating/destructive global route stays GlobalAdminOnly. NOTE: raw table/log access
    /// (global/raw/tables, global/raw/logs) is deliberately NOT on this tier — it stays GlobalAdminOnly
    /// because it can dump secret-bearing tables, which would bypass the GlobalReader config redaction.
    /// </summary>
    GlobalReadOrAdmin,

    /// <summary>
    /// Cross-tenant READ that can be BOUNDED to a tenant subset. Global Admin / Global Reader see ALL
    /// tenants (unbounded). A delegated ("MSP") admin is also admitted, but the middleware populates
    /// <see cref="Helpers.RequestContext.AllowedTenantIds"/> with its managed subset and the HANDLER MUST
    /// restrict its output to that set (the middleware cannot filter an aggregate response body). Use only
    /// for aggregate endpoints whose response is filterable per-tenant — e.g. config/all (the tenant list).
    /// Aggregates that cannot be bounded stay GlobalReadOrAdmin + TenantScoping.None (delegated-unreachable).
    /// </summary>
    GlobalReadOrDelegatedSubset,

    /// <summary>Global Admin only. Platform-wide access (all writes + global settings).</summary>
    GlobalAdminOnly,
}

/// <summary>
/// Whether a route may run while a Global Admin views a tenant as its member (read-only "view as").
/// </summary>
public enum ViewAsAccess
{
    /// <summary>Reads only (or writes nothing but the caller's own per-user marker); runs in view-as mode.</summary>
    Read,

    /// <summary>Changes state or starts an action; refused in view-as mode with ViewAsReadOnly.</summary>
    Write,
}

/// <summary>
/// A single entry in the endpoint access policy catalog.
/// </summary>
public sealed class EndpointPolicyEntry
{
    public string HttpMethod { get; }
    public string RouteTemplate { get; }
    public EndpointPolicy Policy { get; }
    public TenantScoping TenantScoping { get; }

    /// <summary>
    /// When true, a delegated ("MSP") admin is NEVER admitted to this route, even though its policy is a
    /// delegated read tier (GlobalReadOrAdmin) on a scoped (RouteParam/QueryParam) route. Use for
    /// platform-OPERATIONAL global reads — offboarding/deletion cleanup, ops-class data — that must stay
    /// Global Admin + read-only Global Reader only. This is the equivalent of <see cref="TenantScoping.None"/>
    /// for routes whose <c>{tenantId}</c> template FORCES RouteParam (the {tenantId}-convention test forbids
    /// None there, so None alone cannot exclude delegated). Only ever RESTRICTS — it can never grant access.
    /// </summary>
    public bool ExcludeDelegated { get; }

    /// <summary>
    /// When true, an application principal (app-only token, <c>app:&lt;client-id&gt;</c> key) is admitted to
    /// an <see cref="EndpointPolicy.AuthenticatedUser"/> / <see cref="EndpointPolicy.AuthenticatedUserWithRole"/>
    /// route. Those two tiers mean "some person in some tenant" (Progress Portal, feedback, SignalR
    /// negotiate) and admit a valid token without any role, so a service reaching them would bypass every
    /// membership gate; applications are therefore denied there unless the entry opts in — today only the
    /// MCP front door (<c>GET auth/mcp</c>), which does its own membership check. Role-gated tiers need no
    /// flag: an application passes them only through its (Viewer-capped) membership or delegated scope.
    /// </summary>
    public bool ApplicationAllowed { get; }

    /// <summary>
    /// When true, the tenant suspension gate lets the caller through while the ONLY reason the tenant
    /// is suspended is the offboarding tombstone (<c>Disabled=true</c> with the offboarding reason,
    /// <see cref="Functions.Admin.TenantOffboardFunction.IsOffboardingTombstone"/>). An operator
    /// suspension (any other reason, or a DisabledUntil window) still denies. Exists for the one route
    /// a departing admin must reach AFTER their tenant has been tombstoned: the farewell feedback
    /// (<c>POST tenants/{tenantId}/offboard/feedback</c>), which the offboard endpoint tombstones
    /// before it even answers 202. Never grants anything else — policy tier, cross-tenant check and
    /// the function's own active-marker check stay in force.
    /// </summary>
    public bool AllowedDuringOffboarding { get; }

    /// <summary>
    /// True for the one route every app of the backend answers, whatever its role: the health probe
    /// that a deploy and the availability checks call on each app. The app for devices
    /// (<see cref="Helpers.BackendRole.Device"/>) refuses every other route that no TLS client
    /// certificate authenticates.
    /// </summary>
    public bool ServedByEveryApp { get; }

    /// <summary>
    /// Read or write for view-as mode. Defaults from the method — GET reads, everything else writes, so an
    /// unclassified route fails closed. Overridden only with a reason (pinned by ViewAsAccessCatalogTests):
    /// a POST that reads, or a GET that starts an action.
    /// </summary>
    public ViewAsAccess ViewAsAccess { get; }

    // Pre-compiled regex for matching actual request paths against the route template
    internal Regex RouteRegex { get; }

    public EndpointPolicyEntry(string httpMethod, string routeTemplate, EndpointPolicy policy,
        TenantScoping tenantScoping = TenantScoping.None, bool excludeDelegated = false, bool applicationAllowed = false,
        bool allowedDuringOffboarding = false, ViewAsAccess? viewAsAccess = null, bool servedByEveryApp = false)
    {
        HttpMethod = httpMethod.ToUpperInvariant();
        RouteTemplate = routeTemplate;
        Policy = policy;
        TenantScoping = tenantScoping;
        ExcludeDelegated = excludeDelegated;
        ApplicationAllowed = applicationAllowed;
        AllowedDuringOffboarding = allowedDuringOffboarding;
        ServedByEveryApp = servedByEveryApp;
        ViewAsAccess = viewAsAccess ?? (HttpMethod == "GET" ? ViewAsAccess.Read : ViewAsAccess.Write);
        RouteRegex = BuildRouteRegex(routeTemplate);
    }

    /// <summary>True when this entry's tier admits any valid token regardless of role.</summary>
    public bool IsRolelessTier => Policy is EndpointPolicy.AuthenticatedUser or EndpointPolicy.AuthenticatedUserWithRole;

    /// <summary><see cref="SecurityValidator.BootstrapRoutePrefix"/> as a route template prefix (<c>bootstrap/</c>).</summary>
    private static readonly string BootstrapTemplatePrefix = SecurityValidator.BootstrapRoutePrefix["/api/".Length..];

    /// <summary>
    /// True for a device route that a TLS client certificate authenticates: the
    /// <see cref="EndpointPolicy.DeviceOrBootstrapAuth"/> tier outside <c>bootstrap/</c>, where the
    /// bootstrap token is the only credential. An app whose platform verifies no client certificate
    /// (<see cref="Helpers.BackendRole.Portal"/>) refuses these routes: there the certificate would be
    /// header bytes anyone can copy.
    /// </summary>
    public bool AuthenticatesByClientCertificate
        => Policy == EndpointPolicy.DeviceOrBootstrapAuth
            && !RouteTemplate.StartsWith(BootstrapTemplatePrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Converts a route template like "sessions/{sessionId}/events" into a regex
    /// that matches actual paths like "sessions/abc-123/events".
    /// Uses a named capture group for {tenantId} so the middleware can extract it.
    /// </summary>
    private static Regex BuildRouteRegex(string routeTemplate)
    {
        // Escape regex special chars, then replace {param} placeholders
        // {tenantId} gets a named capture group; all others get a generic [^/]+
        var escaped = Regex.Escape(routeTemplate);
        var pattern = Regex.Replace(escaped, @"\\\{([^}]+)}", m =>
            m.Groups[1].Value == "tenantId" ? "(?<tenantId>[^/]+)" : "[^/]+");
        return new Regex($"^{pattern}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    }
}

/// <summary>
/// Single source of truth for endpoint authorization policies.
/// Every HTTP route must be registered here. Unregistered routes fail closed.
/// </summary>
public static class EndpointAccessPolicyCatalog
{
    private static readonly EndpointPolicyEntry[] _entries =
    {
        // ── PublicAnonymous ─────────────────────────────────────────────
        new("GET",    "health",                    EndpointPolicy.PublicAnonymous, servedByEveryApp: true),
        new("GET",    "stats/platform",            EndpointPolicy.PublicAnonymous),
        new("GET",    "bootstrap/validate/{code}", EndpointPolicy.PublicAnonymous),
        // OOBE bootstrap script (irm go.autopilotmonitor.com/{code} | iex — Front Door
        // rewrites onto this route). Always-200 text/plain; self-rate-limited per IP.
        new("GET",    "bootstrap/go/{code}",       EndpointPolicy.PublicAnonymous),
        new("POST",   "agent/distress",             EndpointPolicy.PublicAnonymous),
        // Ticket-gated diagnostics download (MCP/AI clients with no JWT). The HMAC-signed
        // ticket is the sole authority — authz happened at mint time (diagnostics/download-ticket,
        // MemberRead). See DiagnosticsTicketDownloadFunction.
        new("GET",    "diagnostics/download",       EndpointPolicy.PublicAnonymous),
        // Ticket-gated session-report download (MCP/AI clients with no JWT) — same model, its
        // own ticket purpose; minted at global/session-reports/download-ticket (GlobalReadOrAdmin).
        new("GET",    "global/session-reports/download", EndpointPolicy.PublicAnonymous),
        // Ticket-gated session export (operator scripts with no JWT): own ticket purpose; minted at
        // global/sessions/{sessionId}/export-ticket (GlobalAdminOnly, caller's own tenant only).
        new("GET",    "global/session-exports/download", EndpointPolicy.PublicAnonymous),
        // Azure Monitor action-group webhook (Common Alert Schema → ops event). Action groups
        // cannot send custom headers, so the shared secret travels as ?secret= and is compared
        // in constant time against the OpsAlertWebhookSecret app setting (fail-closed while
        // unset). See AzureMonitorAlertWebhookFunction.
        new("POST",   "ops/alert-webhook",          EndpointPolicy.PublicAnonymous),
        // Web Push receiver (the phone never signs in — plan push-relay K8–K11). begin/pair are
        // gated by the one-shot pairing code (hashed, ≥50 bits, 10 min, five-failure burn) plus a
        // per-IP throttle; the device routes by the device token in X-Push-Device-Token, which
        // authorizes nothing beyond the device's own registration. See PushReceiverFunctions.
        new("POST",   "push/pair/begin",            EndpointPolicy.PublicAnonymous),
        new("POST",   "push/pair",                  EndpointPolicy.PublicAnonymous),
        new("GET",    "push/device",                EndpointPolicy.PublicAnonymous),
        new("PUT",    "push/device",                EndpointPolicy.PublicAnonymous),
        new("DELETE", "push/device",                EndpointPolicy.PublicAnonymous),
        // E-mail updates, the links in the mails (plan email-updates-subscription): the 128-bit
        // confirmation code (JSON body) or unsubscribe token (?t=, also the RFC 8058 one-click POST
        // of mail clients) is the only authority; one identical 404 for every unusable link plus a
        // per-IP throttle. POST only: link scanners fetch mail links with GET.
        new("POST",   "notifications/email-updates/confirm",     EndpointPolicy.PublicAnonymous),
        new("POST",   "notifications/email-updates/unsubscribe", EndpointPolicy.PublicAnonymous),

        // ── DeviceOrBootstrapAuth ───────────────────────────────────────
        new("POST",   "agent/register-session",    EndpointPolicy.DeviceOrBootstrapAuth),
        new("POST",   "agent/telemetry",           EndpointPolicy.DeviceOrBootstrapAuth),
        new("GET",    "agent/config",              EndpointPolicy.DeviceOrBootstrapAuth),
        new("POST",   "agent/upload-url",          EndpointPolicy.DeviceOrBootstrapAuth),
        new("POST",   "agent/error",               EndpointPolicy.DeviceOrBootstrapAuth),
        new("POST",   "bootstrap/register-session", EndpointPolicy.DeviceOrBootstrapAuth),
        new("GET",    "bootstrap/config",          EndpointPolicy.DeviceOrBootstrapAuth),
        new("POST",   "bootstrap/error",           EndpointPolicy.DeviceOrBootstrapAuth),
        new("POST",   "bootstrap/telemetry",       EndpointPolicy.DeviceOrBootstrapAuth),
        new("POST",   "bootstrap/upload-url",      EndpointPolicy.DeviceOrBootstrapAuth),

        // ── AuthenticatedUser ───────────────────────────────────────────
        new("GET",    "auth/me",                   EndpointPolicy.AuthenticatedUser),
        // The caller's own per-user marker under the JWT tenant — also in view-as mode, where What's new opens with it.
        new("PUT",    "auth/me/whats-new-seen",    EndpointPolicy.AuthenticatedUser, viewAsAccess: ViewAsAccess.Read),
        // Terms + DPA acceptance: writes only the caller's own home tenant row (token tid), and only
        // while that row asks for it — the portal dialog of a tenant onboarded without the signup tick.
        new("POST",   "auth/dpa-acceptance",       EndpointPolicy.AuthenticatedUser),
        new("GET",    "auth/is-global-admin",      EndpointPolicy.AuthenticatedUser),
        new("POST",   "realtime/negotiate",        EndpointPolicy.AuthenticatedUser, viewAsAccess: ViewAsAccess.Read),
        // Group join/leave is AuthenticatedUserWithRole — NOT MemberRead — on purpose. The real,
        // per-group authorization lives inside SignalRAddToGroup/RemoveFromGroupFunction: it
        // requires the requested group's tenant to match the caller's JWT tenant (platform-scope
        // callers — GA or read-only Global Reader — excepted), gates the global-admins read-broadcast
        // group on HasGlobalScope (GA ∪ GlobalReader), the admin-tier notification group on
        // IsTenantAdmin (or GA), the member-tier notification group on tenant membership (or scope),
        // and the plain tenant-{tid} broadcast group on tenant membership (or scope) — roleless
        // Progress-Portal users may only join a session-{tid}-{sid} group, and only by presenting
        // that device's serial number (SerialKnowledgeProof — same model as the progress REST routes).
        // The Progress Portal is an END-USER feature: employees tracking their own device are
        // authenticated (JWT tid = their tenant) but are typically NOT tenant members (no
        // TenantAdmins row, no Entra app-role). Gating join at MemberRead let them load the
        // initial status (progress/* is AuthenticatedUser) but silently 403'd their session-group
        // join, so they never received live eventStream pushes — the page looked frozen.
        // AuthenticatedUserWithRole (not plain AuthenticatedUser) is required so the middleware
        // still resolves IsGlobalAdmin/IsTenantAdmin/UserRole — the function's per-group gates
        // depend on those flags; plain AuthenticatedUser leaves them always-false and would break
        // GA/admin group joins. (Regression history: c4dabeee elevated these to MemberRead.)
        new("POST",   "realtime/groups/join",      EndpointPolicy.AuthenticatedUserWithRole, viewAsAccess: ViewAsAccess.Read),
        new("POST",   "realtime/groups/leave",     EndpointPolicy.AuthenticatedUserWithRole, viewAsAccess: ViewAsAccess.Read),
        // Progress Portal authorization model: serial-number knowledge proof, enforced in-function.
        // There is deliberately NO tenant-wide session list at this tier — the lookup resolves at
        // most ONE session server-side (roleless callers: exact serial/device-name match; members/GA
        // keep substring search, which is why lookup is AuthenticatedUserWithRole — the function
        // needs the resolved role flags). The events route re-checks the serial on every read
        // (SerialKnowledgeProof) so a leaked sessionId is not an eternal bearer capability. Do NOT
        // raise these to MemberRead — the portal's audience is roleless end users (see class doc on
        // ProgressPortalFunction; regression history c4dabeee).
        new("GET",    "progress/sessions/lookup",  EndpointPolicy.AuthenticatedUserWithRole, TenantScoping.QueryParam),
        new("GET",    "progress/sessions/{sessionId}/events", EndpointPolicy.AuthenticatedUser, TenantScoping.QueryParam),
        // The caller's own (JWT) tenant only, and no session data: a "looks unused" flag plus the signup
        // date, so the portal can tell a member without a role whom to ask for access.
        new("GET",    "progress/tenant-status",    EndpointPolicy.AuthenticatedUser, TenantScoping.Jwt),
        // AuthenticatedUserWithRole (not plain AuthenticatedUser): the activating user is still
        // roleless during first-touch signup, so the tier must admit non-members — but the address is
        // tenant-shared state feeding the welcome/farewell mails, so the function re-gates on the
        // resolved role: roleless callers may only write while the tenant has no member yet, and never
        // as an external identity, which does not activate a tenant.
        new("PUT",    "preview/notification-email", EndpointPolicy.AuthenticatedUserWithRole),
        new("GET",    "feedback/status",           EndpointPolicy.AuthenticatedUser),
        new("GET",    "config/latest-versions",    EndpointPolicy.AuthenticatedUser),

        // ── MemberRead (Admin + Operator, later + Viewer) ───────────────
        // The rating bubble only ever asks members (feedback/status), and a rating raises an operator
        // alert — so, like feedback/general, the answer route admits members only.
        new("POST",   "feedback",                            EndpointPolicy.MemberRead),
        // Help-menu feedback: every member may write to the team, a roleless caller may not (the
        // in-app rating route above stays AuthenticatedUser). The function caps it per user and day.
        new("POST",   "feedback/general",                    EndpointPolicy.MemberRead),
        new("GET",    "raw/sessions",                        EndpointPolicy.MemberRead),
        new("GET",    "raw/events",                          EndpointPolicy.MemberRead),
        new("GET",    "search/quick",                   EndpointPolicy.MemberRead),
        new("GET",    "search/sessions",                EndpointPolicy.MemberRead),
        new("GET",    "search/sessions-by-event",       EndpointPolicy.MemberRead),
        new("GET",    "search/sessions-by-cve",         EndpointPolicy.MemberRead),
        new("GET",    "metrics/summary",              EndpointPolicy.MemberRead),
        new("GET",    "sessions",                  EndpointPolicy.MemberRead),
        new("GET",    "stats/sessions",            EndpointPolicy.MemberRead),
        new("GET",    "sessions/{sessionId}",      EndpointPolicy.MemberRead, TenantScoping.QueryParam),
        new("GET",    "sessions/{sessionId}/events", EndpointPolicy.MemberRead, TenantScoping.QueryParam),
        new("GET",    "sessions/{sessionId}/analysis", EndpointPolicy.MemberRead, TenantScoping.QueryParam),
        // Member tier: annotation reads are safe for every tenant member because the handler
        // filters the platform-internal globaladmin lane for callers without global scope
        // (GetSessionAnnotationsFunction.FilterLanesForCaller; the tenant list excludes the
        // lane server-side in the OData query). The list route deliberately lives under the
        // /api/sessions client-cert exclusion prefix, three segments deep (a two-segment
        // literal would be eaten by the sessions/{sessionId} template).
        new("GET",    "sessions/{sessionId}/annotations", EndpointPolicy.MemberRead, TenantScoping.QueryParam),
        new("GET",    "sessions/annotations/list",        EndpointPolicy.MemberRead, TenantScoping.QueryParam),
        new("GET",    "sessions/{sessionId}/vulnerability-report", EndpointPolicy.MemberRead, TenantScoping.QueryParam),
        new("GET",    "sessions/{sessionId}/time-attribution", EndpointPolicy.MemberRead, TenantScoping.QueryParam),
        new("GET",    "sessions/{sessionId}/diagnosis", EndpointPolicy.MemberRead, TenantScoping.QueryParam),
        new("GET",    "metrics/app",               EndpointPolicy.MemberRead),
        new("GET",    "metrics/fleet-health",      EndpointPolicy.MemberRead),
        new("GET",    "metrics/time-attribution",  EndpointPolicy.MemberRead),
        // F2 device history: QueryParam scoping so the session-detail banner works cross-tenant
        // (GA/delegated drill-in) over the SAME route MCP uses — no global duplicate needed.
        new("GET",    "metrics/device-history",    EndpointPolicy.MemberRead, TenantScoping.QueryParam),
        new("GET",    "metrics/device-journeys",   EndpointPolicy.MemberRead),
        // Peer benchmark: QueryParam scoping so a Global Admin or a delegated (MSP) reader reads a tenant's
        // comparison over the route the portal and the MCP use; the function itself decides who sees it
        // (PeerBenchmarkVisibility, the same rule as the PeerBenchmarkVisible feature flag).
        new("GET",    "metrics/peer-benchmark",    EndpointPolicy.MemberRead, TenantScoping.QueryParam),
        // Free-text names (app names, serial numbers) are query values, never {placeholders}: the host decodes
        // %2F to a path separator before routing, and a placeholder matches no '/' (FreeTextNameQueryParamTests).
        new("GET",    "apps/list",                 EndpointPolicy.MemberRead),
        new("GET",    "apps/analytics",            EndpointPolicy.MemberRead),
        new("GET",    "apps/sessions",             EndpointPolicy.MemberRead),
        // The diagnosis page's fleet line: QueryParam scoping so it works in a cross-tenant view
        // (Global Admin, delegated drill-in) like metrics/device-history.
        new("GET",    "apps/fleet-context",        EndpointPolicy.MemberRead, TenantScoping.QueryParam),
        new("GET",    "metrics/usage",             EndpointPolicy.MemberRead),
        new("GET",    "metrics/sla",               EndpointPolicy.MemberRead),
        new("GET",    "metrics/rule-stats",        EndpointPolicy.MemberRead),
        // Fleet-context deep link (session-detail analysis cards → dashboard rule filter):
        // QueryParam scoping so the link works cross-tenant (GA/delegated drill-in) like
        // metrics/device-history — no global duplicate needed.
        new("GET",    "metrics/rule-hit-sessions", EndpointPolicy.MemberRead, TenantScoping.QueryParam),
        new("GET",    "metrics/vulnerability",     EndpointPolicy.MemberRead),
        new("GET",    "metrics/software-inventory", EndpointPolicy.MemberRead),
        new("GET",    "metrics/geographic",        EndpointPolicy.MemberRead),
        new("GET",    "metrics/mcp-usage/user/{userId}", EndpointPolicy.TenantAdminOrGlobalReader),
        // Organization usage by account, ALWAYS the caller's own JWT tenant (None): admin information (UPNs),
        // and a delegated caller must never enumerate a managed tenant's accounts through it.
        new("GET",    "metrics/mcp-usage/organization",  EndpointPolicy.TenantAdminOrGlobalReader),
        new("GET",    "metrics/geographic/sessions", EndpointPolicy.MemberRead),
        new("GET",    "metrics/ime-versions",      EndpointPolicy.MemberRead),
        new("GET",    "metrics/ime-pattern-health", EndpointPolicy.GlobalReadOrAdmin),
        new("GET",    "audit/logs",                EndpointPolicy.MemberRead),
        new("GET",    "audit/hardware-rejected", EndpointPolicy.MemberRead),
        new("GET",    "audit/device-not-registered", EndpointPolicy.MemberRead),
        new("GET",    "audit/tpm-pss-unsupported", EndpointPolicy.MemberRead),
        new("GET",    "audit/tls-inspection",      EndpointPolicy.MemberRead),
        new("GET",    "diagnostics/download-url",  EndpointPolicy.MemberRead, TenantScoping.QueryParam),
        new("POST",   "diagnostics/download-ticket", EndpointPolicy.MemberRead, TenantScoping.QueryParam, viewAsAccess: ViewAsAccess.Read),
        // Platform-defined diagnostics collection (built-in catalog + global paths): read-only,
        // no secrets, needed by every settings viewer — member tier, JWT-scoped (no tenant parameter).
        new("GET",    "diagnostics/paths",         EndpointPolicy.MemberRead, TenantScoping.Jwt),
        new("GET",    "rules/gather",              EndpointPolicy.MemberRead),
        new("GET",    "rules/analyze",             EndpointPolicy.MemberRead),
        new("GET",    "rules/ime-log-patterns",    EndpointPolicy.MemberRead),
        // POST by shape (draft rule in the body) but a pure READ in effect: evaluates the draft
        // against a session's events and persists NOTHING (DryRunAnalyzeRuleFunction). Admin-read
        // tier so the read-only Global Reader can help debug rules while tenant Operators/Viewers
        // stay excluded from the authoring surface.
        new("POST",   "rules/analyze/dryrun",      EndpointPolicy.TenantAdminOrGlobalReader, viewAsAccess: ViewAsAccess.Read),
        // Same shape: POST body in, pure compute out (regex vs pasted sample lines with the
        // agent's exact .NET matching semantics) — touches no tenant data at all.
        new("POST",   "rules/gather/test-pattern", EndpointPolicy.TenantAdminOrGlobalReader, viewAsAccess: ViewAsAccess.Read),
        // Member tier so Operators/Viewers can see their tenant's configuration read-only in the
        // Settings UI. Safe because the handler redacts by default: only a Global Admin or the
        // tenant's OWN admin gets the unredacted secrets — every other admitted caller (Operator,
        // Viewer, read-only Global Reader, delegated reader) receives RedactedCopyForReader()
        // (see GetTenantConfigurationFunction.CanViewSecrets). Writes go through the field PATCH
        // (TenantAdminOrGA, below); there is no full-model PUT (D-290).
        new("GET",    "config/{tenantId}",         EndpointPolicy.MemberRead, TenantScoping.RouteParam),
        new("GET",    "config/{tenantId}/feature-flags", EndpointPolicy.MemberRead, TenantScoping.RouteParam),

        // ── TenantAdminOrGA ─────────────────────────────────────────────
        new("POST",   "rules/gather",              EndpointPolicy.TenantAdminOrGA),
        new("PUT",    "rules/gather/{ruleId}",     EndpointPolicy.TenantAdminOrGA),
        new("DELETE", "rules/gather/{ruleId}",     EndpointPolicy.TenantAdminOrGA),
        new("POST",   "rules/analyze",             EndpointPolicy.TenantAdminOrGA),
        new("POST",   "rules/analyze/{ruleId}/create-from-template", EndpointPolicy.TenantAdminOrGA),
        new("PUT",    "rules/analyze/{ruleId}",    EndpointPolicy.TenantAdminOrGA),
        new("DELETE", "rules/analyze/{ruleId}",    EndpointPolicy.TenantAdminOrGA),
        new("POST",   "sessions/{sessionId}/mark-failed",     EndpointPolicy.TenantAdminOrGA, TenantScoping.QueryParam),
        new("POST",   "sessions/{sessionId}/mark-succeeded", EndpointPolicy.TenantAdminOrGA, TenantScoping.QueryParam),
        // Operator tier so troubleshooting staff can queue request_diagnostics ("Collect Logs" in
        // the portal); the function re-gates the admin-only action types (terminate_session,
        // rotate_config) on RequestContext.IsTenantAdmin || IsGlobalAdmin.
        new("POST",   "sessions/{sessionId}/actions",          EndpointPolicy.TenantAdminOrOperator, TenantScoping.QueryParam),
        // Operator tier so troubleshooting staff can write the operator annotation lane; the
        // function re-gates the per-lane matrix (tenantadmin lane → IsTenantAdmin, globaladmin
        // lane → IsGlobalAdmin) via UpsertSessionAnnotationFunction.IsLaneWritableByCaller.
        new("PUT",    "sessions/{sessionId}/annotations/{lane}", EndpointPolicy.TenantAdminOrOperator, TenantScoping.QueryParam),
        // Operator tier: reporting a session or submitting diagnostic files to the Autopilot Monitor
        // team is a troubleshooting action, not a config change — a support-driven Operator may use
        // both. Viewer and the read-only Global Reader stay excluded (the tier admits no Viewer/Reader).
        new("POST",   "sessions/{sessionId}/report",        EndpointPolicy.TenantAdminOrOperator),
        new("POST",   "diagnostics/files",                  EndpointPolicy.TenantAdminOrOperator),
        // Community rule submissions: the tenant admin submits references to own custom rules
        // (frozen server-side), lists and withdraws them for the JWT tenant only.
        new("POST",   "rules/submissions",                  EndpointPolicy.TenantAdminOrGA),
        new("GET",    "rules/submissions",                  EndpointPolicy.TenantAdminOrGA),
        new("DELETE", "rules/submissions/{submissionId}",   EndpointPolicy.TenantAdminOrGA),
        new("DELETE", "sessions/{sessionId}",      EndpointPolicy.TenantAdminOrGA, TenantScoping.QueryParam),
        new("GET",    "tenants/{tenantId}/admins",           EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam),
        new("POST",   "tenants/{tenantId}/admins",           EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam),
        new("DELETE", "tenants/{tenantId}/admins/{adminUpn}", EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam),
        // A tenant's MCP client registrations (the OAuth callback of Microsoft 365 Copilot or of a client of its own).
        new("GET",    "tenants/{tenantId}/mcp-client-registrations",                  EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam),
        new("POST",   "tenants/{tenantId}/mcp-client-registrations",                  EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam),
        new("DELETE", "tenants/{tenantId}/mcp-client-registrations/{registrationId}", EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam),
        new("PATCH",  "tenants/{tenantId}/admins/{adminUpn}/disable",     EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam),
        new("PATCH",  "tenants/{tenantId}/admins/{adminUpn}/enable",      EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam),
        new("PATCH",  "tenants/{tenantId}/admins/{adminUpn}/permissions", EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam),
        new("DELETE", "tenants/{tenantId}/offboard", EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam),
        // Farewell feedback is submitted AFTER the offboard endpoint has tombstoned the tenant (Disabled=true
        // before the 202), so the suspension gate must let the departing admin through — for this route only.
        new("POST",   "tenants/{tenantId}/offboard/feedback", EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam, allowedDuringOffboarding: true),
        // Starts the admin-consent flow (ops events with the caller's UPN): an action, although a GET.
        new("GET",    "config/{tenantId}/autopilot-device-validation/consent-url",     EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam, viewAsAccess: ViewAsAccess.Write),
        new("GET",    "config/{tenantId}/autopilot-device-validation/consent-status",  EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam),
        new("POST",   "config/{tenantId}/autopilot-device-validation/consent-failure", EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam),
        new("POST",   "config/{tenantId}/autopilot-device-validation/consent-success", EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam),
        new("GET",    "config/{tenantId}/autopilot-device-validation/access-check",    EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam),
        // Dual app-reg homing flip. Tenant-admin tier by design (self-service migration), but the
        // function re-gates: non-GA callers only flip TO primary, never force, only while the
        // SelfServiceAppHomingEnabled kill switch is on, and only after the live consent probe.
        new("POST",   "config/{tenantId}/app-homing",                                  EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam),
        new("POST",   "config/{tenantId}/test-notification",                           EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam),
        // Channel delivery status: same audience as the test button — whoever can fix the destination.
        new("GET",    "config/{tenantId}/notification-channel-health",                 EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam),

        // ── Graph add-on permissions ────────────────────────────────────────
        // Script display-name resolution is a *read* surface available to every tenant
        // member — Member-tier callers benefit from the resolved names in the session
        // timeline. The Admin UI controls (status + refresh) stay Admin/GA because they
        // expose ClientId and invalidate caches.
        // POST (not GET) so payloads with 100+ script refs comfortably fit in the request
        // body without hitting URL-length limits in browsers / Azure Functions front door.
        new("POST",   "tenants/{tenantId}/scripts/display-names",     EndpointPolicy.MemberRead, TenantScoping.RouteParam, viewAsAccess: ViewAsAccess.Read),
        new("GET",    "tenants/{tenantId}/graph-permissions/status",  EndpointPolicy.TenantAdminOrGlobalReader, TenantScoping.RouteParam),
        // Clears the in-memory Graph cache only — a re-read, nothing stored.
        new("POST",   "tenants/{tenantId}/graph-permissions/refresh", EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam, viewAsAccess: ViewAsAccess.Read),

        // ── BootstrapManagerOrGA ────────────────────────────────────────
        new("GET",    "bootstrap/sessions",        EndpointPolicy.BootstrapManagerOrGA, TenantScoping.QueryParam),
        new("POST",   "bootstrap/sessions",        EndpointPolicy.BootstrapManagerOrGA, TenantScoping.QueryParam),
        new("DELETE", "bootstrap/sessions/{code}", EndpointPolicy.BootstrapManagerOrGA, TenantScoping.QueryParam),

        // ── MCP Access Check (any authenticated user can check their own access) ──
        // The MCP front door: the only roleless-tier route an application principal may reach — the
        // handler resolves membership / delegation itself (McpUserService.IsAllowedAsync).
        new("GET",    "auth/mcp",                              EndpointPolicy.AuthenticatedUser, applicationAllowed: true),
        // The MCP server's OAuth proxy resolves a tenant-bound client id before any user token exists:
        // anonymous, per-IP rate-limited in the function, 404 while the operator switch is off.
        new("GET",    "auth/mcp/client-registrations/{registrationId}", EndpointPolicy.PublicAnonymous),

        // ── MCP Usage (self-service) ──────────────────────────────────
        new("GET",    "metrics/mcp-usage/me",                  EndpointPolicy.AuthenticatedUser),

        // ── GlobalReadOrAdmin + GlobalAdminOnly ─────────────────────────
        // Cross-tenant routes. Curated READS (GET) are GlobalReadOrAdmin so the read-only Global Reader
        // tier sees them; every mutating/destructive route stays GlobalAdminOnly. Exception in the OTHER
        // direction: the raw table/log endpoints (global/raw/tables[/{tableName}], global/raw/logs) are
        // reads but stay GlobalAdminOnly — they can dump secret-bearing tables and would bypass the
        // GlobalReader config-secret redaction.
        //
        // SECURITY — delegated ("MSP") accessibility (Phase 2a): a GlobalReadOrAdmin route carries
        // TenantScoping.QueryParam (or RouteParam) IFF its handler strictly restricts the response to the
        // single tenant named by ?tenantId= (or {tenantId}). That scoping is what lets a delegated admin
        // reach the route — bounded by the middleware to a tenant in its allowed set (single-tenant path
        // only; the no-tenantId AGGREGATE path stays GA/Reader-only). Routes that cannot restrict to one
        // tenant (they fan out over ALL tenants) MUST stay TenantScoping.None so delegated callers can
        // never reach them. Before adding QueryParam scoping to a global route, verify the handler honors
        // the filter — a wrong scoping here is a cross-tenant data leak.
        // Cascade-delete admin endpoints live under /api/global/* (not /api/admin/*) because the
        // latter prefix collides with the Azure Functions runtime's own admin routes, which are
        // mTLS-gated — browsers triggering preflight on /api/admin/* get TLS-renegotiation
        // failures instead of CORS responses. Keep all cross-tenant global-scope HTTP routes under
        // /api/global/.
        new("GET",    "global/sessions/{sessionId}/delete/preview",   EndpointPolicy.GlobalReadOrAdmin),
        new("POST",   "global/sessions/{sessionId}/restore",          EndpointPolicy.GlobalAdminOnly),
        new("POST",   "global/sessions/{sessionId}/copy",             EndpointPolicy.GlobalAdminOnly),
        new("POST",   "global/sessions/{sessionId}/export-ticket",    EndpointPolicy.GlobalAdminOnly),
        new("GET",    "global/sessions/{sessionId}/deletion-manifest", EndpointPolicy.GlobalReadOrAdmin),
        // Platform-operational (cascade-delete restore prep) — GA + read-only Reader only, NOT delegated.
        new("GET",    "global/tenants/{tenantId}/deletion-manifests",  EndpointPolicy.GlobalReadOrAdmin, TenantScoping.RouteParam, excludeDelegated: true),
        // Offboarding record (marker + history) behind the tenant editor's status card, and the
        // operator retry of a Failed offboarding. Platform-operational: GA + Reader read, GA-only
        // retry, never delegated (an MSP manages active tenants, not the platform's offboarding).
        new("GET",    "global/tenants/{tenantId}/offboarding",        EndpointPolicy.GlobalReadOrAdmin, TenantScoping.RouteParam, excludeDelegated: true),
        new("POST",   "global/tenants/{tenantId}/offboarding/retry",  EndpointPolicy.GlobalAdminOnly,   TenantScoping.RouteParam, excludeDelegated: true),
        // The tenant editor's domain list (sign-up, sign-in and Autopilot profile domains, each asked of Entra): GA + Reader, never delegated.
        new("GET",    "global/tenants/{tenantId}/domains",            EndpointPolicy.GlobalReadOrAdmin, TenantScoping.RouteParam, excludeDelegated: true),
        new("GET",    "global/session-deletions",                    EndpointPolicy.GlobalReadOrAdmin),
        // Manual maintenance-run trigger (GC sweeps + retention fanout) — mutating, GA only.
        new("POST",   "global/session-deletions/maintenance/trigger", EndpointPolicy.GlobalAdminOnly),
        new("GET",    "global/raw/sessions",                  EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        new("GET",    "global/raw/events",                    EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        // Raw table/log access stays GlobalAdminOnly: query_table can dump arbitrary tables
        // (incl. TenantConfiguration secrets), which would bypass the GlobalReader config-secret
        // redaction, and the KQL proxy reaches three telemetry stores (backend traces, portal user
        // telemetry, MCP container logs). A read-only GlobalReader uses the curated read endpoints.
        new("GET",    "global/raw/tables",                    EndpointPolicy.GlobalAdminOnly),
        new("GET",    "global/raw/tables/{tableName}",        EndpointPolicy.GlobalAdminOnly),
        new("POST",   "global/raw/logs",                      EndpointPolicy.GlobalAdminOnly),
        // No-op GA-only route the MCP fires when a NON-GA caller attempts a GA-only tool: the deny
        // path here (PolicyEnforcementMiddleware → PrivilegedRouteDenied) is the assume-breach alarm.
        new("GET",    "global/raw/access-probe",              EndpointPolicy.GlobalAdminOnly),
        new("GET",    "global/search/sessions",              EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        new("GET",    "global/search/sessions-by-event",   EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        new("GET",    "global/search/sessions-by-cve",     EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        // QueryParam-scoped: the handler (MetricsSummaryFunction.RunGlobal) honors ?tenantId= and restricts
        // the summary to that single tenant, so a delegated (MSP) reader reaches it ONLY on its managed
        // ?tenantId= path — never the no-tenantId aggregate (which the delegated-rescue cannot satisfy).
        new("GET",    "global/metrics/summary",           EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        new("GET",    "global/config",             EndpointPolicy.GlobalReadOrAdmin),
        // Changed fields only (D-285); the former full-model PUT/POST is gone.
        new("PATCH",  "global/config",             EndpointPolicy.GlobalAdminOnly),
        new("POST",   "global/config/test-ops-channel", EndpointPolicy.GlobalAdminOnly),
        new("GET",    "global/config/ops-channel-health", EndpointPolicy.GlobalAdminOnly),
        new("GET",    "config/all",                EndpointPolicy.GlobalReadOrDelegatedSubset),
        // Transactional field-level config writes + snapshot list/revert (MCP + web Settings).
        // PATCH is TenantAdminOrGA (phase 2, the web's per-section save): RouteParam binds a
        // tenant admin to their OWN row, and the service's caller-tier deny-list turns the
        // GA-only toggles into explicit 400s for the TenantAdmin tier. Backups GET + revert
        // POST stay GlobalAdminOnly (operator-only restore surface; the backups GET is
        // metadata-only — masked diff, never the raw EntityJson snapshot). Delegated (MSP)
        // config writes remain a future policy decision.
        new("PATCH",  "config/{tenantId}/fields",  EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam),
        new("GET",    "config/{tenantId}/backups", EndpointPolicy.GlobalAdminOnly, TenantScoping.RouteParam),
        // Operator view of the AgentConfigResponse an agent of the tenant receives (Tenant Config Report).
        new("GET",    "config/{tenantId}/effective-agent-config", EndpointPolicy.GlobalAdminOnly, TenantScoping.RouteParam),
        new("POST",   "config/{tenantId}/revert",  EndpointPolicy.GlobalAdminOnly, TenantScoping.RouteParam),
        // Field schema for the write surface above: tenant-independent reflection over the model
        // + deny-lists (no tenant data), but GA-only to match the surface it describes. Literal
        // route — FindPolicy and ASP.NET routing both prefer it over config/{tenantId}.
        new("GET",    "config/fields-schema",      EndpointPolicy.GlobalAdminOnly),
        new("GET",    "auth/global-admins",        EndpointPolicy.GlobalReadOrAdmin),
        new("POST",   "auth/global-admins",        EndpointPolicy.GlobalAdminOnly),
        new("DELETE", "auth/global-admins/{upn}",  EndpointPolicy.GlobalAdminOnly),
        new("PATCH",  "auth/global-admins/{upn}",  EndpointPolicy.GlobalAdminOnly),
        new("GET",    "preview/whitelist",          EndpointPolicy.GlobalReadOrAdmin),
        new("POST",   "preview/whitelist/{tenantId}", EndpointPolicy.GlobalAdminOnly, TenantScoping.RouteParam),
        new("DELETE", "preview/whitelist/{tenantId}", EndpointPolicy.GlobalAdminOnly, TenantScoping.RouteParam),
        // Private-preview welcome-email config — platform ONBOARDING artifact, GA + read-only Reader only,
        // NOT delegated (an MSP manages active customer tenants, not the platform's preview onboarding).
        new("GET",    "preview/notification-email/{tenantId}", EndpointPolicy.GlobalReadOrAdmin, TenantScoping.RouteParam, excludeDelegated: true),
        // Plural sibling: the cross-tenant address map behind the console's email search. Same
        // GA/Reader-only intent as the per-tenant read above — excludeDelegated is redundant on an
        // unscoped route but keeps the intent explicit if the route ever gains a scope.
        new("GET",    "preview/notification-emails", EndpointPolicy.GlobalReadOrAdmin, excludeDelegated: true),
        new("POST",   "preview/send-welcome-email/{tenantId}", EndpointPolicy.GlobalAdminOnly, TenantScoping.RouteParam),
        // Subset tier (like config/all): a delegated ("MSP") caller is admitted WITHOUT a named tenantId and
        // the handler bounds the aggregate to RequestContext.AllowedTenantIds (its managed subset). With a
        // named ?tenantId= the QueryParam path drills into that single tenant (middleware validates it is in
        // the caller's scope). GA/Reader keep full cross-tenant access (unbounded aggregate + any drill).
        new("GET",    "global/sessions",            EndpointPolicy.GlobalReadOrDelegatedSubset, TenantScoping.QueryParam),
        new("GET",    "global/stats/sessions",      EndpointPolicy.GlobalReadOrDelegatedSubset, TenantScoping.QueryParam),
        new("GET",    "global/audit/logs",          EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        new("GET",    "global/presence",            EndpointPolicy.GlobalReadOrAdmin),
        new("GET",    "global/tenants-with-deletion-manifests", EndpointPolicy.GlobalReadOrAdmin),
        new("GET",    "global/metrics/platform",    EndpointPolicy.GlobalReadOrAdmin),
        new("GET",    "global/metrics/agent-efficiency", EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        new("GET",    "global/metrics/app",         EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        new("GET",    "global/metrics/fleet-health", EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        new("GET",    "global/metrics/time-attribution", EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        new("GET",    "global/metrics/device-journeys", EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        // Operator-only classifier diagnostics and drift alerts; the handler reads ?tenantId= itself. None, so no
        // delegated (MSP) reader reaches them.
        new("GET",    "global/metrics/verdict-calibration", EndpointPolicy.GlobalReadOrAdmin),
        // Operator growth figures across all tenants (signups, activation, plan state); no tenant parameter.
        new("GET",    "global/metrics/growth",      EndpointPolicy.GlobalReadOrAdmin),
        // Operator view of every tenant's use (enrollments, lifecycle stage, portal users); no tenant parameter,
        // so a delegated (MSP) reader never reaches it.
        new("GET",    "global/metrics/tenant-activity", EndpointPolicy.GlobalReadOrAdmin),
        // Operator view of the tenants that left (names, dates, sessions); no tenant parameter, so a delegated
        // (MSP) reader never reaches it.
        new("GET",    "global/metrics/offboarded-tenants", EndpointPolicy.GlobalReadOrAdmin),
        // Operator view of the backend address every tenant's devices use; no tenant parameter, so a
        // delegated (MSP) reader never reaches it.
        new("GET",    "global/metrics/tenant-device-endpoints", EndpointPolicy.GlobalReadOrAdmin),
        new("GET",    "global/apps/list",           EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        new("GET",    "global/apps/analytics",      EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        new("GET",    "global/apps/sessions",       EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        new("GET",    "global/metrics/geographic",  EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        new("GET",    "global/metrics/geographic/sessions", EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        new("GET",    "global/metrics/usage",       EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        new("GET",    "global/metrics/sla",         EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        new("GET",    "global/metrics/rule-stats",  EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        new("GET",    "global/metrics/vulnerability", EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        // MCP use across tenants: a named tenant's organization budget by account (UPNs) and the all-tenant overview
        // with every tenant's accounts and tools. The organization handler reads ?tenantId= itself: deliberately None,
        // not QueryParam, so the delegated path never reaches either.
        new("GET",    "global/metrics/mcp-usage/organization", EndpointPolicy.GlobalReadOrAdmin),
        new("GET",    "global/metrics/mcp-usage/overview", EndpointPolicy.GlobalReadOrAdmin),
        new("GET",    "global/distress-reports",    EndpointPolicy.GlobalReadOrAdmin),
        // The operator's report queue: GA-only AdminNote, the submitter's comment and contact data. ?tenantId= is a
        // filter the handler reads itself; None, so no delegated reader reaches it.
        new("GET",    "global/session-reports",     EndpointPolicy.GlobalReadOrAdmin),
        // Mints the HMAC ticket for the anonymous proxied stream above (the MCP's report download).
        new("POST",   "global/session-reports/download-ticket", EndpointPolicy.GlobalReadOrAdmin),
        new("GET",    "global/session-reports/download-url", EndpointPolicy.GlobalReadOrAdmin),
        new("PATCH",  "global/session-reports/{reportId}/note", EndpointPolicy.GlobalAdminOnly),
        // Community rule submissions, operator side: cross-tenant read (Global Reader included), decision GA-only.
        // The list carries the contact e-mail and the review; ?tenantId= is a filter the handler reads itself, None
        // so no delegated reader reaches it (the tenant's own list, rules/submissions, is admin-only).
        new("GET",    "global/rule-submissions",            EndpointPolicy.GlobalReadOrAdmin),
        new("GET",    "global/rule-submissions/{submissionId}", EndpointPolicy.GlobalReadOrAdmin),
        new("PATCH",  "global/rule-submissions/{submissionId}", EndpointPolicy.GlobalAdminOnly),
        new("DELETE", "global/rule-submissions/{submissionId}", EndpointPolicy.GlobalAdminOnly),
        // Flywheel evaluation stream: all annotation lanes across tenants (verdict/rule filters).
        new("GET",    "global/session-annotations", EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        new("GET",    "global/rules/gather",        EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        new("GET",    "global/rules/analyze",       EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        // Cross-tenant rule WRITES (edit/toggle/delete an existing rule in a foreign tenant). GlobalAdminOnly
        // — a write tier, so the delegated-read rescue never fires: only a platform admin may mutate another
        // tenant's rules. QueryParam because the tenant is named by ?tenantId= (the {ruleId} segment is not a
        // tenant). No global CREATE route: creating rules in a foreign tenant stays disabled (the portal hides
        // Create in the cross-tenant override), so the JWT-scoped POST routes remain the only create path.
        new("PUT",    "global/rules/gather/{ruleId}",  EndpointPolicy.GlobalAdminOnly, TenantScoping.QueryParam),
        new("DELETE", "global/rules/gather/{ruleId}",  EndpointPolicy.GlobalAdminOnly, TenantScoping.QueryParam),
        new("PUT",    "global/rules/analyze/{ruleId}", EndpointPolicy.GlobalAdminOnly, TenantScoping.QueryParam),
        new("DELETE", "global/rules/analyze/{ruleId}", EndpointPolicy.GlobalAdminOnly, TenantScoping.QueryParam),
        new("GET",    "global/devices/blocked",     EndpointPolicy.GlobalReadOrAdmin),
        new("GET",    "devices/blocked",            EndpointPolicy.GlobalReadOrAdmin),
        new("POST",   "devices/block",              EndpointPolicy.GlobalAdminOnly),
        new("DELETE", "devices/block",              EndpointPolicy.GlobalAdminOnly),
        new("GET",    "versions/blocked",           EndpointPolicy.GlobalReadOrAdmin),
        new("POST",   "versions/block",             EndpointPolicy.GlobalAdminOnly),
        new("DELETE", "versions/block/{encodedPattern}", EndpointPolicy.GlobalAdminOnly),
        new("POST",   "maintenance/trigger",        EndpointPolicy.GlobalAdminOnly),
        // The maintenance catalog with every task's cadence and last run (D-460): platform state, no tenant data.
        new("GET",    "maintenance/tasks",          EndpointPolicy.GlobalReadOrAdmin),
        // Ops › Maintenance: ask Entra's public sign-in metadata about every tenant (D-453).
        new("POST",   "maintenance/entra-tenant-check", EndpointPolicy.GlobalAdminOnly),
        // Transactional email templates (welcome / farewell): read, override, reset, test send.
        // Read stays GA-only too — the override HTML is operator content, not tenant data.
        new("GET",    "global/email-templates/{kind}",      EndpointPolicy.GlobalAdminOnly),
        new("PUT",    "global/email-templates/{kind}",      EndpointPolicy.GlobalAdminOnly),
        new("DELETE", "global/email-templates/{kind}",      EndpointPolicy.GlobalAdminOnly),
        new("POST",   "global/email-templates/{kind}/test", EndpointPolicy.GlobalAdminOnly),
        // One-time retro-reconcile of misclassified historical sessions (audit 2026-07-16) —
        // mutating, dry-run by default, GA only.
        new("POST",   "maintenance/reclassify-legacy", EndpointPolicy.GlobalAdminOnly),
        // One-time OccurredUtc backfill on AuditLogs/OpsEvents (2026-07-18 migration reset
        // the system Timestamps) — mutating, dry-run by default, GA only.
        new("POST",   "maintenance/backfill-occurred-utc", EndpointPolicy.GlobalAdminOnly),

        // ── Critical-Table Backup (plan §PR1+§PR2) ─────────────────────────────
        new("POST",   "global/backups/trigger",       EndpointPolicy.GlobalAdminOnly),
        new("GET",    "global/backups",               EndpointPolicy.GlobalReadOrAdmin),
        new("GET",    "global/backups/{backupId}",    EndpointPolicy.GlobalReadOrAdmin),
        new("GET",    "global/backups/jobs/{jobId}",  EndpointPolicy.GlobalReadOrAdmin),
        // PR2: single-row preview + commit. PartitionKey + RowKey live in the body
        // (Azure Tables permits / + % in PK/RK; the route wouldn't carry them safely).
        new("POST",   "global/backups/{backupId}/restore-row", EndpointPolicy.GlobalAdminOnly),

        // ── Tenant Offboarding Customs Archive (PR3.B) ─────────────────────────
        // Snapshot of each tenant's custom GatherRules / AnalyzeRules / ImeLogPatterns
        // rows from prior offboarding runs. Operator-driven cleanup: GA reviews + deletes.
        // The {tenantId} route param is the OFFBOARDED tenant whose data was archived;
        // the operator (GA) does not belong to that tenant. RouteParam scoping declares
        // that the route's tenantId is supplied from the URL, not from the caller's JWT.
        // excludeDelegated: platform-operational cleanup — GA + read-only Reader only. A delegated ("MSP")
        // admin manages ACTIVE customer tenants, not offboarded-tenant archives, so it is NOT admitted.
        new("GET",    "global/customs-archive",                                                  EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam, excludeDelegated: true),
        new("GET",    "global/customs-archive/{tenantId}/{historyRowKey}",                       EndpointPolicy.GlobalReadOrAdmin, TenantScoping.RouteParam, excludeDelegated: true),
        new("GET",    "global/customs-archive/{tenantId}/{historyRowKey}/{archiveRowKey}",       EndpointPolicy.GlobalReadOrAdmin, TenantScoping.RouteParam, excludeDelegated: true),
        new("DELETE", "global/customs-archive/{tenantId}/{historyRowKey}/{archiveRowKey}",       EndpointPolicy.GlobalAdminOnly, TenantScoping.RouteParam),
        new("DELETE", "global/customs-archive/{tenantId}/{historyRowKey}",                       EndpointPolicy.GlobalAdminOnly, TenantScoping.RouteParam),
        new("GET",    "health/detailed",            EndpointPolicy.AuthenticatedUser),
        new("GET",    "health/mcp",                 EndpointPolicy.AuthenticatedUser),
        new("GET",    "health/ingest",              EndpointPolicy.AuthenticatedUser),
        new("POST",   "rules/reseed-from-github",   EndpointPolicy.GlobalAdminOnly),
        new("GET",    "vulnerability/unmatched-software", EndpointPolicy.GlobalReadOrAdmin),
        new("GET",    "vulnerability/software-inventory", EndpointPolicy.GlobalReadOrAdmin, TenantScoping.QueryParam),
        new("POST",   "vulnerability/sync",              EndpointPolicy.GlobalAdminOnly),
        new("POST",   "vulnerability/sync-msrc",         EndpointPolicy.GlobalAdminOnly),
        new("POST",   "vulnerability/sync-nvd",          EndpointPolicy.GlobalAdminOnly),
        new("POST",   "vulnerability/sync-epss",         EndpointPolicy.GlobalAdminOnly),
        new("POST",   "vulnerability/sync-dictionary",   EndpointPolicy.GlobalAdminOnly),
        new("GET",    "vulnerability/sync-status",       EndpointPolicy.GlobalReadOrAdmin),
        new("POST",   "vulnerability/cpe-mapping",       EndpointPolicy.GlobalAdminOnly),
        new("POST",   "vulnerability/cpe-mapping/auto-resolve", EndpointPolicy.GlobalAdminOnly),
        new("DELETE", "vulnerability/cpe-mapping",       EndpointPolicy.GlobalAdminOnly),
        new("GET",    "vulnerability/cpe-mappings",      EndpointPolicy.GlobalReadOrAdmin),
        new("POST",   "vulnerability/cpe-product-flags", EndpointPolicy.GlobalAdminOnly),
        new("GET",    "vulnerability/ignored-software", EndpointPolicy.GlobalReadOrAdmin),
        new("POST",   "vulnerability/ignored-software", EndpointPolicy.GlobalAdminOnly),
        new("DELETE", "vulnerability/ignored-software", EndpointPolicy.GlobalAdminOnly),
        // Both routes mutate GLOBAL patterns (all tenants); there is no tenant-scoped variant yet,
        // so PUT must not sit on the TenantAdminOrGA tier — the handler has no GA re-gate.
        new("PUT",    "rules/ime-log-patterns/{patternId}", EndpointPolicy.GlobalAdminOnly),
        new("POST",   "rules/ime-log-patterns/reseed", EndpointPolicy.GlobalAdminOnly),
        new("GET",    "global/mcp-users",                     EndpointPolicy.GlobalReadOrAdmin),
        new("POST",   "global/mcp-users",                     EndpointPolicy.GlobalAdminOnly),
        new("DELETE", "global/mcp-users/{upn}",               EndpointPolicy.GlobalAdminOnly),
        new("PATCH",  "global/mcp-users/{upn}/enable",        EndpointPolicy.GlobalAdminOnly),
        new("PATCH",  "global/mcp-users/{upn}/disable",       EndpointPolicy.GlobalAdminOnly),
        new("PATCH",  "global/mcp-users/{upn}/usage-plan",    EndpointPolicy.GlobalAdminOnly),
        // Delegated-admin ("MSP mode") management — list is GlobalReadOrAdmin (a read-only Global Reader may
        // audit who is delegated); all mutations are GlobalAdminOnly. Global routes (TenantScoping.None): the
        // target tenant is in the body/route and the handler stamps it, not derived from the caller's JWT tid.
        new("GET",    "global/delegated-admins",                          EndpointPolicy.GlobalReadOrAdmin),
        new("POST",   "global/delegated-admins",                          EndpointPolicy.GlobalAdminOnly),
        // The {tenantId} route segment is the TARGET managed tenant — TenantScoping.RouteParam per the
        // fail-closed convention (sets RequestContext.TargetTenantId). The policy stays GlobalAdminOnly, so
        // only a platform admin may mutate; a delegated caller is denied (GlobalAdminOnly is not a read tier).
        new("DELETE", "global/delegated-admins/{upn}/{tenantId}",         EndpointPolicy.GlobalAdminOnly, TenantScoping.RouteParam),
        new("PATCH",  "global/delegated-admins/{upn}/{tenantId}/enable",  EndpointPolicy.GlobalAdminOnly, TenantScoping.RouteParam),
        new("PATCH",  "global/delegated-admins/{upn}/{tenantId}/disable", EndpointPolicy.GlobalAdminOnly, TenantScoping.RouteParam),
        // Tenant Groups ("MSP mode" tenant bundles) management — list is GlobalReadOrAdmin; all mutations
        // are GlobalAdminOnly so a delegated caller can never manage groups. Global routes are
        // TenantScoping.None (the {groupId}/{upn} segments are not tenants; tenants come in the body or are
        // resolved server-side). The ONE route with a {tenantId} segment uses RouteParam per the fail-closed convention.
        new("GET",    "global/tenant-groups",                                  EndpointPolicy.GlobalReadOrAdmin),
        new("POST",   "global/tenant-groups",                                  EndpointPolicy.GlobalAdminOnly),
        new("PATCH",  "global/tenant-groups/{groupId}",                        EndpointPolicy.GlobalAdminOnly),
        new("DELETE", "global/tenant-groups/{groupId}",                        EndpointPolicy.GlobalAdminOnly),
        new("POST",   "global/tenant-groups/{groupId}/tenants",               EndpointPolicy.GlobalAdminOnly),
        new("DELETE", "global/tenant-groups/{groupId}/tenants/{tenantId}",    EndpointPolicy.GlobalAdminOnly, TenantScoping.RouteParam),
        new("POST",   "global/tenant-groups/{groupId}/assignees",             EndpointPolicy.GlobalAdminOnly),
        new("DELETE", "global/tenant-groups/{groupId}/assignees/{upn}",       EndpointPolicy.GlobalAdminOnly),
        // Admin identity bindings — the tid+oid behind every cross-tenant-role UPN. List is GlobalReadOrAdmin
        // (audit "who can actually use this grant, from which tenant"); rebind/remove are GlobalAdminOnly and
        // are the ONLY way to re-home a UPN or re-pin its object id (grants refuse to overwrite a binding).
        new("GET",    "global/identity-bindings",                               EndpointPolicy.GlobalReadOrAdmin),
        // Delegated (MSP) slot accounting of a managing tenant — platform-operational (excludeDelegated).
        new("GET",    "global/delegated-slots/{tenantId}",                EndpointPolicy.GlobalReadOrAdmin, TenantScoping.RouteParam, excludeDelegated: true),
        new("POST",   "global/delegated-slots/{tenantId}/release-hold",   EndpointPolicy.GlobalAdminOnly, TenantScoping.RouteParam),
        // Self-service delegation — the managing Pro tenant's own surface plus the managed tenant's "who manages
        // me". Deliberately NO {tenantId} in these templates: the tenant is ALWAYS the caller's JWT tenant (a
        // RouteParam template would put the managing tenant's mutations on a customer behind the cross-tenant
        // guard). Reads admit the read-only Global Reader; mutations are tenant-admin (or GA) only.
        new("GET",    "delegations/slots",                        EndpointPolicy.TenantAdminOrGlobalReader),
        new("GET",    "delegations/managed",                      EndpointPolicy.TenantAdminOrGlobalReader),
        new("POST",   "delegations/managed/remove",               EndpointPolicy.TenantAdminOrGA),
        new("GET",    "delegations/invitations",                  EndpointPolicy.TenantAdminOrGlobalReader),
        new("POST",   "delegations/invitations",                  EndpointPolicy.TenantAdminOrGA),
        new("DELETE", "delegations/invitations/{invitationId}",   EndpointPolicy.TenantAdminOrGA),
        new("GET",    "delegations/assignees",                    EndpointPolicy.TenantAdminOrGlobalReader),
        new("POST",   "delegations/assignees",                    EndpointPolicy.TenantAdminOrGA),
        new("DELETE", "delegations/assignees/{upn}",              EndpointPolicy.TenantAdminOrGA),
        new("GET",    "delegations/accept",                       EndpointPolicy.TenantAdminOrGA),
        new("POST",   "delegations/accept",                       EndpointPolicy.TenantAdminOrGA),
        new("GET",    "delegations/managers",                     EndpointPolicy.TenantAdminOrGlobalReader),
        new("POST",   "delegations/managers/revoke",              EndpointPolicy.TenantAdminOrGA),
        new("PUT",    "global/identity-bindings/{upn}",                         EndpointPolicy.GlobalAdminOnly),
        new("PATCH",  "config/{tenantId}/plan",                            EndpointPolicy.GlobalAdminOnly, TenantScoping.RouteParam),
        // Self-service Pro trial — a tenant admin may start their own tenant's one-time
        // trial; the handler enforces the once-per-tenant + already-Pro conflicts (409).
        new("POST",   "config/{tenantId}/trial",                           EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam),
        new("POST",   "config/{tenantId}/setup-guide",                     EndpointPolicy.TenantAdminOrGA, TenantScoping.RouteParam),
        new("GET",    "global/config/plan-tiers",                           EndpointPolicy.GlobalReadOrAdmin),
        new("PUT",    "global/config/plan-tiers",                           EndpointPolicy.GlobalAdminOnly),
        new("GET",    "feedback/all",                                     EndpointPolicy.GlobalReadOrAdmin),
        // The operator's triage of one entry (Done mark, internal note): Global Readers see it in feedback/all, only a
        // Global Admin writes it. No tenant scoping: the entry is named by its feedback id.
        new("PATCH",  "global/feedback/{feedbackId}",                     EndpointPolicy.GlobalAdminOnly),
        new("GET",    "global/notifications",                            EndpointPolicy.GlobalReadOrAdmin),
        new("POST",   "global/notifications/dismiss-all",                EndpointPolicy.GlobalAdminOnly),
        new("POST",   "global/notifications/{notificationId}/dismiss",   EndpointPolicy.GlobalAdminOnly),
        // Tenant-scoped persistent notifications (bell). TenantId comes from JWT — middleware enforces.
        // GET is MemberRead (Admin/Operator/Viewer) — per-type visibility is filtered server-side
        // via TenantNotificationAudienceCatalog, so Member-tier callers transparently see only the
        // notifications they are entitled to.
        // Dismiss endpoints stay TenantAdminOrGA: dismissal is currently tenant-shared (clearing for
        // one user clears for all). When per-user dismiss lands, dismiss can drop to MemberRead too.
        new("GET",    "notifications",                                   EndpointPolicy.MemberRead, TenantScoping.Jwt),
        // E-mail updates (plan email-updates-subscription, V1): every portal user with a role subscribes
        // for themselves; the subscription is keyed by home tenant + oid, so a Global Admin in view-as
        // reads their own (GET), while subscribing and ending are writes and refused there.
        new("GET",    "notifications/email-updates",                     EndpointPolicy.MemberRead, TenantScoping.Jwt),
        new("PUT",    "notifications/email-updates",                     EndpointPolicy.MemberRead, TenantScoping.Jwt),
        new("DELETE", "notifications/email-updates",                     EndpointPolicy.MemberRead, TenantScoping.Jwt),
        // Web Push pairing + devices, tenant scope (plan push-relay K5): Admin/Operator only (F10,
        // no Viewer); the function re-checks the TABLE role because a Global Admin passes this tier
        // by bypass without holding a tenant role. Watches: QueryParam like the annotations route.
        new("POST",   "push/pairings",                                   EndpointPolicy.TenantAdminOrOperator, TenantScoping.Jwt),
        new("GET",    "push/pairings/{pairingId}",                       EndpointPolicy.TenantAdminOrOperator, TenantScoping.Jwt),
        new("POST",   "push/pairings/{pairingId}/confirm",               EndpointPolicy.TenantAdminOrOperator, TenantScoping.Jwt),
        new("POST",   "push/pairings/{pairingId}/reject",                EndpointPolicy.TenantAdminOrOperator, TenantScoping.Jwt),
        new("GET",    "push/devices",                                    EndpointPolicy.TenantAdminOrOperator, TenantScoping.Jwt),
        new("PATCH",  "push/devices/{deviceId}",                         EndpointPolicy.TenantAdminOrOperator, TenantScoping.Jwt),
        new("DELETE", "push/devices/{deviceId}",                         EndpointPolicy.TenantAdminOrOperator, TenantScoping.Jwt),
        new("POST",   "push/devices/{deviceId}/test",                    EndpointPolicy.TenantAdminOrOperator, TenantScoping.Jwt),
        new("GET",    "sessions/{sessionId}/watch",                      EndpointPolicy.TenantAdminOrOperator, TenantScoping.QueryParam),
        new("PUT",    "sessions/{sessionId}/watch",                      EndpointPolicy.TenantAdminOrOperator, TenantScoping.QueryParam),
        new("DELETE", "sessions/{sessionId}/watch",                      EndpointPolicy.TenantAdminOrOperator, TenantScoping.QueryParam),
        // The platform-scope twin (operator devices, ops channels).
        new("POST",   "global/push/pairings",                            EndpointPolicy.GlobalAdminOnly),
        new("GET",    "global/push/pairings/{pairingId}",                EndpointPolicy.GlobalAdminOnly),
        new("POST",   "global/push/pairings/{pairingId}/confirm",        EndpointPolicy.GlobalAdminOnly),
        new("POST",   "global/push/pairings/{pairingId}/reject",         EndpointPolicy.GlobalAdminOnly),
        new("GET",    "global/push/devices",                             EndpointPolicy.GlobalAdminOnly),
        new("PATCH",  "global/push/devices/{deviceId}",                  EndpointPolicy.GlobalAdminOnly),
        new("DELETE", "global/push/devices/{deviceId}",                  EndpointPolicy.GlobalAdminOnly),
        new("POST",   "global/push/devices/{deviceId}/test",             EndpointPolicy.GlobalAdminOnly),
        new("POST",   "notifications/dismiss-all",                       EndpointPolicy.TenantAdminOrGA, TenantScoping.Jwt),
        new("POST",   "notifications/{notificationId}/dismiss",          EndpointPolicy.TenantAdminOrGA, TenantScoping.Jwt),
        // ops-events is PLATFORM-OPERATIONAL data (Consent/Maintenance/Security/Tenant/Agent/SLA) for the
        // platform operator — GA + read-only Global Reader ONLY. Deliberately TenantScoping.None (NOT
        // QueryParam) so a delegated ("MSP") admin is NOT admitted: they manage customer tenants, not the
        // platform's operations. None means the middleware runs no scoped-route delegated rescue, so the
        // GlobalReadOrAdmin evaluator denies a non-global caller. The handler still honors an optional
        // ?tenantId= drill for a GA/Reader (who already see all tenants) — see GetOpsEventsFunction.
        new("GET",    "global/ops-events",                              EndpointPolicy.GlobalReadOrAdmin, TenantScoping.None),
    };

    /// <summary>
    /// All registered policy entries. Used by completeness tests.
    /// </summary>
    public static IReadOnlyList<EndpointPolicyEntry> Entries => _entries;

    /// <summary>
    /// Finds the policy for a given HTTP method and request path.
    /// Path should include /api/ prefix (e.g., "/api/sessions/abc-123/events").
    /// Returns null if no matching entry is found (fail-closed: caller should deny).
    /// </summary>
    public static EndpointPolicyEntry? FindPolicy(string httpMethod, string path)
    {
        // Strip /api/ prefix for matching against route templates
        var normalizedPath = path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
            ? path.Substring(5)
            : path;

        var method = httpMethod.ToUpperInvariant();

        // Find the best match. Priority:
        // 1. Literal (no {param}) matches over parameterized ones
        // 2. Among same type, longer template wins (more specific)
        EndpointPolicyEntry? bestMatch = null;
        var bestIsLiteral = false;

        foreach (var entry in _entries)
        {
            if (entry.HttpMethod != method)
                continue;

            if (!entry.RouteRegex.IsMatch(normalizedPath))
                continue;

            var isLiteral = !entry.RouteTemplate.Contains('{');

            // Literal match always beats parameterized match
            if (isLiteral && !bestIsLiteral)
            {
                bestMatch = entry;
                bestIsLiteral = true;
            }
            else if (isLiteral == bestIsLiteral)
            {
                // Same category: prefer longer (more specific) template
                if (bestMatch == null || entry.RouteTemplate.Length > bestMatch.RouteTemplate.Length)
                {
                    bestMatch = entry;
                    bestIsLiteral = isLiteral;
                }
            }
        }

        return bestMatch;
    }
}
