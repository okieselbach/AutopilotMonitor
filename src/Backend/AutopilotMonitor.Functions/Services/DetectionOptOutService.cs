using System.Globalization;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Shared.Pagination;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;

namespace AutopilotMonitor.Functions.Services;

/// <summary>
/// Detection-improvement opt-out (DPA purpose 4): a tenant that withdrew the instruction is left out of every
/// platform-role read WITHOUT a tenant filter that returns individual sessions, events or devices. A read that
/// names the tenant (tenantId) or one of its sessions is the support path and stays unfiltered; delegated (MSP)
/// and tenant callers are never affected; aggregates are out of scope. Which route belongs to which class is
/// pinned by DetectionOptOutRouteCoverageTests.
/// </summary>
public sealed class DetectionOptOutService
{
    private static readonly IReadOnlySet<string> None = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly Func<Task<IReadOnlySet<string>>> _snapshot;

    public DetectionOptOutService(TableStorageService storage)
        : this(storage.GetDetectionOptOutTenantIdsCachedAsync)
    {
    }

    /// <summary>Test seam: the opt-out snapshot as a delegate.</summary>
    internal DetectionOptOutService(Func<Task<IReadOnlySet<string>>> snapshot) => _snapshot = snapshot;

    /// <summary>Response header of a platform-role read without a tenant filter: how many opted-out tenants it left out.</summary>
    public const string HiddenTenantsHeader = "X-Detection-OptOut-Hidden-Tenants";

    /// <summary>Response header of a platform-role read that names an opted-out tenant: its data is for that tenant's support case only.</summary>
    public const string SupportOnlyHeader = "X-Detection-OptOut-Support-Only";

    /// <summary>
    /// The tenants this read leaves out: the opt-out snapshot for a platform-role caller without an explicit
    /// tenant filter, otherwise empty. The response tells a platform-role caller how many tenants were left out,
    /// or that the named tenant withdrew the instruction; delegated and tenant callers get neither. Throws when
    /// the snapshot cannot be read, so the read fails closed.
    /// </summary>
    public async Task<IReadOnlySet<string>> HiddenTenantsAsync(HttpRequestData req, string? explicitTenantId)
    {
        if (!req.GetRequestContext().HasGlobalScope) return None;
        var optedOut = await _snapshot().ConfigureAwait(false);
        // Call this before the handler writes its body: a header set after that never reaches the caller.
        var headers = req.FunctionContext.GetHttpContext()?.Response.Headers;
        if (string.IsNullOrWhiteSpace(explicitTenantId))
        {
            if (optedOut.Count > 0 && headers != null)
                headers[HiddenTenantsHeader] = optedOut.Count.ToString(CultureInfo.InvariantCulture);
            return optedOut;
        }
        if (optedOut.Contains(explicitTenantId) && headers != null)
            headers[SupportOnlyHeader] = "true";
        return None;
    }

    /// <summary>True when the tenant withdrew detection-improvement analysis. Throws like <see cref="HiddenTenantsAsync"/>.</summary>
    public async Task<bool> IsOptedOutAsync(string? tenantId)
        => !string.IsNullOrEmpty(tenantId) && (await _snapshot().ConfigureAwait(false)).Contains(tenantId);

    public static bool IsHidden(IReadOnlySet<string>? hidden, string? tenantId)
        => hidden is { Count: > 0 } && !string.IsNullOrEmpty(tenantId) && hidden.Contains(tenantId);

    /// <summary>
    /// Stable cache-key part for a result computed with <paramref name="hidden"/> applied, so a cached result
    /// never outlives a flag change (empty string when nothing is hidden).
    /// </summary>
    public static string CacheKey(IReadOnlySet<string>? hidden)
        => hidden is not { Count: > 0 }
            ? string.Empty
            : string.Join(",", hidden.Select(t => t.ToLowerInvariant()).OrderBy(t => t, StringComparer.Ordinal));

    public static List<T> Without<T>(IEnumerable<T> rows, IReadOnlySet<string> hidden, Func<T, string?> tenantOf)
        => hidden.Count == 0 ? rows.ToList() : rows.Where(r => !IsHidden(hidden, tenantOf(r))).ToList();

    /// <summary>Same page minus the hidden tenants' rows; the continuation is kept, so a page may come back short.</summary>
    public static RawPage<T> Without<T>(RawPage<T> page, IReadOnlySet<string> hidden, Func<T, string?> tenantOf)
        => hidden.Count == 0 ? page : page.WithItems(Without(page.Items, hidden, tenantOf));
}
