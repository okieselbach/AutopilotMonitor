using System.Collections.Generic;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;

namespace AutopilotMonitor.Functions.Security;

/// <summary>
/// The ONE resolver for a caller's effective tenant member role: the TenantAdmins table entry if present,
/// otherwise — when the tenant has Entra app-roles enabled — the role derived from the token's "roles"
/// claim. Table always wins (manual override): an enabled row supplies the role, a disabled row is an
/// explicit deny that suppresses the claim. Shared by the policy-enforcement middleware (per-request
/// authorization) and the MCP access check (AllMembers = "every tenant member", not "every token"), so the
/// two can never disagree about who is a member.
/// </summary>
public class TenantMemberRoleResolver
{
    private readonly TenantAdminsService _tenantAdminsService;
    private readonly TenantConfigurationService _tenantConfigService;

    public TenantMemberRoleResolver(TenantAdminsService tenantAdminsService, TenantConfigurationService tenantConfigService)
    {
        _tenantAdminsService = tenantAdminsService;
        _tenantConfigService = tenantConfigService;
    }

    /// <summary>
    /// Effective member role of <paramref name="upn"/> in <paramref name="tenantId"/>, or null for a
    /// non-member (no row and no usable claim) and for a disabled row. <paramref name="appRoles"/> are the
    /// token's raw "roles" claim values (null/empty when the token carries none). <paramref name="caller"/>
    /// is the validated identity behind the request: a row pinned to another account reads as absent for it
    /// (D-456, see <see cref="TenantAdminsService.GetTableMembershipAsync(string, string, AdminIdentity)"/>);
    /// null reads the row without the pin rule.
    /// </summary>
    public virtual async Task<MemberResolution> ResolveAsync(
        string tenantId, string upn, IReadOnlyList<string>? appRoles, AdminIdentity? caller)
    {
        var (state, tableRole, boundToOtherAccount) = await _tenantAdminsService.GetTableMembershipAsync(tenantId, upn, caller);

        // An application principal (app:<client-id> key) is a member only through its table row, and never
        // above Viewer: the cap is enforced here and not only at grant time, so a row edited to Admin or
        // Operator by any other path still yields a read-only member. Its `roles` claim carries
        // application permissions (access_as_application), never a member role — the claim path is skipped.
        if (Constants.PrincipalKeys.IsApplication(upn))
            return new MemberResolution(state == TableMemberState.Enabled && tableRole != null
                ? new MemberRoleInfo { Role = Constants.TenantRoles.Viewer, CanManageBootstrapTokens = false }
                : null, false);

        // Table-first: an enabled row wins, a disabled row is an explicit deny. Both skip the claim path
        // entirely — and avoid the tenant-config lookup. Only when no row exists do we consult the Entra
        // app-role claim (gated by the per-tenant opt-in flag); a token without roles needs no lookup at all.
        if (state != TableMemberState.NotPresent)
            return new MemberResolution(EntraAppRoleResolver.Resolve(state, tableRole, appRoles: null, appRolesEnabled: false), false);

        if (appRoles == null || appRoles.Count == 0)
            return new MemberResolution(null, boundToOtherAccount);

        // Side-effect-free read: TryGetConfigurationAsync does NOT persist a default row for a missing
        // tenant (GetConfigurationAsync would). Authorization role resolution must never create config as
        // a side effect — otherwise an external delegated/MSP user whose own home tenant is not onboarded
        // would get a phantom TenantConfiguration row written on their first cross-tenant read. A missing
        // config simply means EntraAppRolesEnabled = false (the default), so the role result is unchanged.
        var (config, _) = await _tenantConfigService.TryGetConfigurationAsync(tenantId);
        return new MemberResolution(
            EntraAppRoleResolver.Resolve(state, tableRole, appRoles, config.EntraAppRolesEnabled), boundToOtherAccount);
    }

    /// <summary>
    /// <see cref="ResolveAsync(string, string, IReadOnlyList{string}?, AdminIdentity?)"/> with the application
    /// cap applied when <paramref name="clientCapped"/>: a person reached through an admitted foreign client
    /// keeps their membership but never acts above Viewer and never manages bootstrap tokens.
    /// </summary>
    public async Task<MemberResolution> ResolveAsync(
        string tenantId, string upn, IReadOnlyList<string>? appRoles, bool clientCapped, AdminIdentity? caller)
    {
        var resolution = await ResolveAsync(tenantId, upn, appRoles, caller);
        return clientCapped && resolution.Role != null
            ? resolution with { Role = new MemberRoleInfo { Role = Constants.TenantRoles.Viewer, CanManageBootstrapTokens = false } }
            : resolution;
    }
}

/// <summary>
/// The effective member role (null for a non-member) and whether the caller's UPN holds a member row that
/// belongs to another account (D-456): the reason a re-created account is told to be added again.
/// </summary>
public readonly record struct MemberResolution(MemberRoleInfo? Role, bool BoundToOtherAccount);
