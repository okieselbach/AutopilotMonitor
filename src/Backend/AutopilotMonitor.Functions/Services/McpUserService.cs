using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Azure.Data.Tables;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services;

/// <summary>
/// Service for managing MCP (Model Context Protocol) user access.
/// Access is governed by AdminConfiguration.McpAccessPolicy:
///   - Disabled: no one can access MCP
///   - WhitelistOnly: platform roles, delegated (MSP) admins and enabled McpUsers rows
///   - AllMembers: the WhitelistOnly grants PLUS every effective member (Admin / Operator / Viewer — table
///     row or Entra app-role claim) of the tenant the token was issued for. NOT "any authenticated token":
///     an employee who merely signs in (e.g. for the Progress Portal) holds no role and is denied, exactly
///     as they are on every tenant endpoint the MCP tools would call.
/// An EXPLICITLY DISABLED McpUsers row is an operator kill-switch that denies access under every
/// policy and every grant path (platform role, delegated auto-grant, AllMembers). Under AllMembers the
/// McpUsers table is therefore a per-user override list (individual usage plan, block), not a whitelist.
/// <para>
/// The McpUsers row is looked up by UPN but is honoured (grant, usage-plan override AND kill-switch) only
/// for the identity the UPN is bound to in <see cref="AdminIdentityBindingService"/> — the caller's validated
/// JWT tid + oid must match. The API accepts tokens from every Entra tenant and upn/preferred_username are
/// mutable, so a foreign-tenant (or recycled) token carrying a whitelisted UPN string resolves to NO row.
/// Rows without a binding are inert, exactly like GlobalAdmins rows (no grandfathering).
/// </para>
/// <para>
/// A tenant whose configuration carries <see cref="TenantConfiguration.McpDisabled"/> (operator control,
/// Global Admin → Tenant Management) is closed for MCP: every caller whose token was issued for that tenant
/// is denied unless they hold a platform role — delegated (MSP) scope and McpUsers rows included, mirroring
/// the suspension gate. The per-request half of the same switch (the tenant as a data TARGET) lives in
/// <c>PolicyEnforcementMiddleware</c>.
/// </para>
/// </summary>
public class McpUserService
{
    private readonly IAdminRepository _adminRepo;
    private readonly AdminIdentityBindingService _bindings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<McpUserService> _logger;
    private readonly GlobalAdminService _globalAdminService;
    private readonly DelegatedAdminService _delegatedAdminService;
    private readonly AdminConfigurationService _adminConfigService;
    private readonly TenantMemberRoleResolver _memberRoleResolver;
    private readonly TenantConfigurationService _tenantConfigService;
    // Per-process cache for the McpUsers whitelist lookup. On scaled-out Flex Consumption an add/remove
    // of an McpUsers row only invalidates the mutating instance, so other instances serve a stale
    // allow/deny until expiry. A short TTL caps that cross-instance window so an MCP-access grant/revoke
    // self-heals in seconds. The lookup is a single Table Storage point-read. Do NOT raise this back to
    // minutes "for performance" — it reintroduces the access flip-flop (see TenantAdminsService).
    private readonly TimeSpan _cacheDuration = TimeSpan.FromSeconds(30);

    public McpUserService(
        IAdminRepository adminRepo,
        AdminIdentityBindingService bindings,
        IMemoryCache cache,
        ILogger<McpUserService> logger,
        GlobalAdminService globalAdminService,
        DelegatedAdminService delegatedAdminService,
        AdminConfigurationService adminConfigService,
        TenantMemberRoleResolver memberRoleResolver,
        TenantConfigurationService tenantConfigService)
    {
        _adminRepo = adminRepo;
        _bindings = bindings;
        _cache = cache;
        _logger = logger;
        _globalAdminService = globalAdminService;
        _delegatedAdminService = delegatedAdminService;
        _adminConfigService = adminConfigService;
        _memberRoleResolver = memberRoleResolver;
        _tenantConfigService = tenantConfigService;
    }

    /// <summary>
    /// Checks if a user is allowed to access the MCP server based on current policy. <paramref name="identity"/> is the
    /// caller's token identity (<see cref="AdminIdentity.FromPrincipal"/>: principal key, JWT tid and oid, client cap and
    /// issue time): the platform-role and delegated (MSP) grant paths AND the McpUsers whitelist resolve on it against the
    /// identity binding, never on the UPN alone, and the delegated path additionally requires a Pro home tenant. A token
    /// without upn/app id, tid or oid (null) is denied. The AllMembers path resolves the caller's effective role in the
    /// tenant the token was issued for from the TenantAdmins table and, when that tenant opted in, the token's
    /// <paramref name="appRoles"/> claim. A binding that waits for a newer token (D-462) answers
    /// <see cref="McpAccessCheckResult.NeedsFreshToken"/> before any grant path.
    /// </summary>
    public virtual async Task<McpAccessCheckResult> IsAllowedAsync(AdminIdentity? identity, IReadOnlyList<string>? appRoles = null)
    {
        // The principal key (a person's UPN, or app:<client-id> for an application principal) with the token's tid
        // and oid. A token that yields no complete identity carries none we could grant anything to.
        if (identity == null)
            return McpAccessCheckResult.Denied(Constants.McpAccessDenials.MissingIdentity, "Missing principal identity (no upn / preferred_username or app id, tenant id or object id in the token)");

        var upn = identity.Upn;
        var homeTenantId = identity.TenantId;
        var clientCapped = identity.ClientCapped;

        // The caller's UPN has an identity binding its token predates (a grant or a rebind after the token was issued,
        // D-462): nothing behind it counts yet. The caller fetches a new token (auth/mcp answers 401) and the next check
        // sees every grant, a kill switch included.
        if (await _bindings.AwaitsFreshTokenAsync(identity))
            return McpAccessCheckResult.FreshTokenRequired();

        // Always resolve the platform role — needed by the MCP server for cross-tenant routing
        // decisions (global scope → /api/global/* with tenantId-as-filter; non-global → /api/* JWT-bound).
        // GlobalReader has the SAME cross-tenant read scope as GA in the (read-only) MCP, so both
        // platform roles route the same way; only isGlobalAdmin (write power) differs. Resolved
        // unconditionally so downstream consumers don't need to re-check.
        var globalRole = await _globalAdminService.GetGlobalRoleAsync(identity);
        var isGlobalAdmin = globalRole == Constants.GlobalRoles.GlobalAdmin;

        // Resolve the delegated (scoped-global / MSP) scope unconditionally — independent of which policy
        // branch grants access — so it is always surfaced when present. A user may hold a platform role AND
        // a delegated assignment; both are reported. The MCP server uses delegatedTenantIds to route a
        // delegated caller to /api/global/*?tenantId=<managed> (the path the auth middleware authorizes)
        // and to reject any tool call that does not name one of the managed tenants.
        var delegatedScope = await _delegatedAdminService.GetScopeAsync(identity);
        var delegatedTenantIds = delegatedScope.IsEmpty ? null : delegatedScope.TenantIds;
        var delegatedRole = delegatedScope.IsEmpty ? null : StrongestDelegatedRole(delegatedScope);

        // Resolve the caller's McpUsers whitelist state ONCE (cached): NotPresent / Enabled / Disabled.
        // A row the caller's tid/oid are not bound to is NotPresent for them.
        var whitelistState = await ResolveWhitelistStateAsync(identity);

        // SECURITY (operator kill-switch): an EXPLICITLY DISABLED McpUsers row denies MCP access under
        // EVERY policy and EVERY grant path — platform roles, the delegated (MSP) auto-grant, and
        // AllMembers alike. Checked BEFORE the policy switch so the one lever an operator reaches for
        // ("disable this account's MCP access") can never be silently inert under a permissive policy.
        // A MISSING row is NOT a kill-switch: most callers (delegated admins, AllMembers users) have no
        // McpUsers row at all and must still be granted by their policy branch below.
        if (whitelistState == McpWhitelistState.Disabled)
            return McpAccessCheckResult.Denied(Constants.McpAccessDenials.AccountDisabled, "User not enabled for MCP usage (account is disabled on the MCP whitelist)");

        var config = await _adminConfigService.GetConfigurationAsync();
        if (!Enum.TryParse<McpAccessPolicy>(config.McpAccessPolicy, out var policy))
            policy = McpAccessPolicy.WhitelistOnly;

        // Disabled blocks everyone — platform roles and delegated admins alike.
        if (policy == McpAccessPolicy.Disabled)
            return McpAccessCheckResult.Denied(Constants.McpAccessDenials.McpDisabled, "MCP access is disabled");

        // The explicit grants below hold under BOTH remaining policies; AllMembers only ADDS the tenant-role
        // path at the end. Same order everywhere so the reported AccessGrant is policy-independent.

        // The caller's member role in the tenant the token was issued for. Reported, never used to grant:
        // the MCP server registers tools whose backend route needs a role (the rule dry-runs are
        // TenantAdminOrGlobalReader) only for callers who hold it. Platform roles skip it — their global
        // scope already covers those routes.
        Task<MemberResolution> HomeTenantMemberAsync()
            => _memberRoleResolver.ResolveAsync(homeTenantId, upn, appRoles, clientCapped, identity);
        async Task<string?> HomeTenantRoleAsync() => (await HomeTenantMemberAsync()).Role?.Role;

        // Any platform role (GlobalAdmin or read-only GlobalReader) always has MCP access
        // (unless explicitly disabled via the kill-switch above).
        if (globalRole != null)
            return McpAccessCheckResult.Allowed(
                upn, globalRole, isGlobalAdmin, globalRole, delegatedTenantIds, delegatedRole);

        // Operator control (tenant-level MCP switch): the tenant the token was issued for has MCP disabled →
        // denied for everyone below the platform roles, delegated scope and McpUsers rows included — the
        // same reach a suspension takes away. Side-effect-free cached read; a tenant without a config row
        // (never onboarded) is simply not disabled. Checked here, at the front door, so the caller gets one
        // clear message on connect instead of a 403 per tool call from the per-request gate.
        var (homeConfig, _) = await _tenantConfigService.TryGetConfigurationAsync(homeTenantId);
        if (homeConfig.McpDisabled)
            return McpAccessCheckResult.Denied(Constants.McpAccessDenials.OrganizationMcpDisabled, McpDisabledMessage(homeConfig));

        // A delegated (MSP) admin with an active scope is granted MCP access automatically — "delegated =
        // scoped global", and they are already curated via the Delegated Admins UI, so a separate enabled
        // McpUsers row would be redundant friction. Their reach is bounded client- and server-side to the
        // managed tenant set; no platform/aggregate path. (An explicit Disabled row above still revokes this.)
        // Under AllMembers this also covers an MSP whose own home tenant is not an onboarded customer.
        if (!delegatedScope.IsEmpty)
            return McpAccessCheckResult.Allowed(
                upn, "DelegatedAdmin", isGlobalAdmin: false, globalRole: null,
                delegatedTenantIds: delegatedTenantIds, delegatedRole: delegatedRole,
                tenantRole: await HomeTenantRoleAsync());

        // An enabled McpUsers row is an explicit per-account grant under both policies.
        if (whitelistState == McpWhitelistState.Enabled)
            return McpAccessCheckResult.Allowed(
                upn, "McpUser", false, null, delegatedTenantIds, delegatedRole, await HomeTenantRoleAsync());

        if (policy != McpAccessPolicy.AllMembers)
            // Surfaced verbatim to the end user by the MCP server's access guard. Keep it
            // self-explanatory, advice included, so a denied colleague understands they simply need
            // to be whitelisted, rather than reading it as an auth failure.
            return McpAccessCheckResult.Denied(Constants.McpAccessDenials.NotWhitelisted, Constants.PrincipalKeys.IsApplication(upn)
                ? "Service principal not enabled for MCP usage (the application is not on the MCP whitelist — ask the MCP server administrator to enable it)"
                : "User not enabled for MCP usage (account is not on the MCP whitelist — ask the MCP server administrator to whitelist your account)");

        // AllMembers: "member" = an effective role (Admin / Operator / Viewer) in the tenant the token was
        // issued for — the same resolver the policy middleware uses on every tenant endpoint. A token from
        // an organization that never onboarded, or from an employee without a role (Progress Portal
        // end-users), resolves to no role and is denied here instead of failing on every tool call. The two
        // get different advice: ask a Tenant Admin, or set the organization up first.
        var member = await HomeTenantMemberAsync();
        if (member.Role != null)
            return McpAccessCheckResult.Allowed(upn, "AllMembers", false, null, delegatedTenantIds, delegatedRole, member.Role.Role);
        if (member.BoundToOtherAccount)
            return McpAccessCheckResult.Denied(Constants.McpAccessDenials.MemberEntryOfPreviousAccount, MemberEntryOfPreviousAccountMessage);

        // No tenant row: the organization has no Tenant Admin who could add the caller, so the reason names
        // the way in instead. The strict read, not the flag of the switch read above: that one reports a
        // failed read as "no row", and a failed read must fail the check, never send the caller to set up
        // an organization that is set up. An existing row is cached by the read above, so only a caller
        // without a tenant costs this one point read.
        if (await _tenantConfigService.GetConfigurationIfExistsAsync(homeTenantId) == null)
            return McpAccessCheckResult.Denied(Constants.McpAccessDenials.OrganizationNotSetUp, Constants.PrincipalKeys.IsApplication(upn)
                ? $"Service principal not enabled for MCP usage (the application's organization is not set up in Autopilot Monitor yet — get started at {Constants.WebsiteBaseUrl})"
                : $"User not enabled for MCP usage (your organization is not set up in Autopilot Monitor yet — get started at {Constants.WebsiteBaseUrl})");

        return McpAccessCheckResult.Denied(Constants.McpAccessDenials.NoTenantRole, Constants.PrincipalKeys.IsApplication(upn)
            ? "Service principal not enabled for MCP usage (the application is not a member of its tenant — ask a Tenant Admin to add it under Members as a service principal)"
            : "User not enabled for MCP usage (account has no role in its organization's tenant — ask a Tenant Admin to add you)");
    }

    /// <summary>
    /// The 403 text when the caller's UPN holds a member entry pinned to another account (D-456): a re-created
    /// account, or a UPN that belonged to someone else before. Adding the member again re-binds the entry.
    /// </summary>
    public const string MemberEntryOfPreviousAccountMessage =
        "User not enabled for MCP usage (your member entry belongs to a previous account with this name — ask a Tenant Admin to add you again under Access Management)";

    /// <summary>
    /// The 403 text for a tenant that has MCP switched off: the operator's reason when one was given, else a
    /// neutral default. Shared with the per-request gate so both halves of the switch speak the same words.
    /// </summary>
    public static string McpDisabledMessage(TenantConfiguration config)
        => !string.IsNullOrWhiteSpace(config.McpDisabledReason)
            ? config.McpDisabledReason!
            : "MCP access is disabled for your organization. Contact your administrator.";

    /// <summary>
    /// Whitelists a UPN, binding it to its home tenant (and object id, when known) FIRST — a row without a
    /// binding is inert, and a binding conflict (UPN already homed elsewhere) aborts before any row is written.
    /// </summary>
    /// <param name="homeTenantId">The Entra tenant the person signs in from (JWT tid).</param>
    /// <param name="objectId">The person's Entra object id, or null to pin it on their first sign-in.</param>
    /// <param name="signIn">The newest sign-in under the UPN, a hint that never pins.</param>
    /// <exception cref="IdentityBindingConflictException">The UPN is already bound to a different identity.</exception>
    public async Task<McpUserEntry> AddMcpUserAsync(string upn, string addedBy, string homeTenantId, string? objectId,
        SignInHint? signIn = null)
    {
        upn = upn.ToLowerInvariant();
        addedBy = addedBy.ToLowerInvariant();

        await _bindings.EnsureBoundAsync(upn, homeTenantId, objectId, addedBy, signIn);
        await _adminRepo.AddMcpUserAsync(upn, addedBy);
        await _bindings.EnsureStillBoundAsync(upn, homeTenantId, objectId, addedBy);
        _cache.Remove(PrincipalCacheKeys.McpUser(upn));

        _logger.LogInformation("MCP user added: {Upn} by {AddedBy}", upn, addedBy);

        return new McpUserEntry
        {
            Upn = upn,
            IsEnabled = true,
            AddedAt = DateTime.UtcNow,
            AddedBy = addedBy
        };
    }

    /// <returns>False when the UPN has no whitelist row (nothing removed).</returns>
    public async Task<bool> RemoveMcpUserAsync(string upn)
    {
        upn = upn.ToLowerInvariant();
        var removed = await _adminRepo.RemoveMcpUserAsync(upn);
        _cache.Remove(PrincipalCacheKeys.McpUser(upn));

        if (removed)
        {
            _logger.LogInformation("MCP user removed: {Upn}", upn);
            await _bindings.ReleaseIfUnusedAsync(upn);
        }
        return removed;
    }

    /// <returns>False when the UPN has no whitelist row (nothing changed).</returns>
    public async Task<bool> SetMcpUserEnabledAsync(string upn, bool isEnabled)
    {
        upn = upn.ToLowerInvariant();
        var changed = await _adminRepo.SetMcpUserEnabledAsync(upn, isEnabled);
        _cache.Remove(PrincipalCacheKeys.McpUser(upn));

        if (changed)
            _logger.LogInformation("MCP user {Action}: {Upn}", isEnabled ? "enabled" : "disabled", upn);
        return changed;
    }

    /// <summary>Operator view of a whitelist row by UPN — NOT an authorization read (see <see cref="GetBoundMcpUserAsync"/>).</summary>
    public async Task<McpUserEntry?> GetMcpUserAsync(string upn)
    {
        upn = upn.ToLowerInvariant();
        return await _adminRepo.GetMcpUserAsync(upn);
    }

    /// <summary>
    /// The McpUsers row that belongs to the CALLER: the row keyed on the identity's UPN, but only when the
    /// caller's tid/oid match the UPN's identity binding — otherwise null, even if a row exists. This is the
    /// read every caller-scoped consumer (usage-plan override, self-service usage view) must use; a plan
    /// tier provisioned for one organization's user must never be inherited by a same-UPN identity elsewhere.
    /// </summary>
    public virtual async Task<McpUserEntry?> GetBoundMcpUserAsync(AdminIdentity? identity)
    {
        if (identity == null)
            return null;
        var entry = await _adminRepo.GetMcpUserAsync(identity.Upn);
        if (entry == null)
            return null;
        return await _bindings.IsBoundAsync(identity) ? entry : null;
    }

    public async Task<List<McpUserEntry>> GetAllMcpUsersAsync()
    {
        return await _adminRepo.GetAllMcpUsersAsync();
    }

    public async Task<bool> SetMcpUserUsagePlanAsync(string upn, string? usagePlan)
    {
        upn = upn.ToLowerInvariant();
        var result = await _adminRepo.SetMcpUserUsagePlanAsync(upn, usagePlan);
        if (result)
            _logger.LogInformation("MCP user usage plan set: {Upn} -> {Plan}", upn, usagePlan ?? "(inherit)");
        return result;
    }

    /// <summary>
    /// Returns the current MCP access policy.
    /// </summary>
    public async Task<McpAccessPolicy> GetPolicyAsync()
    {
        var config = await _adminConfigService.GetConfigurationAsync();
        return Enum.TryParse<McpAccessPolicy>(config.McpAccessPolicy, out var policy)
            ? policy
            : McpAccessPolicy.WhitelistOnly;
    }

    /// <summary>
    /// The strongest delegated role held across the scope's tenants: DelegatedAdmin if the caller can write
    /// on any managed tenant, otherwise DelegatedReader. Surfaced for forward-compat (a future write tier
    /// over MCP) — the read-only MCP server gates nothing on it today.
    /// </summary>
    private static string StrongestDelegatedRole(DelegatedScope scope)
        => scope.TenantIds.Any(scope.CanWrite)
            ? Constants.DelegatedRoles.DelegatedAdmin
            : Constants.DelegatedRoles.DelegatedReader;

    private enum McpWhitelistState { NotPresent, Enabled, Disabled }

    /// <summary>
    /// Resolves the caller's McpUsers whitelist state: NotPresent (no row, or a row the caller is not the
    /// bound identity for), Enabled (row + IsEnabled), or Disabled (row + !IsEnabled). A Disabled row is an
    /// operator kill-switch that denies access under EVERY policy and grant path — see <see cref="IsAllowedAsync"/>.
    /// Order mirrors <see cref="GlobalAdminService.GetGlobalRoleAsync"/>: the ROW is read by UPN (cached
    /// briefly under the key the mutation methods invalidate, so an enable/disable self-heals within the TTL);
    /// the identity binding is consulted only when a row exists, so ordinary callers cost one cached read
    /// and never produce a binding log line. An unbound/foreign caller sees NotPresent: the grant AND the
    /// kill-switch belong to the bound identity alone. A caller whose token predates the binding's last write
    /// (D-462) gets no grant from the row but still meets a disabled one.
    /// </summary>
    private async Task<McpWhitelistState> ResolveWhitelistStateAsync(AdminIdentity identity)
    {
        var rowState = await ResolveRowStateAsync(identity.Upn);
        if (rowState == McpWhitelistState.NotPresent)
            return McpWhitelistState.NotPresent;

        return await _bindings.CheckAsync(identity) switch
        {
            IdentityBindingCheck.Bound => rowState,
            // A binding written after the caller's token (D-462) grants nothing to that token, but its kill switch holds:
            // whoever presents the UPN cannot get past a disabled row by holding an old token.
            IdentityBindingCheck.AwaitsFreshToken when rowState == McpWhitelistState.Disabled => McpWhitelistState.Disabled,
            _ => McpWhitelistState.NotPresent,
        };
    }

    /// <summary>The state the McpUsers ROW carries for a UPN, ignoring identity binding. Cached briefly.</summary>
    private async Task<McpWhitelistState> ResolveRowStateAsync(string upn)
    {
        var cacheKey = PrincipalCacheKeys.McpUser(upn);
        if (_cache.TryGetValue<McpWhitelistState>(cacheKey, out var cached))
            return cached;

        var entry = await _adminRepo.GetMcpUserAsync(upn);
        var state = entry == null
            ? McpWhitelistState.NotPresent
            : entry.IsEnabled ? McpWhitelistState.Enabled : McpWhitelistState.Disabled;
        _cache.Set(cacheKey, state, _cacheDuration);
        return state;
    }
}

public class McpAccessCheckResult
{
    public bool IsAllowed { get; init; }
    public string Upn { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
    public string AccessGrant { get; init; } = string.Empty;
    public bool IsGlobalAdmin { get; init; }

    /// <summary>
    /// Platform role of the caller: "GlobalAdmin", "GlobalReader", or null (no platform role). The MCP
    /// server uses this to grant cross-tenant routing to BOTH platform roles (the server is read-only).
    /// </summary>
    public string? GlobalRole { get; init; }

    /// <summary>
    /// Managed tenant IDs (lowercase) when the caller is a delegated (scoped-global / MSP) admin, else null.
    /// The MCP server routes a delegated caller to /api/global/*?tenantId=&lt;managed&gt; and rejects any tool
    /// call whose effective tenantId is not in this set. Distinct from <see cref="GlobalRole"/>: a delegated
    /// admin has NO platform role yet still gets bounded cross-tenant read access to exactly these tenants.
    /// </summary>
    public IReadOnlyCollection<string>? DelegatedTenantIds { get; init; }

    /// <summary>
    /// Strongest delegated role across the managed tenants ("DelegatedAdmin" | "DelegatedReader"), or null
    /// when the caller has no delegated scope. Surfaced for forward-compat; the read-only MCP gates nothing
    /// on it today.
    /// </summary>
    public string? DelegatedRole { get; init; }

    /// <summary>
    /// The caller's member role ("Admin" | "Operator" | "Viewer") in the tenant the token was issued for,
    /// client-capped; null without a role and for platform roles. Never a grant by itself.
    /// </summary>
    public string? TenantRole { get; init; }

    public static McpAccessCheckResult Allowed(
        string upn,
        string accessGrant,
        bool isGlobalAdmin = false,
        string? globalRole = null,
        IReadOnlyCollection<string>? delegatedTenantIds = null,
        string? delegatedRole = null,
        string? tenantRole = null) => new()
    {
        IsAllowed = true,
        Upn = upn,
        AccessGrant = accessGrant,
        IsGlobalAdmin = isGlobalAdmin,
        GlobalRole = globalRole,
        DelegatedTenantIds = delegatedTenantIds,
        DelegatedRole = delegatedRole,
        TenantRole = tenantRole
    };

    /// <summary>Which deny branch answered (<see cref="Constants.McpAccessDenials"/>); null when allowed.</summary>
    public string? DenialCode { get; init; }

    public static McpAccessCheckResult Denied(string denialCode, string reason) => new()
    {
        IsAllowed = false,
        DenialCode = denialCode,
        Reason = reason
    };

    /// <summary>
    /// The caller's identity binding waits for a token issued after its last write (D-462): nothing was decided. auth/mcp
    /// answers 401, so the MCP client fetches a new token and the next check sees every grant behind the binding.
    /// </summary>
    public bool NeedsFreshToken { get; init; }

    /// <summary>The 401 text of <see cref="NeedsFreshToken"/>; the MCP server logs it.</summary>
    public const string FreshTokenReason =
        "The token was issued before the account's role was last granted or rebound; a newer token is required";

    public static McpAccessCheckResult FreshTokenRequired() => new()
    {
        IsAllowed = false,
        NeedsFreshToken = true,
        Reason = FreshTokenReason
    };
}

/// <summary>
/// Entity representing an MCP user in Table Storage
/// </summary>
public class McpUserEntity : ITableEntity
{
    /// <summary>The one partition of the McpUsers table.</summary>
    public const string Partition = "McpUsers";

    public string PartitionKey { get; set; } = Partition;
    public string RowKey { get; set; } = string.Empty;
    public DateTimeOffset? Timestamp { get; set; }
    public Azure.ETag ETag { get; set; }

    public string Upn { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public DateTime AddedDate { get; set; }
    public string AddedBy { get; set; } = string.Empty;
    public string? UsagePlan { get; set; }
}
