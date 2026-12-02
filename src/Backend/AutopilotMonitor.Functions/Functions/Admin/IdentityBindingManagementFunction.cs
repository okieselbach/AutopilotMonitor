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
/// re-pins). Replacing a binding cuts the live streams signed in under the previous one.
///
/// Reads are GlobalReadOrAdmin; the mutation is GlobalAdminOnly (route catalog). Audited under the binding's
/// HOME tenant with entity <c>AdminIdentityBinding</c>.
/// </summary>
public class IdentityBindingManagementFunction
{
    private readonly ILogger<IdentityBindingManagementFunction> _logger;
    private readonly AdminIdentityBindingService _bindings;
    private readonly IMaintenanceRepository _maintenanceRepo;
    private readonly LiveStreamRevoker _streams;

    private const string AuditEntity = AuditEntityTypes.AdminIdentityBinding;

    public IdentityBindingManagementFunction(
        ILogger<IdentityBindingManagementFunction> logger,
        AdminIdentityBindingService bindings,
        IMaintenanceRepository maintenanceRepo,
        LiveStreamRevoker streams)
    {
        _logger = logger;
        _bindings = bindings;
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
    /// objectId clears any pinned object id (re-pinned on the next sign-in from the home tenant).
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

        var binding = await _bindings.RebindAsync(upn, body!.HomeTenantId!, body.ObjectId, currentUpn ?? "");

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

/// <summary>The shared validator/resolver for the binding fields every grant carries (<see cref="IdentityBindingRequest"/> is the Shared body DTO).</summary>
public static class IdentityBindingRules
{
    /// <summary>
    /// The identity a grant binds: the operator-supplied home tenant when present, otherwise the resolver's. Returns null
    /// when neither yields a home tenant — the endpoint answers 422 <see cref="HomeTenantUnresolvedCode"/> and the UI
    /// offers a tenant picker. Only an operator-supplied object id may pin. The newest sign-in under the UPN from the home
    /// tenant, possibly a previous holder of the name, travels as a hint that can refuse but never pin (D-458), whichever
    /// way the home tenant was found.
    /// </summary>
    public static async Task<GrantIdentity?> ResolveForGrantAsync(
        AdminIdentityResolver resolver, string upn, string? homeTenantId, string? objectId)
    {
        objectId = string.IsNullOrWhiteSpace(objectId) ? null : objectId;
        if (!string.IsNullOrWhiteSpace(homeTenantId))
            return new GrantIdentity(homeTenantId, objectId, await resolver.SignInHintAsync(upn, homeTenantId));

        var resolved = await resolver.ResolveAsync(upn);
        return resolved == null ? null : new GrantIdentity(resolved.TenantId, objectId, resolved.SignIn);
    }

    /// <summary>Returns the 400 message, or null when the fields are valid (home tenant = GUID required; object id = GUID or absent).</summary>
    public static string? Validate(string? homeTenantId, string? objectId)
    {
        if (string.IsNullOrWhiteSpace(homeTenantId))
            return "a valid homeTenantId (GUID — the Entra tenant the person signs in from) is required";
        return ValidateOptional(homeTenantId, objectId);
    }

    /// <summary>
    /// Grant-time variant: the home tenant MAY be absent (the backend resolves it from sign-in history or the
    /// UPN domain — see <see cref="AdminIdentityResolver"/>); when supplied it must be a GUID, as must the object id.
    /// </summary>
    public static string? ValidateOptional(string? homeTenantId, string? objectId)
    {
        if (!string.IsNullOrWhiteSpace(homeTenantId) && !Guid.TryParse(homeTenantId, out _))
            return "homeTenantId must be a GUID (the Entra tenant the person signs in from) when supplied";
        if (!string.IsNullOrWhiteSpace(objectId) && !Guid.TryParse(objectId, out _))
            return "objectId must be a GUID (the person's Entra object id) when supplied";
        return null;
    }

    /// <summary>Error code the grant endpoints return (HTTP 422) when the home tenant could not be resolved automatically.</summary>
    public const string HomeTenantUnresolvedCode = AutopilotMonitor.Shared.Constants.ApiErrorCodes.HomeTenantUnresolved;
    public const string HomeTenantUnresolvedMessage =
        "The person's home tenant could not be resolved automatically (no previous sign-in, and the UPN domain does not belong to an onboarded tenant). Select the tenant they sign in from.";
}

/// <summary>
/// The identity a grant binds (D-458): the home tenant, the object id the operator supplied (the only one that may pin),
/// and the newest sign-in under the UPN (a hint that can refuse a grant, never pin).
/// </summary>
public sealed record GrantIdentity(string TenantId, string? ObjectId, SignInHint? SignIn);
