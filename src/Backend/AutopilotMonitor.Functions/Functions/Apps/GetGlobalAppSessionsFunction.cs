using System.Net;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Apps
{
    /// <summary>
    /// GET /api/global/apps/sessions?appName=...&amp;days=30&amp;status=failed[&amp;tenantId=GUID][&amp;model=X][&amp;version=Y][&amp;offset=N][&amp;limit=N]
    /// Global Admin variant of <see cref="GetAppSessionsFunction"/> (the name is a query value for the same reason).
    /// Authorization: GlobalReadOrAdmin.
    /// </summary>
    public class GetGlobalAppSessionsFunction
    {
        private const int DefaultLimit = 50;
        private const int MaxLimit = 200;

        private readonly ILogger<GetGlobalAppSessionsFunction> _logger;
        private readonly IMetricsRepository _metricsRepo;
        private readonly ISessionRepository _sessionRepo;
        private readonly DetectionOptOutService _optOut;

        public GetGlobalAppSessionsFunction(
            ILogger<GetGlobalAppSessionsFunction> logger,
            IMetricsRepository metricsRepo,
            ISessionRepository sessionRepo,
            DetectionOptOutService optOut)
        {
            _logger = logger;
            _metricsRepo = metricsRepo;
            _sessionRepo = sessionRepo;
            _optOut = optOut;
        }

        [Function("GetGlobalAppSessions")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "global/apps/sessions")] HttpRequestData req,
            CancellationToken cancellationToken)
        {
            try
            {
                var userEmail = TenantHelper.GetUserIdentifier(req);
                var query = req.Query;
                if (!AppsAnalyticsHelper.TryParseAppQuery(query, readTenantId: true, out var app, out var error))
                {
                    return await req.BadRequestAsync(error);
                }
                var (appName, scopedTenantId, days, source) = app;

                var statusFilter = (query["status"] ?? "all").Trim().ToLowerInvariant();
                var modelFilter = query["model"];
                var versionFilter = query["version"];

                var offset = QueryParams.Int(query["offset"], @default: 0, min: 0, max: int.MaxValue);

                var limit = QueryParams.Int(query["limit"], DefaultLimit, 1, MaxLimit);

                _logger.LogInformation(
                    "Global apps/{App}/sessions requested (user: {User}, tenantId: {TenantId})",
                    appName, userEmail, scopedTenantId ?? "<all>");

                // exactName: across all tenants the store looks for the name as written, in seconds; without it
                // every app row of every tenant is read to match the name ignoring case.
                var exactName = string.Equals(query["exactName"], "true", StringComparison.OrdinalIgnoreCase);
                var summaries = exactName && string.IsNullOrEmpty(scopedTenantId)
                    ? await _metricsRepo.GetAppInstallsByNameAcrossTenantsAsync(DateTime.UtcNow.AddDays(-days), appName, cancellationToken)
                    : await AppsAnalyticsHelper.LoadSummariesAsync(_metricsRepo, scopedTenantId, days);
                // Before paging, so total/offset count only visible rows and no hidden session is read.
                var hidden = await _optOut.HiddenTenantsAsync(req, scopedTenantId);
                summaries = DetectionOptOutService.Without(summaries, hidden, s => s.TenantId);
                var body = await AppsAnalyticsHelper.BuildSessionsResponseAsync(
                    summaries, _sessionRepo, appName, source, days,
                    statusFilter, modelFilter, versionFilter, offset, limit);

                var response = req.CreateResponse(HttpStatusCode.OK);
                await response.WriteAsJsonAsync(body);
                return response;
            }
            catch (UnauthorizedAccessException ex)
            {
                _logger.LogWarning(ex, "Unauthorized global/apps/sessions request");
                return await req.UnauthorizedAsync("Unauthorized");
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, "GetGlobalAppSessions");
            }
        }
    }
}
