using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Metrics
{
    /// <summary>
    /// The organization's peer benchmark as the daily computation stored it
    /// (<see cref="PeerBenchmarkMaintenance"/>). Who sees it decides <see cref="PeerBenchmarkVisibility"/>;
    /// the edition decides whether the details travel along.
    /// </summary>
    public class GetPeerBenchmarkFunction
    {
        private readonly ILogger<GetPeerBenchmarkFunction> _logger;
        private readonly IPeerBenchmarkRepository _repo;
        private readonly TenantConfigurationService _tenantConfig;
        private readonly AdminConfigurationService _adminConfig;

        public GetPeerBenchmarkFunction(
            ILogger<GetPeerBenchmarkFunction> logger,
            IPeerBenchmarkRepository repo,
            TenantConfigurationService tenantConfig,
            AdminConfigurationService adminConfig)
        {
            _logger = logger;
            _repo = repo;
            _tenantConfig = tenantConfig;
            _adminConfig = adminConfig;
        }

        /// <summary>
        /// GET /api/metrics/peer-benchmark. A Global Admin or delegated reader passes ?tenantId= for
        /// another tenant (TenantScoping.QueryParam). A caller who does not see the benchmark gets a 404
        /// with <see cref="Constants.ApiErrorCodes.PeerBenchmarkNotAvailable"/>; a tenant before its first
        /// computation gets an empty comparison.
        /// </summary>
        [Function("GetPeerBenchmark")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "metrics/peer-benchmark")] HttpRequestData req)
        {
            try
            {
                // Authentication + MemberRead authorization enforced by PolicyEnforcementMiddleware;
                // cross-tenant access via TargetTenantId (TenantScoping.QueryParam).
                var requestCtx = req.GetRequestContext();
                var tenantId = requestCtx.TargetTenantId;

                // The tenant's row or an error, never a synthesized default: the exclusion and the edition
                // both come from it. A tenant without a row has no comparison, and a read creates no row.
                var config = await _tenantConfig.GetConfigurationIfExistsAsync(tenantId);
                var switchOn = (await _adminConfig.GetConfigurationAsync()).PeerBenchmarkVisibleToTenants;
                if (config == null || !PeerBenchmarkVisibility.IsVisible(switchOn, requestCtx.IsGlobalAdmin, config))
                    return await req.NotFoundAsync("The peer benchmark is not available.", Constants.ApiErrorCodes.PeerBenchmarkNotAvailable);

                var result = await _repo.GetResultAsync(tenantId, req.FunctionContext.CancellationToken);
                var detailsIncluded = FeatureEntitlementCatalog.Get(FeatureEntitlementCatalog.Resolve(config, DateTime.UtcNow))
                    .PeerBenchmarkDetailsIncluded;
                return await req.OkAsync(BuildResponse(result, detailsIncluded));
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, "GetPeerBenchmark");
            }
        }

        /// <summary>The stored comparison, without the details where the edition does not include them.</summary>
        internal static PeerBenchmarkResponse BuildResponse(PeerBenchmarkTenantResult? result, bool detailsIncluded)
        {
            var groups = result?.Groups ?? new List<PeerBenchmarkGroupResult>();
            if (!detailsIncluded)
            {
                foreach (var group in groups)
                    group.Details = null;
            }

            return new PeerBenchmarkResponse
            {
                Success = true,
                ComputedAtUtc = result?.ComputedAtUtc,
                DetailsIncluded = detailsIncluded,
                Groups = groups,
                NotCompared = result?.NotCompared ?? new List<PeerBenchmarkNotCompared>(),
                VirtualMachineEnrollments = result?.VirtualMachineEnrollments ?? 0,
                ViewOnly = result?.ViewOnly ?? false,
            };
        }
    }
}
