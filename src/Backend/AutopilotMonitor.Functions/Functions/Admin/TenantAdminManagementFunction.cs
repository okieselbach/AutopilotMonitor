using System.Net;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Admin;

/// <summary>
/// Tenant Admin Management endpoints
/// Allows tenant admins and global admins to manage admin users for a tenant
/// </summary>
public class TenantAdminManagementFunction
{
    private readonly ILogger<TenantAdminManagementFunction> _logger;
    private readonly TenantAdminsService _tenantAdminsService;
    private readonly IMaintenanceRepository _maintenanceRepo;
    private readonly LiveStreamRevoker _streams;
    private readonly ISelfServiceAssignees _selfServiceAssignees;

    public TenantAdminManagementFunction(
        ILogger<TenantAdminManagementFunction> logger,
        TenantAdminsService tenantAdminsService,
        IMaintenanceRepository maintenanceRepo,
        LiveStreamRevoker streams,
        ISelfServiceAssignees selfServiceAssignees)
    {
        _logger = logger;
        _tenantAdminsService = tenantAdminsService;
        _maintenanceRepo = maintenanceRepo;
        _streams = streams;
        _selfServiceAssignees = selfServiceAssignees;
    }

    /// <summary>
    /// A member who is removed or disabled loses their self-service delegation (read access to every tenant this
    /// tenant manages) with it: the assignment ends and each managed customer's trail records the loss. Runs after
    /// the member write and before <see cref="CutLiveStreamsAsync"/>, so the re-join sees both. Fail-soft — the scope
    /// resolution ignores an assignment without an enabled membership anyway, so a failure here costs only the
    /// cleanup and the customer audit row.
    /// </summary>
    private async Task EndSelfServiceAssignmentAsync(string tenantId, string adminUpn, string actor, string reason)
    {
        try
        {
            await _selfServiceAssignees.EndAssignmentAsync(tenantId, adminUpn, actor, reason);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Ending the self-service delegation of {AdminUpn} in tenant {TenantId} failed ({Reason})", adminUpn, tenantId, reason);
        }
    }

    /// <summary>
    /// SignalR group authorization is evaluated only at join time (SignalRAddToGroupFunction), so a
    /// member whose role was removed, disabled or lowered would keep their already-joined
    /// 'tenant-{tid}' broadcast, notify-group and session-group streams until the socket drops.
    /// Cutting the member's connections forces a reconnect that re-runs the join gates against the new
    /// role. Coarse by design — a still-authorized client simply reconnects. The cut names this tenant
    /// only: the membership resolves under it, and so does the member's self-service delegation, so
    /// nothing here reaches the same UPN signed in to another tenant (see <see cref="LiveStreamRevoker"/>).
    /// </summary>
    private Task CutLiveStreamsAsync(string tenantId, string adminUpn) =>
        _streams.CutAsync(tenantId, adminUpn);

    /// <summary>
    /// GET /api/tenants/{tenantId}/admins
    /// Gets all admins for a tenant
    /// Accessible by: Global Admins OR Tenant Admins of the same tenant
    /// </summary>
    [Function("GetTenantAdmins")]
    [Authorize]
    public async Task<HttpResponseData> GetTenantAdmins(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "tenants/{tenantId}/admins")] HttpRequestData req,
        string tenantId,
        FunctionContext context)
    {
        // Authentication enforced by PolicyEnforcementMiddleware
        var requestCtx = context.GetRequestContext();
        var upn = requestCtx.UserPrincipalName;

        var admins = await _tenantAdminsService.GetTenantAdminsAsync(requestCtx.TargetTenantId);

        _logger.LogInformation($"Retrieved {admins.Count} admins for tenant {requestCtx.TargetTenantId} by {upn}");

        var response = req.CreateResponse(HttpStatusCode.OK);
        await response.WriteAsJsonAsync(admins);
        return response;
    }

    /// <summary>
    /// POST /api/tenants/{tenantId}/admins
    /// Adds a new admin to a tenant
    /// Accessible by: Global Admins OR Tenant Admins of the same tenant
    /// </summary>
    [Function("AddTenantAdmin")]
    [Authorize]
    public async Task<HttpResponseData> AddTenantAdmin(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "tenants/{tenantId}/admins")] HttpRequestData req,
        string tenantId,
        FunctionContext context)
    {
        // Authentication enforced by PolicyEnforcementMiddleware
        var requestCtx = context.GetRequestContext();
        var upn = requestCtx.UserPrincipalName;

        // Parse request body. A member is either a person (upn) or an application (applicationId — the
        // Entra client id of a service principal in THIS tenant, stored under the app:<client-id> key).
        var read = await req.ReadAsync<AddTenantAdminRequest>();
        if (read.Error != null) return read.Error;
        var body = read.Value!;
        var isApplication = !string.IsNullOrWhiteSpace(body.ApplicationId);
        if (string.IsNullOrWhiteSpace(body.Upn) && !isApplication)
        {
            return await req.BadRequestAsync("UPN or applicationId is required");
        }
        if (isApplication && !Guid.TryParse(body.ApplicationId, out _))
        {
            return await req.BadRequestAsync("applicationId must be the application's (client) id GUID");
        }
        // The UPN check of every grant path (D-461); it also refuses an app: key typed as a UPN, which would skip
        // the Viewer-only rule below.
        var upnError = UpnInput.Normalize(body.Upn, out var memberUpn);
        if (!isApplication && upnError != null)
        {
            return await req.BadRequestAsync(upnError);
        }
        var memberKey = isApplication
            ? AutopilotMonitor.Shared.Constants.PrincipalKeys.ForApplication(body.ApplicationId!)
            : memberUpn;

        // Determine role (default to Admin for backward compat, Viewer for an application), then validate
        // against the allow-list so arbitrary strings never reach storage. An application is read-only:
        // Viewer is the only role it may hold (the resolver caps it there regardless of the row).
        var requestedRole = !string.IsNullOrWhiteSpace(body.Role)
            ? body.Role
            : isApplication ? AutopilotMonitor.Shared.Constants.TenantRoles.Viewer : AutopilotMonitor.Shared.Constants.TenantRoles.Admin;
        var role = TryCanonicalizeRole(requestedRole);
        if (role == null)
        {
            return await req.BadRequestAsync($"Invalid role '{body.Role}'. Valid roles: Admin, Operator, Viewer.");
        }
        if (isApplication && role != AutopilotMonitor.Shared.Constants.TenantRoles.Viewer)
        {
            return await req.BadRequestAsync(ApplicationRoleError);
        }
        var canManageBootstrapTokens = !isApplication && body.CanManageBootstrapTokens;

        var newAdmin = await _tenantAdminsService.AddTenantMemberAsync(requestCtx.TargetTenantId, memberKey, upn!, role, canManageBootstrapTokens);

        await _maintenanceRepo.LogAuditEntryAsync(
            requestCtx.TargetTenantId,
            "CREATE",
            AuditEntityTypes.TenantAdmin,
            memberKey,
            upn!,
            new Dictionary<string, string>
            {
                { "Role", role },
                { "CanManageBootstrapTokens", canManageBootstrapTokens.ToString() },
                { "PrincipalType", isApplication ? "Application" : "User" }
            }
        );

        _logger.LogInformation($"Tenant member added: {memberKey} with role {role} to tenant {requestCtx.TargetTenantId} by {upn}");

        var response = req.CreateResponse(HttpStatusCode.Created);
        await response.WriteAsJsonAsync(new TenantAdminCreatedResponse { Admin = newAdmin });
        return response;
    }

    /// <summary>
    /// DELETE /api/tenants/{tenantId}/admins/{adminUpn}
    /// Removes an admin from a tenant
    /// Accessible by: Global Admins OR Tenant Admins of the same tenant
    /// Note: Cannot remove yourself if you're the last admin
    /// </summary>
    [Function("RemoveTenantAdmin")]
    [Authorize]
    public async Task<HttpResponseData> RemoveTenantAdmin(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "tenants/{tenantId}/admins/{adminUpn}")] HttpRequestData req,
        string tenantId,
        string adminUpn,
        FunctionContext context)
    {
        // Authentication enforced by PolicyEnforcementMiddleware
        var requestCtx = context.GetRequestContext();
        var upn = requestCtx.UserPrincipalName;

        // Check if trying to remove self
        if (adminUpn.Equals(upn, StringComparison.OrdinalIgnoreCase))
        {
            // Check if this is the last Admin-role member (only for non-Global-Admins)
            if (!requestCtx.IsGlobalAdmin)
            {
                var members = await _tenantAdminsService.GetTenantAdminsAsync(requestCtx.TargetTenantId);
                var adminCount = members.Count(m => m.IsEnabled && (m.Role == null || m.Role == AutopilotMonitor.Shared.Constants.TenantRoles.Admin));
                if (adminCount <= 1)
                {
                    return await req.BadRequestAsync("Cannot remove yourself as the last admin. Please add another admin first.");
                }
            }
        }

        // Remove the admin. A UPN without a row in this tenant is not this tenant's to act on: no audit, no cut.
        if (!await _tenantAdminsService.RemoveTenantAdminAsync(requestCtx.TargetTenantId, adminUpn))
        {
            return await req.NotFoundAsync("Member not found");
        }

        await _maintenanceRepo.LogAuditEntryAsync(
            requestCtx.TargetTenantId,
            "DELETE",
            AuditEntityTypes.TenantAdmin,
            adminUpn,
            upn!
        );

        await EndSelfServiceAssignmentAsync(requestCtx.TargetTenantId, adminUpn, upn!, DelegationSelfService.AssigneeReasons.MemberRemoved);
        await CutLiveStreamsAsync(requestCtx.TargetTenantId, adminUpn);

        _logger.LogInformation($"Tenant Admin removed: {adminUpn} from tenant {requestCtx.TargetTenantId} by {upn}");

        return await req.OkAsync(new MessageResponse { Message = "Tenant Admin removed successfully" });
    }

    /// <summary>
    /// PATCH /api/tenants/{tenantId}/admins/{adminUpn}/disable
    /// Disables an admin for a tenant
    /// Accessible by: Global Admins OR Tenant Admins of the same tenant
    /// </summary>
    [Function("DisableTenantAdmin")]
    [Authorize]
    public async Task<HttpResponseData> DisableTenantAdmin(
        [HttpTrigger(AuthorizationLevel.Anonymous, "patch", Route = "tenants/{tenantId}/admins/{adminUpn}/disable")] HttpRequestData req,
        string tenantId,
        string adminUpn,
        FunctionContext context)
    {
        // Authentication enforced by PolicyEnforcementMiddleware
        var requestCtx = context.GetRequestContext();
        var upn = requestCtx.UserPrincipalName;

        // Disable the admin (404 for a UPN without a row in this tenant, as on remove)
        if (!await _tenantAdminsService.DisableTenantAdminAsync(requestCtx.TargetTenantId, adminUpn))
        {
            return await req.NotFoundAsync("Member not found");
        }

        await _maintenanceRepo.LogAuditEntryAsync(
            requestCtx.TargetTenantId,
            "UPDATE",
            AuditEntityTypes.TenantAdmin,
            adminUpn,
            upn!,
            new Dictionary<string, string> { { "Action", "Disable" } }
        );

        await EndSelfServiceAssignmentAsync(requestCtx.TargetTenantId, adminUpn, upn!, DelegationSelfService.AssigneeReasons.MemberDisabled);
        await CutLiveStreamsAsync(requestCtx.TargetTenantId, adminUpn);

        _logger.LogInformation($"Tenant Admin disabled: {adminUpn} for tenant {requestCtx.TargetTenantId} by {upn}");

        return await req.OkAsync(new MessageResponse { Message = "Tenant Admin disabled successfully" });
    }

    /// <summary>
    /// PATCH /api/tenants/{tenantId}/admins/{adminUpn}/enable
    /// Enables an admin for a tenant
    /// Accessible by: Global Admins OR Tenant Admins of the same tenant
    /// </summary>
    [Function("EnableTenantAdmin")]
    [Authorize]
    public async Task<HttpResponseData> EnableTenantAdmin(
        [HttpTrigger(AuthorizationLevel.Anonymous, "patch", Route = "tenants/{tenantId}/admins/{adminUpn}/enable")] HttpRequestData req,
        string tenantId,
        string adminUpn,
        FunctionContext context)
    {
        // Authentication enforced by PolicyEnforcementMiddleware
        var requestCtx = context.GetRequestContext();
        var upn = requestCtx.UserPrincipalName;

        // Enable the admin (404 for a UPN without a row in this tenant, as on remove)
        if (!await _tenantAdminsService.EnableTenantAdminAsync(requestCtx.TargetTenantId, adminUpn))
        {
            return await req.NotFoundAsync("Member not found");
        }

        await _maintenanceRepo.LogAuditEntryAsync(
            requestCtx.TargetTenantId,
            "UPDATE",
            AuditEntityTypes.TenantAdmin,
            adminUpn,
            upn!,
            new Dictionary<string, string> { { "Action", "Enable" } }
        );

        _logger.LogInformation($"Tenant Admin enabled: {adminUpn} for tenant {requestCtx.TargetTenantId} by {upn}");

        return await req.OkAsync(new MessageResponse { Message = "Tenant Admin enabled successfully" });
    }
    /// <summary>
    /// PATCH /api/tenants/{tenantId}/admins/{adminUpn}/permissions
    /// Updates role and permissions for a tenant member
    /// Accessible by: Global Admins OR Tenant Admins of the same tenant
    /// </summary>
    [Function("UpdateMemberPermissions")]
    [Authorize]
    public async Task<HttpResponseData> UpdateMemberPermissions(
        [HttpTrigger(AuthorizationLevel.Anonymous, "patch", Route = "tenants/{tenantId}/admins/{adminUpn}/permissions")] HttpRequestData req,
        string tenantId,
        string adminUpn,
        FunctionContext context)
    {
        // Authentication enforced by PolicyEnforcementMiddleware
        var requestCtx = context.GetRequestContext();
        var upn = requestCtx.UserPrincipalName;

        var read = await req.ReadAsync<UpdateMemberPermissionsRequest>();
        if (read.Error != null) return read.Error;
        var body = read.Value!;
        if (string.IsNullOrWhiteSpace(body.Role))
        {
            return await req.BadRequestAsync("Role is required");
        }

        // Validate against the allow-list so arbitrary strings never reach storage
        var role = TryCanonicalizeRole(body.Role);
        if (role == null)
        {
            return await req.BadRequestAsync($"Invalid role '{body.Role}'. Valid roles: Admin, Operator, Viewer.");
        }
        if (AutopilotMonitor.Shared.Constants.PrincipalKeys.IsApplication(adminUpn) && role != AutopilotMonitor.Shared.Constants.TenantRoles.Viewer)
        {
            return await req.BadRequestAsync(ApplicationRoleError);
        }

        // Prevent demoting yourself if you're the last Admin
        if (adminUpn.Equals(upn, StringComparison.OrdinalIgnoreCase) && role != AutopilotMonitor.Shared.Constants.TenantRoles.Admin)
        {
            if (!requestCtx.IsGlobalAdmin)
            {
                var members = await _tenantAdminsService.GetTenantAdminsAsync(requestCtx.TargetTenantId);
                var adminCount = members.Count(m => m.IsEnabled && (m.Role == null || m.Role == AutopilotMonitor.Shared.Constants.TenantRoles.Admin));
                if (adminCount <= 1)
                {
                    return await req.BadRequestAsync("Cannot demote yourself as the last admin. Please add another admin first.");
                }
            }
        }

        var updated = await _tenantAdminsService.UpdateMemberPermissionsAsync(requestCtx.TargetTenantId, adminUpn, role, body.CanManageBootstrapTokens);
        if (!updated)
        {
            return await req.NotFoundAsync("Member not found");
        }

        await _maintenanceRepo.LogAuditEntryAsync(
            requestCtx.TargetTenantId,
            "UPDATE",
            AuditEntityTypes.TenantAdmin,
            adminUpn,
            upn!,
            new Dictionary<string, string>
            {
                { "Action", "UpdatePermissions" },
                { "Role", role },
                { "CanManageBootstrapTokens", body.CanManageBootstrapTokens.ToString() }
            }
        );

        // Only Admin holds the admin-tier notify group; any other target role may have lost it.
        if (role != AutopilotMonitor.Shared.Constants.TenantRoles.Admin)
            await CutLiveStreamsAsync(requestCtx.TargetTenantId, adminUpn);

        _logger.LogInformation("Member permissions updated: {AdminUpn} -> role={Role} in tenant {TenantId} by {Upn}", adminUpn, role, requestCtx.TargetTenantId, upn);

        return await req.OkAsync(new MessageResponse { Message = "Member permissions updated successfully" });
    }

    /// <summary>
    /// Validates a requested tenant role against the allow-list (Admin/Operator/Viewer),
    /// matching case-insensitively and canonicalizing to the exact constant casing so only
    /// canonical values are ever persisted. Returns null for anything not in the allow-list.
    /// </summary>
    internal const string ApplicationRoleError =
        "A service principal can only hold the Viewer role (read-only). Grant Operator or Admin to a person instead.";

    internal static string? TryCanonicalizeRole(string role)
    {
        string[] validRoles =
        {
            AutopilotMonitor.Shared.Constants.TenantRoles.Admin,
            AutopilotMonitor.Shared.Constants.TenantRoles.Operator,
            AutopilotMonitor.Shared.Constants.TenantRoles.Viewer
        };
        return validRoles.FirstOrDefault(v => string.Equals(v, role, StringComparison.OrdinalIgnoreCase));
    }
}
