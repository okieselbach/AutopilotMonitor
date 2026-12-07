using System.Net;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Admin;

/// <summary>
/// GlobalAdmin-only management of <b>Tenant Groups</b> — app-internal named bundles of tenants for the
/// delegated-admin ("MSP mode") tier. An operator assigns a delegated UPN to a group instead of to each
/// tenant; the UPN then reads every tenant in the group (resolved by <see cref="DelegatedAdminService"/>).
/// Adding a tenant to the group grants it to all assignees at once.
///
/// Reads are GlobalReadOrAdmin (a read-only Global Reader may audit groups); all mutations are
/// GlobalAdminOnly (enforced by <c>PolicyEnforcementMiddleware</c> via the route catalog), so a delegated
/// caller can never manage groups. ALL mutations go through <see cref="DelegatedAdminService"/> (never the
/// repository directly) so the delegated-scope cache is invalidated in lockstep.
///
/// Audit: access-affecting mutations are logged under the <b>affected managed tenant(s)</b>' trail (so the
/// customer sees "who can read my tenant" / "access removed"); the group appears there under its customer-facing
/// name (<see cref="DelegationSelfService.CustomerNameOf"/>), never its internal name. Group create/rename/label
/// carry no access change — they are logged operationally only (no AuditLogs partition).
///
/// A tenant's self-service group (<see cref="Constants.TenantGroupIds"/>) keeps the self-service assignee rule
/// even here: a Global Admin assigns only enabled members of the owning tenant, read-only, bound to it as home.
/// </summary>
public class TenantGroupManagementFunction
{
    private readonly ILogger<TenantGroupManagementFunction> _logger;
    private readonly DelegatedAdminService _delegatedAdminService;
    private readonly AdminIdentityResolver _identityResolver;
    private readonly IMaintenanceRepository _maintenanceRepo;
    private readonly LiveStreamRevoker _streams;
    private readonly DelegatedSlotService _slots;
    private readonly ProConferralService _proConferral;
    private readonly ISelfServiceAssignees _selfServiceAssignees;

    private const string AuditEntity = AuditEntityTypes.DelegatedGroupAccess;

    public TenantGroupManagementFunction(
        ILogger<TenantGroupManagementFunction> logger,
        DelegatedAdminService delegatedAdminService,
        AdminIdentityResolver identityResolver,
        IMaintenanceRepository maintenanceRepo,
        LiveStreamRevoker streams,
        DelegatedSlotService slots,
        ProConferralService proConferral,
        ISelfServiceAssignees selfServiceAssignees)
    {
        _logger = logger;
        _delegatedAdminService = delegatedAdminService;
        _identityResolver = identityResolver;
        _maintenanceRepo = maintenanceRepo;
        _streams = streams;
        _slots = slots;
        _proConferral = proConferral;
        _selfServiceAssignees = selfServiceAssignees;
    }

    /// <summary>The managing tenant that owns <paramref name="groupId"/> (self-service group), or null for operator groups / unknown groups.</summary>
    private async Task<string?> OwnerOfAsync(string groupId)
    {
        var group = await _delegatedAdminService.GetGroupAsync(groupId);
        return string.IsNullOrWhiteSpace(group?.OwnerTenantId) ? null : group!.OwnerTenantId;
    }

    /// <summary>GET /api/global/tenant-groups — list every group with tenants + assignee count. GlobalReadOrAdmin.</summary>
    [Function("GetTenantGroups")]
    [Authorize]
    public async Task<HttpResponseData> GetTenantGroups(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "global/tenant-groups")] HttpRequestData req)
    {
        var groups = await _delegatedAdminService.GetAllGroupsAsync();
        var response = req.CreateResponse(HttpStatusCode.OK);
        await response.WriteAsJsonAsync(new TenantGroupListResponse { Groups = groups });
        return response;
    }

    /// <summary>POST /api/global/tenant-groups — create a group. GlobalAdminOnly. Body: { "name": "..." }.</summary>
    [Function("CreateTenantGroup")]
    [Authorize]
    public async Task<HttpResponseData> CreateTenantGroup(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "global/tenant-groups")] HttpRequestData req,
        FunctionContext context)
    {
        var currentUpn = context.GetRequestContext().UserPrincipalName;

        var read = await req.ReadAsync<CreateTenantGroupRequest>();
        if (read.Error != null) return read.Error;
        var body = read.Value!;
        if (string.IsNullOrWhiteSpace(body.Name))
            return await Bad(req, "name is required");

        var groupId = await _delegatedAdminService.CreateGroupAsync(body.Name, currentUpn ?? "");

        _logger.LogInformation("Tenant group created: {GroupId} '{Name}' by {By}", groupId, body.Name, currentUpn);

        var response = req.CreateResponse(HttpStatusCode.Created);
        await response.WriteAsJsonAsync(new CreateTenantGroupResponse { GroupId = groupId, Name = body.Name.Trim() });
        return response;
    }

    /// <summary>
    /// PATCH /api/global/tenant-groups/{groupId} — rename a group and/or set the customer label of an operator
    /// group. GlobalAdminOnly. Body: { "name"?: "...", "customerLabel"?: "..." } (only the fields to change;
    /// an empty label clears it). Neither has a scope effect; the label only changes how the access is named to
    /// the member tenants (<see cref="DelegationSelfService.CustomerNameOf"/>), so it is logged operationally
    /// like a rename, not audited as an access change.
    /// </summary>
    [Function("UpdateTenantGroup")]
    [Authorize]
    public async Task<HttpResponseData> UpdateTenantGroup(
        [HttpTrigger(AuthorizationLevel.Anonymous, "patch", Route = "global/tenant-groups/{groupId}")] HttpRequestData req,
        string groupId, FunctionContext context)
    {
        var currentUpn = context.GetRequestContext().UserPrincipalName;

        var read = await req.ReadAsync<UpdateTenantGroupRequest>();
        if (read.Error != null) return read.Error;
        var body = read.Value!;
        var validationError = ValidateUpdateRequest(body);
        if (validationError != null)
            return await Bad(req, validationError);

        return await UpdateGroupCoreAsync(groupId, body, currentUpn) switch
        {
            GroupUpdateOutcome.NotFound => await NotFound(req),
            GroupUpdateOutcome.LabelOnOwnedGroup => await req.ConflictAsync(
                "A self-service group has no customer label: its customers see the managing organization's name."),
            _ => await req.OkAsync(new MessageResponse { Message = "Group updated" }),
        };
    }

    /// <summary>Outcome of <see cref="UpdateGroupCoreAsync"/>.</summary>
    internal enum GroupUpdateOutcome { Updated, NotFound, LabelOnOwnedGroup }

    /// <summary>Shape check of a PATCH body (400 message, or null when valid): at least one field, no blank name, a bounded label.</summary>
    internal static string? ValidateUpdateRequest(UpdateTenantGroupRequest body)
    {
        if (body.Name == null && body.CustomerLabel == null)
            return "name or customerLabel is required";
        if (body.Name != null && string.IsNullOrWhiteSpace(body.Name))
            return "name must not be empty";
        if (body.CustomerLabel != null && body.CustomerLabel.Trim().Length > DelegationSelfService.CustomerLabelMaxLength)
            return $"customerLabel must be at most {DelegationSelfService.CustomerLabelMaxLength} characters";
        return null;
    }

    /// <summary>
    /// Testable core of the group update (body already validated). A customer label is refused on an OWNED
    /// (self-service) group — its customers see the managing tenant's name, so a label there would be dead data.
    /// </summary>
    internal async Task<GroupUpdateOutcome> UpdateGroupCoreAsync(string groupId, UpdateTenantGroupRequest body, string? currentUpn)
    {
        if (body.CustomerLabel != null)
        {
            var group = await _delegatedAdminService.GetGroupAsync(groupId);
            if (group == null)
                return GroupUpdateOutcome.NotFound;
            if (!string.IsNullOrWhiteSpace(group.OwnerTenantId))
                return GroupUpdateOutcome.LabelOnOwnedGroup;
        }

        if (!await _delegatedAdminService.UpdateGroupAsync(groupId, body.Name, body.CustomerLabel))
            return GroupUpdateOutcome.NotFound;

        _logger.LogInformation("Tenant group updated: {GroupId} name='{Name}' customerLabel='{CustomerLabel}' by {By}",
            groupId, body.Name, body.CustomerLabel, currentUpn);
        return GroupUpdateOutcome.Updated;
    }

    /// <summary>DELETE /api/global/tenant-groups/{groupId} — delete group + all its assignments. GlobalAdminOnly.</summary>
    [Function("DeleteTenantGroup")]
    [Authorize]
    public async Task<HttpResponseData> DeleteTenantGroup(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "global/tenant-groups/{groupId}")] HttpRequestData req,
        string groupId, FunctionContext context)
    {
        var currentUpn = context.GetRequestContext().UserPrincipalName;
        await DeleteGroupCoreAsync(groupId, currentUpn);

        return await req.OkAsync(new MessageResponse { Message = "Group deleted" });
    }

    /// <summary>
    /// Testable core of the group cascade delete (no HTTP plumbing). Captures tenants + assignees
    /// BEFORE the delete removes them, so the bulk access removal is audited under each affected
    /// tenant and EVERY (former) assignee's live streams are cut — group authorization is join-time
    /// only, so without the kick they keep receiving the managed tenants' telemetry until their
    /// connection drops. Deleting an OWNED group also ends conferred Pro for every member at once,
    /// so each member's retention grace anchor is stamped (the projection leaves no trace by itself).
    /// </summary>
    internal async Task DeleteGroupCoreAsync(string groupId, string? currentUpn)
    {
        var group = await _delegatedAdminService.GetGroupAsync(groupId);
        var assignees = await _delegatedAdminService.GetGroupAssigneesAsync(groupId);
        var owner = string.IsNullOrWhiteSpace(group?.OwnerTenantId) ? null : group!.OwnerTenantId;
        // Read before the delete: it releases the binding of every assignee whose last cross-tenant row this was (D-458).
        var boundTenants = new List<(string Upn, string? TenantId)>();
        foreach (var assignee in assignees)
            boundTenants.Add((assignee.Upn, await _streams.BoundTenantAsync(assignee.Upn)));
        await _delegatedAdminService.DeleteGroupAsync(groupId);

        foreach (var (upn, tenantId) in boundTenants)
            await _streams.CutAsync(tenantId, upn);

        // The portal hides Delete for owned groups, but the route accepts any group id — without the
        // anchor a member that raised its retention under Pro (MSP) would be clamped to the Community
        // cap at the next sweep instead of getting the grace period.
        if (owner != null)
        {
            foreach (var member in group!.TenantIds)
            {
                if (string.Equals(member, owner, StringComparison.OrdinalIgnoreCase))
                    continue;
                await _proConferral.RecordLossAsync(member, owner, "group-deleted");
            }
        }

        if (group != null && group.AssigneeCount > 0)
        {
            await AuditPerTenantAsync(group.TenantIds, "DELETE", "*", currentUpn,
                new Dictionary<string, string>
                {
                    { "Group", DelegationSelfService.CustomerNameOf(group) },
                    { "GroupId", groupId },
                    { "Reason", "group-deleted" },
                    { "AssigneeCount", group.AssigneeCount.ToString() },
                });
        }

        _logger.LogInformation("Tenant group deleted: {GroupId} by {By}", groupId, currentUpn);
    }

    /// <summary>POST /api/global/tenant-groups/{groupId}/tenants — add a tenant. GlobalAdminOnly. Body: { "tenantId": "&lt;guid&gt;" }.</summary>
    [Function("AddTenantToGroup")]
    [Authorize]
    public async Task<HttpResponseData> AddTenantToGroup(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "global/tenant-groups/{groupId}/tenants")] HttpRequestData req,
        string groupId, FunctionContext context)
    {
        var currentUpn = context.GetRequestContext().UserPrincipalName;

        var read = await req.ReadAsync<AddGroupTenantRequest>();
        if (read.Error != null) return read.Error;
        var body = read.Value!;
        if (string.IsNullOrWhiteSpace(body.TenantId) || !Guid.TryParse(body.TenantId, out _))
            return await Bad(req, "a valid tenantId (GUID) is required");

        var tenantId = body.TenantId.ToLowerInvariant();
        // Every current assignee's HOME tenant gains this tenant — each must have a free slot (fresh read).
        var assignees = await _delegatedAdminService.GetGroupAssigneesAsync(groupId);
        var violation = await _slots.CheckAddTenantToGroupAsync(assignees.Select(a => a.Upn), tenantId);
        if (violation != null)
            return await DelegatedSlotResponses.ConflictAsync(req, violation);

        // The service refuses to add to a non-existent group (no ghost from a lone membership row).
        var added = await _delegatedAdminService.AddTenantToGroupAsync(groupId, tenantId);
        if (!added)
            return await NotFound(req);

        foreach (var home in await _slots.ResolveHomeTenantsAsync(assignees.Select(a => a.Upn)))
            _slots.Invalidate(home);
        // An OWNED (self-service) group confers Pro on its members — drop the projection caches now.
        if (await OwnerOfAsync(groupId) != null)
            await _proConferral.NotifyDelegationChangedAsync(tenantId);

        // Every current assignee just gained access to this tenant — audit under that tenant per assignee.
        foreach (var assignee in assignees)
        {
            await _maintenanceRepo.LogAuditEntryAsync(
                tenantId, "CREATE", AuditEntity, assignee.Upn, currentUpn ?? "",
                new Dictionary<string, string> { { "GroupId", groupId }, { "Reason", "tenant-added-to-group" } });
        }

        _logger.LogInformation("Tenant {TenantId} added to group {GroupId} by {By}", tenantId, groupId, currentUpn);

        return await req.OkAsync(new MessageResponse { Message = "Tenant added to group" });
    }

    /// <summary>DELETE /api/global/tenant-groups/{groupId}/tenants/{tenantId} — remove a tenant. GlobalAdminOnly.</summary>
    [Function("RemoveTenantFromGroup")]
    [Authorize]
    public async Task<HttpResponseData> RemoveTenantFromGroup(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "global/tenant-groups/{groupId}/tenants/{tenantId}")] HttpRequestData req,
        string groupId, string tenantId, FunctionContext context)
    {
        var currentUpn = context.GetRequestContext().UserPrincipalName;
        var normalizedTenantId = tenantId.ToLowerInvariant();

        // Snapshot assignees BEFORE the removal so we can audit each one's lost access under this tenant.
        var assignees = await _delegatedAdminService.GetGroupAssigneesAsync(groupId);
        var owner = await OwnerOfAsync(groupId);
        // The service returns false when the group doesn't exist or the tenant isn't a member — so a typo
        // can't 200 and write false "access removed" audit rows. Only audit after a real removal.
        var removed = await _delegatedAdminService.RemoveTenantFromGroupAsync(groupId, normalizedTenantId);
        if (!removed)
            return await NotFound(req);

        // Leaving an OWNED (self-service) group ends conferred Pro — stamp the tenant's retention grace anchor.
        if (owner != null)
            await _proConferral.RecordLossAsync(normalizedTenantId, owner, "tenant-removed-from-group");

        foreach (var assignee in assignees)
        {
            await _maintenanceRepo.LogAuditEntryAsync(
                normalizedTenantId, "DELETE", AuditEntity, assignee.Upn, currentUpn ?? "",
                new Dictionary<string, string> { { "GroupId", groupId }, { "Reason", "tenant-removed-from-group" } });
            // Enforcement: cut already-joined live streams for the tenant that just left the group.
            // Coarse by design (connection close, see LiveStreamRevoker) — still-authorized
            // streams recover automatically via the client's reconnect + re-join. The assignee keeps
            // the group, so the binding stays and can be read after the removal.
            await _streams.CutAsync(await _streams.BoundTenantAsync(assignee.Upn), assignee.Upn);
        }

        _logger.LogInformation("Tenant {TenantId} removed from group {GroupId} by {By}", normalizedTenantId, groupId, currentUpn);

        return await req.OkAsync(new MessageResponse { Message = "Tenant removed from group" });
    }

    /// <summary>
    /// POST /api/global/tenant-groups/{groupId}/assignees — assign a UPN to the group. GlobalAdminOnly.
    /// Body: { "upn": "user@domain.com", "role": "DelegatedReader" | "DelegatedAdmin",
    ///         "homeTenantId": "&lt;optional override&gt;", "objectId": "&lt;optional&gt;" }.
    /// The UPN is bound in the tenant Microsoft Entra names for its domain: 409 when Entra names another tenant
    /// than the stated one, or none, 502 when it does not answer, 409 if the UPN is already bound elsewhere
    /// (rebind explicitly via global/identity-bindings). A tenant's self-service group takes only enabled members of
    /// its owner, read-only and bound to the owner (<see cref="AssignToOwnedGroupCoreAsync"/>).
    /// </summary>
    [Function("AssignTenantGroup")]
    [Authorize]
    public async Task<HttpResponseData> AssignTenantGroup(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "global/tenant-groups/{groupId}/assignees")] HttpRequestData req,
        string groupId, FunctionContext context)
    {
        var currentUpn = context.GetRequestContext().UserPrincipalName;

        var read = await req.ReadAsync<AssignGroupRequest>();
        if (read.Error != null) return read.Error;
        var validationError = ValidateAssignRequest(read.Value!, out var upn, out var role);
        if (validationError != null)
            return await Bad(req, validationError);
        var body = read.Value!;

        // Guard against assigning to a non-existent group (would create an orphan assignment row).
        var group = await _delegatedAdminService.GetGroupAsync(groupId);
        if (group == null)
            return await NotFound(req);

        var owner = Constants.TenantGroupIds.OwnerOf(group.GroupId);
        if (owner != null)
        {
            var failure = await AssignToOwnedGroupCoreAsync(owner, upn, role, body.HomeTenantId, body.ObjectId, currentUpn);
            return failure == null
                ? await req.CreatedAsync(Assigned(owner))
                : await DelegationSelfServiceFunction.FailAsync(req, failure);
        }

        var resolution = await _identityResolver.ResolveForGrantAsync(upn, body.HomeTenantId, body.ObjectId);
        if (!resolution.Binds(out var identity, out var refusal))
            return await IdentityBindingRules.RefusedAsync(req, upn, refusal);

        // Slot limit of the assignee's HOME tenant: the whole group's tenant set must fit (fresh read).
        var violation = await _slots.CheckAsync(identity.TenantId, group.TenantIds);
        if (violation != null)
            return await DelegatedSlotResponses.ConflictAsync(req, violation);

        // The service re-checks existence (covers a delete racing this assign) — skip the audit if it no-ops.
        bool assigned;
        try
        {
            assigned = await _delegatedAdminService.AssignGroupAsync(
                upn, groupId, role, true, currentUpn ?? "", identity.TenantId, identity.ObjectId, identity.SignIn);
        }
        catch (IdentityBindingConflictException ex)
        {
            return await req.ConflictAsync(ex.Message);
        }
        if (!assigned)
            return await NotFound(req);
        _slots.Invalidate(identity.TenantId);

        // The UPN just gained read access to every tenant in the group — audit under each.
        await AuditPerTenantAsync(group.TenantIds, "CREATE", upn, currentUpn,
            new Dictionary<string, string>
            {
                { "Group", DelegationSelfService.CustomerNameOf(group) },
                { "GroupId", groupId },
                { "Role", role },
                { "Reason", DelegationSelfService.AssigneeReasons.GroupAssigned },
                { "HomeTenantId", identity.TenantId },
            });

        _logger.LogInformation("Group {GroupId} assigned to {Upn} ({Role}) by {By}", groupId, upn, role, currentUpn);

        return await req.CreatedAsync(Assigned(identity.TenantId));
    }

    private static AssignGroupResponse Assigned(string homeTenantId)
        => new() { Message = "Assigned to group", HomeTenantId = homeTenantId };

    /// <summary>
    /// Testable core of a Global Admin assignment into a tenant's self-service group. The self-service assignee rule
    /// applies (<see cref="ISelfServiceAssignees.AssignMemberAsync"/>): an enabled member of the owning tenant, bound to
    /// it as home, read-only. The group's tenants already occupy the owner's slots, so no slot check. Null on success.
    /// </summary>
    internal async Task<DelegationFailure?> AssignToOwnedGroupCoreAsync(
        string ownerTenantId, string upn, string role, string? homeTenantId, string? objectId, string? currentUpn)
    {
        if (role != Constants.DelegatedRoles.DelegatedReader)
            return new DelegationFailure(400, Constants.ApiErrorCodes.BadRequest,
                $"A self-service group grants read-only access; role must be '{Constants.DelegatedRoles.DelegatedReader}'.");
        if (!string.IsNullOrWhiteSpace(objectId)
            || (!string.IsNullOrWhiteSpace(homeTenantId) && !string.Equals(homeTenantId, ownerTenantId, StringComparison.OrdinalIgnoreCase)))
            return new DelegationFailure(400, Constants.ApiErrorCodes.BadRequest,
                "Assignees of a self-service group are members of the owning tenant and are bound to it; omit homeTenantId and objectId.");

        var result = await _selfServiceAssignees.AssignMemberAsync(ownerTenantId, upn, currentUpn ?? "", DelegationSelfService.AssigneeReasons.GroupAssigned);
        if (!result.Ok)
            return result.Failure;

        _logger.LogInformation("Self-service group of {OwnerTenantId} assigned to {Upn} by {By}", ownerTenantId, upn, currentUpn);
        return null;
    }

    /// <summary>DELETE /api/global/tenant-groups/{groupId}/assignees/{upn} — unassign a UPN. GlobalAdminOnly.</summary>
    [Function("UnassignTenantGroup")]
    [Authorize]
    public async Task<HttpResponseData> UnassignTenantGroup(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "global/tenant-groups/{groupId}/assignees/{upn}")] HttpRequestData req,
        string groupId, string upn, FunctionContext context)
    {
        var currentUpn = context.GetRequestContext().UserPrincipalName;
        var unassigned = await UnassignCoreAsync(groupId, upn, currentUpn);
        if (!unassigned)
            return await NotFound(req);

        return await req.OkAsync(new MessageResponse { Message = "Unassigned from group" });
    }

    /// <summary>
    /// Testable core of the unassign flow (no HTTP plumbing). Returns false when the UPN was not
    /// actually assigned (caller 404s) — so a mistyped UPN can't 200 and write false "access removed"
    /// audit rows, and no disconnect fires. On a real unassign cuts the UPN's already-joined live
    /// streams (join-time-only authz) and audits the lost access under each of the group's tenants.
    /// </summary>
    internal async Task<bool> UnassignCoreAsync(string groupId, string upn, string? currentUpn)
    {
        var normalizedUpn = upn.ToLowerInvariant();

        // Read the group's tenants (unchanged by unassign) so we can audit the UPN's lost access per tenant.
        var group = await _delegatedAdminService.GetGroupAsync(groupId);
        // Read before the unassign: unassigning the UPN's last cross-tenant row releases its binding (D-458).
        var boundTenant = await _streams.BoundTenantAsync(normalizedUpn);
        var unassigned = await _delegatedAdminService.UnassignGroupAsync(normalizedUpn, groupId);
        if (!unassigned)
            return false;

        await _streams.CutAsync(boundTenant, normalizedUpn);

        if (group != null)
        {
            await AuditPerTenantAsync(group.TenantIds, "DELETE", normalizedUpn, currentUpn,
                new Dictionary<string, string>
                {
                    { "Group", DelegationSelfService.CustomerNameOf(group) },
                    { "GroupId", groupId },
                    { "Reason", DelegationSelfService.AssigneeReasons.GroupUnassigned },
                });
        }

        _logger.LogInformation("Group {GroupId} unassigned from {Upn} by {By}", groupId, normalizedUpn, currentUpn);
        return true;
    }

    /// <summary>Logs one audit entry per tenant (the customer-visible "who can read my tenant" trail).</summary>
    private async Task AuditPerTenantAsync(
        IEnumerable<string> tenantIds, string action, string entityId, string? performedBy, Dictionary<string, string> details)
    {
        foreach (var tenantId in tenantIds)
        {
            await _maintenanceRepo.LogAuditEntryAsync(
                tenantId.ToLowerInvariant(), action, AuditEntity, entityId, performedBy ?? "", details);
        }
    }

    /// <summary>
    /// Pure assign-request validation (testable seam), run before the operator and the self-service branch part.
    /// Returns the 400 error message, or null when valid — then <paramref name="upn"/> carries the UPN as stored
    /// (<see cref="UpnInput"/>, D-461) and <paramref name="role"/> the effective role. Fail-closed role handling,
    /// mirroring the delegated grant: default to least privilege, reject unknowns.
    /// </summary>
    internal static string? ValidateAssignRequest(AssignGroupRequest body, out string upn, out string role)
    {
        role = Constants.DelegatedRoles.DelegatedReader;

        var upnError = UpnInput.Normalize(body.Upn, out upn);
        if (upnError != null)
            return upnError;

        if (!string.IsNullOrWhiteSpace(body.Role))
            role = body.Role;
        if (role != Constants.DelegatedRoles.DelegatedReader && role != Constants.DelegatedRoles.DelegatedAdmin)
            return $"role must be '{Constants.DelegatedRoles.DelegatedReader}' or '{Constants.DelegatedRoles.DelegatedAdmin}'";

        return IdentityBindingRules.ValidateOptional(body.HomeTenantId, body.ObjectId);
    }

    private static async Task<HttpResponseData> Bad(HttpRequestData req, string error)
    {
        return await req.BadRequestAsync(error);
    }

    private static async Task<HttpResponseData> NotFound(HttpRequestData req)
    {
        return await req.NotFoundAsync("Group not found");
    }
}
