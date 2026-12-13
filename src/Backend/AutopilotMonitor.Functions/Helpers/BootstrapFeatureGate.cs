using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using Microsoft.Azure.Functions.Worker.Http;

namespace AutopilotMonitor.Functions.Helpers;

/// <summary>
/// The feature switch in front of every bootstrap route (Pro plan, or the per-tenant flag). A "no"
/// is confirmed against the stored row first (<see cref="TenantConfigurationService.ConfirmBeforeRefusalAsync"/>):
/// the cached copy can predate the plan change that enabled the feature, and a tenant that has just
/// become Pro creates and uses its first code at once. False for an unknown tenant.
/// </summary>
internal static class BootstrapFeatureGate
{
    public static async Task<bool> IsEnabledAsync(TenantConfigurationService configService, string tenantId)
    {
        var (config, exists) = await configService.TryGetConfigurationAsync(tenantId);
        if (!exists)
            return false;
        if (TenantEntitlementService.IsBootstrapEnabled(config, DateTime.UtcNow))
            return true;

        var stored = await configService.ConfirmBeforeRefusalAsync(tenantId);
        return stored != null && TenantEntitlementService.IsBootstrapEnabled(stored, DateTime.UtcNow);
    }

    /// <summary>
    /// The switch for a handler that serves a certificate route and its bootstrap twin: true only
    /// for a request on a bootstrap route of a tenant without the feature. Read from the request
    /// path like the token rule (<see cref="SecurityValidator.IsBootstrapRoute"/>), so the
    /// certificate route never pays the lookup and never answers for the feature.
    /// </summary>
    public static async Task<bool> RefusesAsync(HttpRequestData req, TenantConfigurationService configService, string tenantId)
        => SecurityValidator.IsBootstrapRoute(req) && !await IsEnabledAsync(configService, tenantId);
}
