using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services;

/// <summary>
/// Cuts the live SignalR streams of a revoked grant. A connection is negotiated under its caller's sign-in tenant
/// plus principal key (<see cref="Helpers.SignalRGroupHelper.UserId"/>), and every grant resolves under exactly one
/// such tenant, so each cut names it: a tenant membership (and a self-service delegation, which resolves only under
/// its owner — see <see cref="DelegatedAdminService"/>) that tenant; a platform role or an operator-granted
/// delegation the tenant of the UPN's identity binding, read with <see cref="BoundTenantAsync"/> before the revoke.
/// An action in one tenant therefore never reaches the same UPN signed in to another. The one caller of
/// <see cref="ISignalRNotificationService.DisconnectUserAsync"/>.
/// </summary>
public class LiveStreamRevoker
{
    private readonly ISignalRNotificationService _signalR;
    private readonly AdminIdentityBindingService _bindings;
    private readonly ILogger<LiveStreamRevoker> _logger;

    public LiveStreamRevoker(ISignalRNotificationService signalR, AdminIdentityBindingService bindings, ILogger<LiveStreamRevoker> logger)
    {
        _signalR = signalR;
        _bindings = bindings;
        _logger = logger;
    }

    /// <summary>
    /// Cuts the connections of <paramref name="principalKey"/> signed in to <paramref name="tenantId"/>; a null tenant
    /// (from <see cref="BoundTenantAsync"/>: no binding, or its read failed) cuts nothing.
    /// </summary>
    public Task CutAsync(string? tenantId, string principalKey)
        => tenantId == null ? Task.CompletedTask : _signalR.DisconnectUserAsync(tenantId, principalKey);

    /// <summary>
    /// The tenant a platform role or operator-granted delegation of <paramref name="principalKey"/> is exercised under:
    /// the tenant of its identity binding, the only tenant such a grant resolves under. Read it BEFORE the revoke and
    /// hand it to <see cref="CutAsync"/> after: revoking the UPN's last cross-tenant row releases the binding (D-458),
    /// and afterwards nothing names the tenant. Null without a binding (the grant never resolved, so no connection holds
    /// its groups) or when the read fails: logged, and the revoke goes on, fail-soft like the cut itself.
    /// </summary>
    public async Task<string?> BoundTenantAsync(string principalKey)
    {
        try
        {
            return (await _bindings.GetAsync(principalKey))?.TenantId;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Reading the identity binding of {Upn} failed — its live streams will not be cut", principalKey);
            return null;
        }
    }
}
