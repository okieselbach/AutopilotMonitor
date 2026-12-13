using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Metrics
{
    /// <summary>
    /// Operator-only (GA → Tenant Management): for every tenant, each backend address its devices reported
    /// to and when a device last arrived there because its preferred address did not work. One read of the
    /// endpoint rows that the session registration and the telemetry ingest keep.
    /// </summary>
    public class GetTenantDeviceEndpointsFunction
    {
        private readonly ILogger<GetTenantDeviceEndpointsFunction> _logger;
        private readonly IMetricsRepository _metricsRepo;

        public GetTenantDeviceEndpointsFunction(
            ILogger<GetTenantDeviceEndpointsFunction> logger,
            IMetricsRepository metricsRepo)
        {
            _logger = logger;
            _metricsRepo = metricsRepo;
        }

        [Function("GetTenantDeviceEndpoints")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "global/metrics/tenant-device-endpoints")] HttpRequestData req)
        {
            try
            {
                // Authentication + GlobalReadOrAdmin authorization enforced by PolicyEnforcementMiddleware
                return await req.OkAsync(new GetTenantDeviceEndpointsResponse
                {
                    Endpoints = await _metricsRepo.GetAllTenantDeviceEndpointsAsync(),
                });
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, "GetTenantDeviceEndpoints");
            }
        }
    }
}
