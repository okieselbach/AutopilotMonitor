using System.Net;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Pagination;
using AutopilotMonitor.Shared.DataAccess;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Metrics
{
    public class GetGlobalGeographicMetricsFunction
    {
        private readonly ILogger<GetGlobalGeographicMetricsFunction> _logger;
        private readonly IMaintenanceRepository _maintenanceRepo;
        private readonly IMetricsRepository _metricsRepo;

        public GetGlobalGeographicMetricsFunction(
            ILogger<GetGlobalGeographicMetricsFunction> logger,
            IMaintenanceRepository maintenanceRepo,
            IMetricsRepository metricsRepo)
        {
            _logger = logger;
            _maintenanceRepo = maintenanceRepo;
            _metricsRepo = metricsRepo;
        }

        [Function("GetGlobalGeographicMetrics")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "global/metrics/geographic")] HttpRequestData req,
            CancellationToken cancellationToken)
        {
            try
            {
                // Authentication + GlobalAdminOnly authorization enforced by PolicyEnforcementMiddleware
                var userEmail = TenantHelper.GetUserIdentifier(req);

                _logger.LogInformation("Fetching global geographic metrics (User: {UserEmail})", userEmail);

                var paging = GeographicMetricsPagination.ParseQuery(req.Query, global: true);
                if (paging.Error != null)
                    return await req.BadRequestAsync(paging.Error);

                var callerTenantId = TenantHelper.GetTenantId(req);
                if (!GeographicMetricsPagination.TryResolveCursor(paging, callerTenantId, global: true, DateTime.UtcNow, out var cursor, out var rejectReason))
                {
                    _logger.LogWarning("GetGlobalGeographicMetrics: continuation rejected ({Reason})", rejectReason);
                    return await req.BadRequestAsync($"Invalid continuation token ({rejectReason}). Restart pagination from the first page.");
                }

                // Both scans are independent — run them concurrently, and column-projected: the
                // aggregation reads only Geo*/status/duration from sessions and join-key/throughput/
                // DO counters from apps (see GeoMetricsSessionProjection / GeoAppInstallProjection).
                var (cutoff, windowEnd) = GeographicMetricsPagination.Window(paging, cursor);
                var tenantFilter = paging.FilterTenantId;
                var sessionsTask = _maintenanceRepo.GetGeoWindowSessionsAsync(cutoff, windowEnd, tenantFilter, cancellationToken);
                var summariesTask = _metricsRepo.GetGeoAppInstallSummariesAsync(cutoff, tenantFilter);
                await Task.WhenAll(sessionsTask, summariesTask);

                var sessions = await sessionsTask;
                // The window is pushed server-side; the in-memory Where stays as the exact trim
                // (the OData StartedAt filter is second-granular).
                var summaries = (await summariesTask).Where(s => s.StartedAt >= cutoff).ToList();

                var result = GetGeographicMetricsFunction.ComputeGeographicMetrics(sessions, summaries, paging.GroupBy);
                GeographicMetricsPagination.ApplyPage(result, paging, callerTenantId, global: true, cursor);

                var response = req.CreateResponse(HttpStatusCode.OK);
                await response.WriteAsJsonAsync(result);
                return response;
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, "GetGlobalGeographicMetrics");
            }
        }
    }
}
