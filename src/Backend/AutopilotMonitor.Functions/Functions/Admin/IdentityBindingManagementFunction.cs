using System.Net;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Admin;

/// <summary>
/// GlobalAdmin management of <b>admin identity bindings</b> — the immutable Entra identity (home tenant id +
/// object id) behind every UPN that holds a cross-tenant role (GlobalAdmins, DelegatedAdmins, TenantGroupAssignments).
/// Grants create a binding implicitly and REFUSE to overwrite one (409), and the removal of a UPN's last role deletes it
/// (D-458): a binding lives exactly as long as its roles. This surface is the explicit, audited path for the two
/// legitimate changes of an existing binding: re-homing a UPN in another tenant, and re-pinning the object id after the
/// UPN was re-assigned to a new account (PUT without objectId clears the pin so the next sign-in from the bound tenant
/// re-pins). A person's binding without an object id only goes to the tenant Microsoft Entra names for the name's
/// domain (<see cref="AdminIdentityResolver.HomeTenantAsync"/>). Replacing a binding cuts the live streams signed in
/// under the previous one.
///
/// Reads are GlobalReadOrAdmin; the mutation is GlobalAdminOnly (route catalog). Audited under the binding's
/// HOME tenant with entity <c>AdminIdentityBinding</c>.
/// </summary>
public class IdentityBindingManagementFunction
{
    private readonly ILogger<IdentityBindingManagementFunction> _logger;
    private readonly AdminIdentityBindingService _bindings;
    private readonly AdminIdentityResolver _identityResolver;
    private readonly IMaintenanceRepository _maintenanceRepo;
    private readonly LiveStreamRevoker _streams;

    private const string AuditEntity = AuditEntityTypes.AdminIdentityBinding;

    public IdentityBindingManagementFunction(
        ILogger<IdentityBindingManagementFunction> logger,
        AdminIdentityBindingService bindings,
        AdminIdentityResolver identityResolver,
        IMaintenanceRepository maintenanceRepo,
        LiveStreamRevoker streams)
    {
        _logger = logger;
        _bindings = bindings;
        _identityResolver = identityResolver;
        _maintenanceRepo = maintenanceRepo;
        _streams = streams;
    }

    /// <summary>GET /api/global/identity-bindings — every binding. GlobalReadOrAdmin.</summary>
    [Function("GetIdentityBindings")]
    [Authorize]
    public async Task<HttpResponseData> GetIdentityBindings(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "global/identity-bindings")] HttpRequestData req)
    {
        var bindings = await _bindings.GetAllAsync();
        var response = req.CreateResponse(HttpStatusCode.OK);
        await response.WriteAsJsonAsync(new IdentityBindingListResponse { Bindings = bindings });
        return response;
    }

    /// <summary>
    /// PUT /api/global/identity-bindings/{upn} — REPLACE an existing binding; 404 when the UPN has none (a grant creates
    /// it). GlobalAdminOnly. Body: { "homeTenantId": "&lt;GUID&gt;", "objectId": "&lt;GUID, optional&gt;" }. Omitting
    /// objectId clears any pinned object id (re-pinned on the next sign-in from the home tenant); the tenant must then
    /// be the one Microsoft Entra names for the name's domain: 409 when it names another or none, 502 when it does not
    /// answer. 400 when the stored object id is sent along with another tenant. The route value is the stored key as
    /// it is, so a key from before the name check stays manageable (D-461).
    /// </summary>
    [Function("PutIdentityBinding")]
    [Authorize]
    public async Task<HttpResponseData> PutIdentityBinding(
        [HttpTrigger(AuthorizationLevel.Anonymous, "put", Route = "global/identity-bindings/{upn}")] HttpRequestData req,
        string upn, FunctionContext context)
    {
        var currentUpn = context.GetRequestContext().UserPrincipalName;
        upn = upn.ToLowerInvariant();

        var read = await req.ReadAsync<IdentityBindingRequest>();
        if (read.Error != null) return read.Error;
        var body = read.Value!;
        var error = IdentityBindingRules.Validate(body.HomeTenantId, body.ObjectId);
        if (error != null)
            return await Bad(req, error);

        // A binding lives exactly as long as its roles (D-458): one without roles would be a leftover from the start.
        var previous = await _bindings.GetAsync(upn);
        if (previous == null)
            return await req.NotFoundAsync("This UPN has no identity binding; granting it a role creates one");

        if (IdentityBindingRules.MovesStoredAccount(previous, body.HomeTenantId, body.ObjectId))
            return await Bad(req, IdentityBindingRules.StoredAccountInOtherTenantMessage);
        var resolution = await _identityResolver.HomeTenantAsync(upn, body.HomeTenantId, body.ObjectId);
        if (!resolution.Binds(out var identity, out var refusal))
            return await IdentityBindingRules.RefusedAsync(req, upn, refusal);

        var binding = await _bindings.RebindAsync(upn, identity.TenantId, identity.ObjectId, currentUpn ?? "");

        var details = new Dictionary<string, string>
        {
            { "HomeTenantId", binding.TenantId },
            { "ObjectId", binding.IsObjectIdPinned ? binding.ObjectId : "(unpinned)" },
            { "PreviousHomeTenantId", previous.TenantId },
            { "PreviousObjectId", previous.IsObjectIdPinned ? previous.ObjectId : "(unpinned)" },
        };
        await _maintenanceRepo.LogAuditEntryAsync(binding.TenantId, "UPDATE", AuditEntity, upn, currentUpn ?? "", details);
        // Warning on purpose: every rebind is a security-relevant, operator-initiated identity change.
        _logger.LogWarning("[IdentityBinding] Replaced binding for {Upn}: tenant {TenantId}, objectId {ObjectId} by {By}",
            upn, binding.TenantId, binding.IsObjectIdPinned ? binding.ObjectId : "(unpinned)", currentUpn);

        // Every platform and delegated grant of the UPN resolved under the previous binding: cut those
        // connections, so their re-join meets the new one.
        await _streams.CutAsync(previous.TenantId, upn);

        var response = req.CreateResponse(HttpStatusCode.OK);
        await response.WriteAsJsonAsync(new IdentityBindingResponse { Binding = binding });
        return response;
    }

    private static async Task<HttpResponseData> Bad(HttpRequestData req, string error)
    {
        return await req.BadRequestAsync(error);
    }
}

/// <summary>
/// The shared validation of the binding fields every grant carries (<see cref="IdentityBindingRequest"/> is the Shared
/// body DTO) and the one answer to a grant or rebind <see cref="AdminIdentityResolver"/> refused.
/// </summary>
public static class IdentityBindingRules
{
    /// <summary>
    /// Writes why nothing was bound: 409 when Microsoft Entra assigns the name's domain to another tenant than the
    /// stated one or to none, 502 when it gave no answer. These routes are Global Admin only, so the text names
    /// the tenants.
    /// </summary>
    public static Task<HttpResponseData> RefusedAsync(HttpRequestData req, string key, HomeTenantRefusal refusal)
    {
        var (status, code, message) = Refusal(key, refusal);
        return req.ErrorAsync(status, code, message);
    }

    internal static (HttpStatusCode Status, string Code, string Message) Refusal(string key, HomeTenantRefusal refusal)
        => refusal.Reason switch
        {
            HomeTenantRefusalReason.OtherTenant => (HttpStatusCode.Conflict, Constants.ApiErrorCodes.Conflict,
                $"Microsoft Entra assigns the domain of {key} to tenant {refusal.EntraTenantId}, not to {refusal.StatedTenantId}. A name is bound in the tenant its domain belongs to; an account of another tenant needs its tenant id together with its object id."),
            HomeTenantRefusalReason.NoTenant => (HttpStatusCode.Conflict, Constants.ApiErrorCodes.Conflict,
                $"Microsoft Entra knows no tenant for the domain of {key}, so the name cannot be bound. Check the spelling of the domain."),
            _ => (HttpStatusCode.BadGateway, Constants.ApiErrorCodes.UpstreamError,
                $"Microsoft Entra did not answer which tenant {key} belongs to, so nothing was changed. Try again in a moment."),
        };

    /// <summary>
    /// True when a rebind names another tenant together with the object id the binding is pinned to. That id names
    /// the account in the previous tenant; sent along it would pass as an account stated in full and skip the
    /// question to Entra.
    /// </summary>
    public static bool MovesStoredAccount(AdminIdentityBinding previous, string? homeTenantId, string? objectId)
        => previous.IsObjectIdPinned
           && AdminIdentityResolver.CanonicalId(objectId) == AdminIdentityResolver.CanonicalId(previous.ObjectId)
           && AdminIdentityResolver.CanonicalId(homeTenantId) != AdminIdentityResolver.CanonicalId(previous.TenantId);

    public const string StoredAccountInOtherTenantMessage =
        "The object id belongs to the account in the tenant this name is bound to now. To move the binding to another tenant, leave the object id empty or state the object id of the account in that tenant.";

    /// <summary>Returns the 400 message, or null when the fields are valid (home tenant = GUID required; object id = GUID or absent).</summary>
    public static string? Validate(string? homeTenantId, string? objectId)
    {
        if (string.IsNullOrWhiteSpace(homeTenantId))
            return "a valid homeTenantId (GUID — the Entra tenant the person signs in from) is required";
        return ValidateOptional(homeTenantId, objectId);
    }

    /// <summary>
    /// Grant-time variant: the home tenant MAY be absent (it is then the tenant Microsoft Entra names for the name's
    /// domain, see <see cref="AdminIdentityResolver"/>); when supplied it must be a GUID, as must the object id.
    /// </summary>
    public static string? ValidateOptional(string? homeTenantId, string? objectId)
    {
        if (!string.IsNullOrWhiteSpace(homeTenantId) && !Guid.TryParse(homeTenantId, out _))
            return "homeTenantId must be a GUID (the Entra tenant the person signs in from) when supplied";
        if (!string.IsNullOrWhiteSpace(objectId) && !Guid.TryParse(objectId, out _))
            return "objectId must be a GUID (the person's Entra object id) when supplied";
        return null;
    }
}
