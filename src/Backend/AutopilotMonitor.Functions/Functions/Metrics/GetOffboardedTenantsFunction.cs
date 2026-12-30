using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services.Offboarding;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models.Offboarding;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Metrics
{
    /// <summary>
    /// Operator-only (GA → Metrics → Customers): the tenants that left, one entry per completed offboarding. The
    /// history rows of the offboarding are the only record that survives it.
    /// </summary>
    public class GetOffboardedTenantsFunction
    {
        private readonly ILogger<GetOffboardedTenantsFunction> _logger;
        private readonly IOffboardingAuditRepository _offboardingRepo;

        public GetOffboardedTenantsFunction(
            ILogger<GetOffboardedTenantsFunction> logger,
            IOffboardingAuditRepository offboardingRepo)
        {
            _logger = logger;
            _offboardingRepo = offboardingRepo;
        }

        [Function("GetOffboardedTenants")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "global/metrics/offboarded-tenants")] HttpRequestData req)
        {
            try
            {
                // Authentication + GlobalReadOrAdmin authorization enforced by PolicyEnforcementMiddleware
                var history = new List<OffboardingHistoryEntry>();
                await foreach (var entry in _offboardingRepo.QueryHistoryAsync())
                    history.Add(entry);

                return await req.OkAsync(OffboardedTenantsBuilder.Build(history));
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, "GetOffboardedTenants");
            }
        }
    }
}
