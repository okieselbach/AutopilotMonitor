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
    /// the edition decides whether the details and the finished months travel along.
    /// </summary>
    public class GetPeerBenchmarkFunction
    {
        /// <summary>
        /// Finished months per group, the newest ones: at most 12 points, 11 finished months plus the current month. The
        /// history keeps up to 12 months under its day bound, so the points never depend on how days meet calendar months.
        /// </summary>
        internal const int MaxFinishedMonths = 11;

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
                var nowUtc = DateTime.UtcNow;
                var detailsIncluded = FeatureEntitlementCatalog.Get(FeatureEntitlementCatalog.Resolve(config, nowUtc))
                    .PeerBenchmarkDetailsIncluded;
                if (!detailsIncluded)
                    return await req.OkAsync(BuildResponse(result, detailsIncluded: false));

                var months = await _repo.GetMonthsAsync(tenantId, req.FunctionContext.CancellationToken);
                return await req.OkAsync(BuildResponse(result, detailsIncluded: true, months,
                    TenantEntitlementService.GetEffectiveRetentionDays(config, nowUtc)));
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, "GetPeerBenchmark");
            }
        }

        /// <summary>
        /// The stored comparison, without the details where the edition does not include them. With the details, each
        /// compared group gets its months from <paramref name="months"/> and the current month from the comparison
        /// itself, and the response the tenant's <paramref name="retentionDays"/>; without them neither is set.
        /// </summary>
        internal static PeerBenchmarkResponse BuildResponse(
            PeerBenchmarkTenantResult? result, bool detailsIncluded,
            IReadOnlyList<PeerBenchmarkMonthPoint>? months = null, int? retentionDays = null)
        {
            var groups = result?.Groups ?? new List<PeerBenchmarkGroupResult>();
            foreach (var group in groups)
            {
                if (!detailsIncluded)
                    group.Details = null;
                group.Months = detailsIncluded && result != null
                    ? MonthsOf(group, result.ComputedAtUtc, months ?? Array.Empty<PeerBenchmarkMonthPoint>())
                    : null;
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
                RetentionDays = detailsIncluded ? retentionDays : null,
            };
        }

        /// <summary>
        /// The group's newest finished months, oldest first, then the current month from the comparison, the same figures
        /// as the tiles. A finished month of the comparison's own month replaces it: the comparison is then older than the
        /// month's end, which happens when the last computation could not write it.
        /// </summary>
        private static List<PeerBenchmarkMonth> MonthsOf(
            PeerBenchmarkGroupResult group, DateTime computedAtUtc, IReadOnlyList<PeerBenchmarkMonthPoint> months)
        {
            var result = months
                .Where(m => m.Group == group.Group)
                .OrderByDescending(m => m.MonthEndUtc)
                .Take(MaxFinishedMonths)
                .OrderBy(m => m.MonthEndUtc)
                .Select(m => new PeerBenchmarkMonth
                {
                    Month = PeerBenchmarkMonths.KeyOfMonthEndingAt(m.MonthEndUtc),
                    OwnSucceeded = m.OwnSucceeded,
                    Duration = m.Duration,
                    SuccessRate = m.SuccessRate,
                    FirstTimeRight = m.FirstTimeRight,
                })
                .ToList();

            var current = PeerBenchmarkMonths.KeyOf(computedAtUtc);
            if (result.All(m => m.Month != current))
            {
                result.Add(new PeerBenchmarkMonth
                {
                    Month = current,
                    SoFar = true,
                    OwnSucceeded = group.OwnSucceeded,
                    Duration = TrendOf(group.Duration),
                    SuccessRate = TrendOf(group.SuccessRate),
                    FirstTimeRight = group.FirstTimeRight == null ? null : TrendOf(group.FirstTimeRight),
                });
            }
            return result;
        }

        private static PeerBenchmarkTrendMetric TrendOf(PeerBenchmarkMetric metric) => new()
        {
            Own = metric.Own,
            Typical = metric.Typical,
            P25 = metric.P25,
            P75 = metric.P75,
            BetterThanPct = metric.BetterThanPct,
        };
    }
}
