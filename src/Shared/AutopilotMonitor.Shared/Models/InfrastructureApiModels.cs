using System;
using System.Collections.Generic;
using AutopilotMonitor.Shared.DataAccess;

namespace AutopilotMonitor.Shared.Models
{
    /// <summary>
    /// Success body of GET auth/me: the caller's resolved identity, roles and effective
    /// entitlement flags. Blocked outcomes (TenantSuspended / PendingActivation) are error
    /// shapes and stay anonymous by design.
    /// </summary>
    // Declaration order == wire order.
    public class AuthMeResponse : IApiResponse
    {
        public string TenantId { get; set; } = default!;
        public string Upn { get; set; } = default!;
        public string DisplayName { get; set; } = default!;
        public string ObjectId { get; set; } = default!;
        public bool IsGlobalAdmin { get; set; }
        public bool IsGlobalReader { get; set; }
        public bool IsTenantAdmin { get; set; }

        /// <summary>True when the caller holds delegated ("MSP") assignments to other tenants.</summary>
        public bool IsDelegated { get; set; }

        /// <summary>The OTHER tenants this caller may manage; empty for non-delegated callers.</summary>
        public IReadOnlyCollection<string> DelegatedTenantIds { get; set; } = default!;

        /// <summary>Tenant role (Admin / Operator / Viewer); the key is omitted for a roleless caller.</summary>
        public string? Role { get; set; }

        public bool CanManageBootstrapTokens { get; set; }
        public bool HasMcpAccess { get; set; }

        /// <summary>"primary" or "legacy" — which app registration this tenant is homed on.</summary>
        public string HomedApp { get; set; } = default!;

        public bool BootstrapTokenEnabled { get; set; }
        public bool UnrestrictedModeEnabled { get; set; }

        /// <summary>Whether Tenant Admins can register MCP clients for their tenant (platform switch); drives the settings section.</summary>
        public bool McpClientRegistrationEnabled { get; set; }

        /// <summary>When this user last viewed the Platform tab of What's new; null = never and the key is omitted (client treats as first visit).</summary>
        public DateTime? WhatsNewSeenPlatformUtc { get; set; }
        /// <summary>Same for the Agent tab; null = never and the key is omitted.</summary>
        public DateTime? WhatsNewSeenAgentUtc { get; set; }

        /// <summary>True while the caller's tenant still has to accept the Terms + DPA (its first sign-in skipped the get-started tick); the portal asks before it opens.</summary>
        public bool DpaAcceptancePending { get; set; }

        /// <summary>The company name the tenant's admins entered under Contact, for callers with a tenant role or Global Admins; omitted otherwise or when none is set. Shown in the navbar.</summary>
        public string? CompanyName { get; set; }

        /// <summary>
        /// Set while a Global Admin views a tenant as one of its members (read-only "view as"): every other field
        /// then describes that member of <see cref="TenantId"/>. Null on an ordinary sign-in, and the key is omitted.
        /// </summary>
        public AuthMeViewAs? ViewAs { get; set; }

        /// <summary>
        /// True when the caller's UPN holds a member entry that belongs to a previous account with this name
        /// (a re-created account or a reassigned UPN) and the caller has no tenant role. The portal then tells
        /// them to ask a Tenant Admin to add them again, which re-binds the entry to this account.
        /// </summary>
        public bool MemberEntryBoundToOtherAccount { get; set; }
    }

    /// <summary>The read-only "view as" behind an auth/me answer: which tenant, as which role, and who is really viewing.</summary>
    // Declaration order == wire order.
    public class AuthMeViewAs
    {
        /// <summary>The viewed tenant (same as the response's tenantId).</summary>
        public string TenantId { get; set; } = default!;
        /// <summary>The viewed tenant's company name, else its domain, else its ID.</summary>
        public string TenantName { get; set; } = default!;
        /// <summary>The emulated tenant role: Admin, Operator or Viewer.</summary>
        public string Role { get; set; } = default!;
        /// <summary>The Global Admin's own home tenant — telemetry is attributed there, never to the viewed tenant.</summary>
        public string HomeTenantId { get; set; } = default!;
    }

    /// <summary>Body of PUT auth/me/whats-new-seen.</summary>
    public class WhatsNewSeenRequest : IApiRequest
    {
        /// <summary>What's-new channel: "platform" or "agent".</summary>
        public string Channel { get; set; } = default!;
        /// <summary>UTC timestamp when the caller viewed the channel.</summary>
        public DateTime SeenUtc { get; set; }
    }

    /// <summary>
    /// Response of GET auth/is-global-admin: whether the caller holds the Global Admin
    /// platform role, echoing the caller's UPN.
    /// </summary>
    // Declaration order == wire order.
    public class IsGlobalAdminResponse : IApiResponse
    {
        public bool IsGlobalAdmin { get; set; }

        /// <summary>Caller's UPN from the token, or null when the token carries no UPN claim — the key is omitted when null.</summary>
        public string? Upn { get; set; }
    }

    /// <summary>
    /// Response of GET auth/global-admins: every Global Admin/Reader row.
    /// </summary>
    // Declaration order == wire order.
    public class GetGlobalAdminsResponse : IApiResponse
    {
        public IReadOnlyList<GlobalAdminRow> Admins { get; set; } = default!;
    }

    /// <summary>
    /// Response of POST auth/global-admins (201): the created row.
    /// </summary>
    // Declaration order == wire order.
    public class AddGlobalAdminResponse : IApiResponse
    {
        public GlobalAdminRow Admin { get; set; } = default!;
        /// <summary>The Entra tenant the grantee's name is bound to.</summary>
        public string HomeTenantId { get; set; } = default!;
    }

    /// <summary>
    /// One Global Admin/Reader row on the wire. Deliberately NOT the storage entity: the
    /// ITableEntity keys (partitionKey/rowKey/eTag/timestamp) that the pre-2026-08-31 wire
    /// carried are storage internals and were dropped from the contract (no consumer read them).
    /// </summary>
    // Declaration order == wire order.
    public class GlobalAdminRow
    {
        /// <summary>User Principal Name (lowercase).</summary>
        public string Upn { get; set; } = string.Empty;
        public bool IsEnabled { get; set; }
        public DateTime AddedDate { get; set; }
        public string AddedBy { get; set; } = string.Empty;
        /// <summary>"GlobalAdmin" or "GlobalReader" (legacy empty rows are normalized to GlobalAdmin).</summary>
        public string Role { get; set; } = string.Empty;
    }

    /// <summary>
    /// Response of GET health: liveness probe plus the backend build identity.
    /// </summary>
    // Declaration order == wire order.
    public class HealthCheckResponse : IApiResponse
    {
        public string Status { get; set; } = default!;
        public string Service { get; set; } = default!;
        public DateTime Timestamp { get; set; }
        public string Version { get; set; } = default!;
        public string CommitHash { get; set; } = default!;
        public DateTime BuildUtc { get; set; }
    }

    /// <summary>
    /// Response of GET health/detailed: the full system health report (always 200; per-check
    /// status is in the body). Non-GA callers get a filtered check list.
    /// </summary>
    // Declaration order == wire order.
    public class DetailedHealthCheckResponse : IApiResponse
    {
        public string Service { get; set; } = default!;
        public DateTime Timestamp { get; set; }
        public string OverallStatus { get; set; } = default!;
        public IReadOnlyList<HealthCheck> Checks { get; set; } = default!;
        public string Version { get; set; } = default!;
        public string CommitHash { get; set; } = default!;
        public DateTime BuildUtc { get; set; }
    }

    /// <summary>
    /// Response of GET health/mcp: the standalone MCP-server reachability probe.
    /// </summary>
    // Declaration order == wire order.
    public class McpHealthCheckResponse : IApiResponse
    {
        public DateTime Timestamp { get; set; }
        public HealthCheck Check { get; set; } = default!;
    }

    /// <summary>
    /// Response of GET health/ingest: the addresses enrolling devices report to, probed from the
    /// app that answers this call. Builds holds one entry for each address that sent a health
    /// body, and is empty when none did.
    /// </summary>
    // Declaration order == wire order.
    public class IngestHealthCheckResponse : IApiResponse
    {
        public DateTime Timestamp { get; set; }
        public HealthCheck Check { get; set; } = default!;
        public IReadOnlyList<IngestEndpointBuild> Builds { get; set; } = default!;
    }

    /// <summary>
    /// The build one device address reported about itself in its health body (inside GET
    /// health/ingest).
    /// </summary>
    // Declaration order == wire order.
    public class IngestEndpointBuild
    {
        /// <summary>
        /// Which address, whatever the card calls it: one of <see cref="IngestEndpointKeys"/>.
        /// A caller that picks an entry matches on this, never on <see cref="Endpoint"/>.
        /// </summary>
        public string Key { get; set; } = string.Empty;
        /// <summary>
        /// The app behind the address by its name in the build list, e.g. "Device endpoint". Not
        /// always the name of the address's row on the card.
        /// </summary>
        public string Endpoint { get; set; } = string.Empty;
        /// <summary>What the app does, for one whose name does not say it. Omitted (WhenWritingNull) otherwise.</summary>
        public string? Note { get; set; }
        public string Version { get; set; } = string.Empty;
        /// <summary>Omitted (WhenWritingNull) when the health body named none.</summary>
        public string? CommitHash { get; set; }
        /// <summary>Omitted (WhenWritingNull) when the health body named none.</summary>
        public DateTime? BuildUtc { get; set; }
    }

    /// <summary>
    /// The values of <see cref="IngestEndpointBuild.Key"/>. Wire values: the MCP server picks
    /// the device endpoint's build by its key.
    /// </summary>
    public static class IngestEndpointKeys
    {
        /// <summary>The address devices report to.</summary>
        public const string Device = "device";

        /// <summary>The legacy device host: the address every device reported to before that one existed.</summary>
        public const string Legacy = "legacy";
    }

    /// <summary>
    /// One health check result inside GET health/detailed / health/mcp / health/ingest. Details
    /// is a heterogeneous per-check bag by design (endpoint URLs only for Global Admins);
    /// a null Details key is omitted (WhenWritingNull).
    /// </summary>
    // Declaration order == wire order.
    public class HealthCheck
    {
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        /// <summary>
        /// One of: "healthy" (working), "warning" (degraded but reachable), "unhealthy"
        /// (failing), "unknown" (not determined), "warming" (health/mcp only — the
        /// scale-to-zero MCP container did not answer inside the probe budget and is still
        /// starting; the caller should re-check, and it must NOT be rated as a fault in any
        /// aggregate or overall banner).
        /// </summary>
        public string Status { get; set; } = "unknown";
        public string Message { get; set; } = string.Empty;
        public Dictionary<string, object>? Details { get; set; }
    }

    /// <summary>
    /// Body of GET auth/mcp (200 when allowed, 403 when denied — same shape on both).
    /// The four platform/delegated keys are emitted ONLY when the caller actually holds the
    /// tier (null ⇒ key omitted): ordinary tenant users must not learn a platform tier exists,
    /// and <see cref="IsGlobalAdmin"/> is only ever emitted as literal <c>true</c>.
    /// </summary>
    // Declaration order == wire order (matches the former Dictionary insertion order).
    public class CheckMcpAccessResponse : IApiResponse
    {
        public bool Allowed { get; set; }
        public string Upn { get; set; } = default!;
        public string AccessGrant { get; set; } = default!;
        public string Reason { get; set; } = default!;

        /// <summary>
        /// Which deny branch answered (<c>Constants.McpAccessDenials</c>), for the MCP server's log line; omitted
        /// when allowed. <see cref="Reason"/> stays the text the user reads.
        /// </summary>
        public string? DenialCode { get; set; }

        /// <summary>Back-compat / write-tier hint for the MCP access-guard; true or omitted, never false.</summary>
        public bool? IsGlobalAdmin { get; set; }

        /// <summary>"GlobalAdmin" | "GlobalReader"; omitted without a platform role.</summary>
        public string? GlobalRole { get; set; }

        /// <summary>Managed tenant ids (lowercase) of a delegated (MSP) caller; omitted otherwise.</summary>
        public IReadOnlyCollection<string>? DelegatedTenantIds { get; set; }

        /// <summary>"DelegatedAdmin" | "DelegatedReader"; omitted without delegated scope.</summary>
        public string? DelegatedRole { get; set; }

        /// <summary>
        /// "Admin" | "Operator" | "Viewer": the caller's member role in the tenant the token was issued for
        /// (client-capped like every tenant endpoint); omitted without a role and for platform roles. The MCP
        /// server registers tools whose backend route needs a role (the rule dry-runs) only for callers holding it.
        /// </summary>
        public string? TenantRole { get; set; }
    }

    /// <summary>
    /// Response of GET global/mcp-users: the effective MCP access policy name plus every
    /// whitelist row.
    /// </summary>
    // Declaration order == wire order.
    public class GetMcpUsersResponse : IApiResponse
    {
        public string Policy { get; set; } = default!;
        public IReadOnlyList<McpUserEntry> Users { get; set; } = default!;
    }

    /// <summary>
    /// Response of POST global/mcp-users (201): the created whitelist row.
    /// </summary>
    // Declaration order == wire order.
    public class AddMcpUserResponse : IApiResponse
    {
        public McpUserEntry User { get; set; } = default!;
        /// <summary>The Entra tenant the grantee's name, or the application, is bound to.</summary>
        public string HomeTenantId { get; set; } = default!;
    }

    /// <summary>
    /// Response of PATCH global/mcp-users/{upn}/usage-plan: the UPN and the plan now in
    /// effect ("(inherit)" when cleared to the tenant default).
    /// </summary>
    // Declaration order == wire order.
    public class SetMcpUserUsagePlanResponse : IApiResponse
    {
        public string Upn { get; set; } = default!;
        public string UsagePlan { get; set; } = default!;
    }

    /// <summary>
    /// Response of POST realtime/negotiate: exactly the shape the @microsoft/signalr client's
    /// negotiate protocol expects.
    /// </summary>
    // Declaration order == wire order.
    public class SignalRNegotiateResponse : IApiResponse
    {
        public string Url { get; set; } = default!;
        public string AccessToken { get; set; } = default!;
    }

    /// <summary>
    /// 429 body written by McpQuotaEnforcementMiddleware when the caller's own or their organization's
    /// MCP daily/monthly window is exhausted (both windows belong to the caller's HOME tenant — a delegated
    /// read never draws on a managed tenant). Carries the error-envelope prefix (error, code=QuotaExceeded,
    /// correlationId); <c>quotaExceeded</c> is the discriminator the MCP error handler keys on.
    /// </summary>
    // Declaration order == wire order.
    public class McpQuotaExceededResponse : IApiErrorResponse
    {
        /// <summary>The full quota message (whose window, which plan, when it resets).</summary>
        public string Error { get; set; } = default!;
        public string Code { get; set; } = Constants.ApiErrorCodes.QuotaExceeded;
        public string CorrelationId { get; set; } = string.Empty;
        public bool QuotaExceeded { get; set; }
        public string Plan { get; set; } = default!;

        /// <summary>Which window was exceeded ("daily"/"monthly") — always set on the blocked path.</summary>
        public string? Scope { get; set; }

        /// <summary>Whose budget was exceeded: "user" (the caller's own plan) or "tenant" (the organization-wide windows).</summary>
        public string Level { get; set; } = default!;

        /// <summary>Limit of the exceeded window.</summary>
        public int Limit { get; set; }

        /// <summary>Used count of the exceeded window.</summary>
        public long Used { get; set; }

        /// <summary>Reset time of the exceeded window, pre-formatted "yyyy-MM-ddTHH:mm:ssZ".</summary>
        public string ResetUtc { get; set; } = default!;
    }

    // ── Request bodies ──

    /// <summary>Body of POST global/mcp-users.</summary>
    public class AddMcpUserRequest : IApiRequest
    {
        /// <summary>The person's UPN. Omit when adding an application (<see cref="ApplicationId"/>).</summary>
        public string? Upn { get; set; }
        /// <summary>
        /// The Entra application (client) id of a service principal; stored under the <c>app:&lt;client-id&gt;</c>
        /// key. <see cref="HomeTenantId"/> is then required (an application has no domain to take it from).
        /// </summary>
        public string? ApplicationId { get; set; }
        /// <summary>The grantee's HOME Entra tenant id (optional). Omitted, it is the tenant Microsoft Entra names for the UPN's domain; stated, it must be that tenant unless the object id is stated too.</summary>
        public string? HomeTenantId { get; set; }
        /// <summary>The grantee's Entra object id (optional); without it the object id is pinned on their first sign-in, never taken from the sign-in history.</summary>
        public string? ObjectId { get; set; }
    }

    /// <summary>Body of PATCH global/mcp-users/{upn}/usage-plan; null clears the override.</summary>
    public class SetUsagePlanRequest : IApiRequest
    {
        public string? UsagePlan { get; set; }
    }

    /// <summary>Body of POST realtime/groups/join.</summary>
    public class SignalRJoinGroupRequest : IApiRequest
    {
        public string? ConnectionId { get; set; }
        public string? GroupName { get; set; }
        /// <summary>
        /// Serial-number knowledge proof for session-group joins. Required only for roleless
        /// same-tenant callers (Progress Portal end users); member, Global Admin and delegated
        /// callers never need to send it.
        /// </summary>
        public string? SerialNumber { get; set; }
    }

    /// <summary>Body of POST realtime/groups/leave.</summary>
    public class SignalRLeaveGroupRequest : IApiRequest
    {
        public string? ConnectionId { get; set; }
        public string? GroupName { get; set; }
    }
}
