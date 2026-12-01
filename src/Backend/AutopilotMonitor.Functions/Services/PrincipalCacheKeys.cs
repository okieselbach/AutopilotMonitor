using Microsoft.Extensions.Caching.Memory;

namespace AutopilotMonitor.Functions.Services;

/// <summary>
/// The per-instance cache keys that hold one principal's role state (D-130: at most 30 s, so other instances follow
/// within that window). The services build their keys here, so a writer that changes a principal's rows outside those
/// services (the UPN-change move, D-456) forgets all of them at once instead of knowing each format. Keys ignore the
/// letter case of the principal key and the tenant id.
/// </summary>
internal static class PrincipalCacheKeys
{
    public static string MemberState(string tenantId, string principalKey) => $"tenant-member-state:{Lower(tenantId)}:{Lower(principalKey)}";

    public static string GlobalRole(string principalKey) => $"global-role:{Lower(principalKey)}";

    public static string IdentityBinding(string principalKey) => $"identity-binding:{Lower(principalKey)}";

    public static string DelegatedScope(string principalKey) => $"delegated-scope:{Lower(principalKey)}";

    public static string McpUser(string principalKey) => $"mcp-user:{Lower(principalKey)}";

    /// <summary>
    /// Forgets everything this instance caches about <paramref name="principalKey"/>: its member state in
    /// <paramref name="tenantId"/>, its global role, identity binding, delegated scope and MCP state.
    /// </summary>
    public static void Forget(IMemoryCache cache, string tenantId, string principalKey)
    {
        cache.Remove(MemberState(tenantId, principalKey));
        cache.Remove(GlobalRole(principalKey));
        cache.Remove(IdentityBinding(principalKey));
        cache.Remove(DelegatedScope(principalKey));
        cache.Remove(McpUser(principalKey));
    }

    private static string Lower(string value) => value.ToLowerInvariant();
}
