using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;

namespace AutopilotMonitor.Functions.Functions.Admin;

/// <summary>
/// GET /api/global/tenants/{tenantId}/domains — the domains the platform's own data shows for a tenant, each asked of
/// Microsoft Entra (<see cref="TenantDomainListService"/>), for the tenant editor's on-demand list. Global Admin /
/// Global Reader only (middleware-enforced).
/// </summary>
public class TenantDomainsFunction
{
    private readonly TenantDomainListService _domains;

    public TenantDomainsFunction(TenantDomainListService domains)
    {
        _domains = domains;
    }

    [Function("GetTenantDomains")]
    [Authorize]
    public async Task<HttpResponseData> GetTenantDomains(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "global/tenants/{tenantId}/domains")] HttpRequestData req,
        string tenantId,
        FunctionContext context)
    {
        var targetTenantId = context.GetRequestContext().TargetTenantId;
        if (string.IsNullOrEmpty(targetTenantId) || !SecurityValidator.IsValidGuid(targetTenantId))
            return await req.BadRequestAsync("tenantId must be a valid GUID");

        return await req.OkAsync(await _domains.GetAsync(targetTenantId, context.CancellationToken));
    }
}
