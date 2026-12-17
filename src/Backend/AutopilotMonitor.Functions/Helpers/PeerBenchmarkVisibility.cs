using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Helpers;

/// <summary>
/// Who sees the peer benchmark: the platform switch
/// (<see cref="AdminConfiguration.PeerBenchmarkVisibleToTenants"/>) is on or the caller is a Global
/// Admin, and the tenant is not excluded (<see cref="TenantConfiguration.PeerBenchmarkExcluded"/>,
/// which binds Global Admins too). One rule for the route, the feature flags and the session's
/// group, so no surface shows what another one hides. Callers read the exclusion from the tenant's
/// configuration, whose writers drop every cached copy, so it applies at once.
/// </summary>
public static class PeerBenchmarkVisibility
{
    public static bool IsVisible(bool visibleToTenants, bool callerIsGlobalAdmin, TenantConfiguration tenant)
        => !tenant.PeerBenchmarkExcluded && (visibleToTenants || callerIsGlobalAdmin);
}
