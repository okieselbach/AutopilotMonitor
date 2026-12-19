using System.Net;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Pagination;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Metrics
{
    public class GetGeographicMetricsFunction
    {
        private readonly ILogger<GetGeographicMetricsFunction> _logger;
        private readonly IMaintenanceRepository _maintenanceRepo;
        private readonly IMetricsRepository _metricsRepo;
        private readonly TenantConfigurationService _configService;

        public GetGeographicMetricsFunction(ILogger<GetGeographicMetricsFunction> logger, IMaintenanceRepository maintenanceRepo, IMetricsRepository metricsRepo, TenantConfigurationService configService)
        {
            _logger = logger;
            _maintenanceRepo = maintenanceRepo;
            _metricsRepo = metricsRepo;
            _configService = configService;
        }

        [Function("GetGeographicMetrics")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "metrics/geographic")] HttpRequestData req,
            CancellationToken cancellationToken)
        {
            try
            {
                // Authentication + MemberRead authorization enforced by PolicyEnforcementMiddleware
                var tenantId = TenantHelper.GetTenantId(req);
                _logger.LogInformation("Fetching geographic metrics for tenant {TenantId}", tenantId);

                var paging = GeographicMetricsPagination.ParseQuery(req.Query, global: false);
                if (paging.Error != null)
                    return await req.BadRequestAsync(paging.Error);

                if (!GeographicMetricsPagination.TryResolveCursor(paging, tenantId, global: false, DateTime.UtcNow, out var cursor, out var rejectReason))
                {
                    _logger.LogWarning("GetGeographicMetrics: continuation rejected ({Reason})", rejectReason);
                    return await req.BadRequestAsync($"Invalid continuation token ({rejectReason}). Restart pagination from the first page.");
                }

                // The three sources are independent — run them concurrently so wall-clock cost is
                // the slowest scan, not the sum. Both scans are column-projected: the aggregation
                // reads only Geo*/status/duration from sessions and join-key/throughput/DO counters
                // from apps (see GeoMetricsSessionProjection / GeoAppInstallProjection).
                var (cutoff, windowEnd) = GeographicMetricsPagination.Window(paging, cursor);
                var configTask = _configService.GetConfigurationAsync(tenantId);
                var sessionsTask = _maintenanceRepo.GetGeoWindowSessionsAsync(cutoff, windowEnd, tenantId, cancellationToken);
                var summariesTask = _metricsRepo.GetGeoAppInstallSummariesAsync(cutoff, tenantId);
                await Task.WhenAll(configTask, sessionsTask, summariesTask);

                var geoEnabled = (await configTask)?.EnableGeoLocation ?? true;
                var sessions = await sessionsTask;
                // The window is pushed server-side; the in-memory Where stays as the exact trim
                // (the OData StartedAt filter is second-granular).
                var summaries = (await summariesTask).Where(s => s.StartedAt >= cutoff).ToList();

                var result = ComputeGeographicMetrics(sessions, summaries, paging.GroupBy);
                result.GeoLocationEnabled = geoEnabled;
                GeographicMetricsPagination.ApplyPage(result, paging, tenantId, global: false, cursor);

                var response = req.CreateResponse(HttpStatusCode.OK);
                await response.WriteAsJsonAsync(result);
                return response;
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, "GetGeographicMetrics");
            }
        }

        internal static GeographicMetricsResponse ComputeGeographicMetrics(
            List<SessionSummary> sessions, List<AppInstallSummary> appSummaries, string groupBy)
        {
            // Filter to sessions with geo data
            var geoSessions = sessions.Where(s => !string.IsNullOrEmpty(s.GeoCountry)).ToList();

            // A Cloud PC's location is the Azure region it runs in, not where its users work: its
            // sessions get rows of their own and stay out of the benchmark (global averages,
            // outliers) that every vs-global figure compares against.
            var physicalSessions = geoSessions.Where(s => !s.IsCloudPc).ToList();
            var cloudPcSessions = geoSessions.Where(s => s.IsCloudPc).ToList();

            // Build app install lookup by session
            var appsBySession = appSummaries
                .GroupBy(a => a.SessionId)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            var locations = BuildLocations(physicalSessions, appsBySession, groupBy);
            var cloudPcLocations = BuildLocations(cloudPcSessions, appsBySession, groupBy);

            // Compute global averages
            var allDurations = locations.Where(l => l.SessionCount >= 3 && l.AvgDurationMinutes > 0)
                .Select(l => l.AvgDurationMinutes).ToList();
            var globalAvgDuration = allDurations.Count > 0 ? allDurations.Average() : 0;
            var globalMedianDuration = allDurations.Count > 0 ? allDurations.OrderBy(d => d).ToList()[allDurations.Count / 2] : 0;
            var globalStdDev = allDurations.Count > 1
                ? Math.Sqrt(allDurations.Sum(d => Math.Pow(d - globalAvgDuration, 2)) / (allDurations.Count - 1))
                : 0;

            var allMinutesPerApp = locations.Where(l => l.MinutesPerApp > 0).Select(l => l.MinutesPerApp).ToList();
            var globalAvgMinutesPerApp = allMinutesPerApp.Count > 0 ? allMinutesPerApp.Average() : 0;
            var globalMedianMinutesPerApp = allMinutesPerApp.Count > 0
                ? allMinutesPerApp.OrderBy(m => m).ToList()[allMinutesPerApp.Count / 2] : 0;

            var allThroughputs = locations.Where(l => l.AvgThroughputBytesPerSec > 0)
                .Select(l => l.AvgThroughputBytesPerSec).ToList();
            var globalAvgThroughput = allThroughputs.Count > 0 ? allThroughputs.Average() : 0;

            // Global API latency: request-weighted over ALL physical geo sessions (not location averages),
            // so big sites weigh in proportionally — same Σ(latency·requests)/Σ(requests) math as
            // the per-location figure. The median over the same session set is the robust display
            // statistic and the comparison baseline for ApiLatencyVsGlobalPct.
            var globalLatencySessions = physicalSessions
                .Where(s => s.AvgApiLatencyMs is > 0 && s.ApiRequestCount is > 0)
                .ToList();
            var globalLatencyRequestSum = globalLatencySessions.Sum(s => (double)s.ApiRequestCount!.Value);
            var globalAvgApiLatency = globalLatencyRequestSum > 0
                ? globalLatencySessions.Sum(s => s.AvgApiLatencyMs!.Value * s.ApiRequestCount!.Value) / globalLatencyRequestSum
                : 0;
            var globalSortedLatencies = globalLatencySessions
                .Select(s => s.AvgApiLatencyMs!.Value)
                .OrderBy(v => v)
                .ToList();
            var globalMedianApiLatency = globalSortedLatencies.Count > 0
                ? globalSortedLatencies[globalSortedLatencies.Count / 2]
                : 0;

            // Global DO metrics (weighted by bytes, not simple average)
            var globalDoPeers = locations.Sum(l => l.TotalDoBytesFromPeers);
            var globalDoHttp = locations.Sum(l => l.TotalDoBytesFromHttp);
            var globalDoTotal = globalDoPeers + globalDoHttp;
            var globalDoPct = globalDoTotal > 0 ? (double)globalDoPeers / globalDoTotal * 100 : 0;

            // Compute per-location comparisons and outlier detection. Cloud PC rows compare
            // against the physical benchmark but never count as outliers of it.
            foreach (var loc in locations)
                CompareWithBenchmark(loc, outlierCandidate: true);
            foreach (var loc in cloudPcLocations)
                CompareWithBenchmark(loc, outlierCandidate: false);

            void CompareWithBenchmark(LocationMetrics loc, bool outlierCandidate)
            {
                // Duration vs global
                loc.DurationVsGlobalPct = globalAvgDuration > 0
                    ? Math.Round((loc.AvgDurationMinutes - globalAvgDuration) / globalAvgDuration * 100, 1) : 0;

                // Throughput vs global
                loc.ThroughputVsGlobalPct = globalAvgThroughput > 0
                    ? Math.Round((loc.AvgThroughputBytesPerSec - globalAvgThroughput) / globalAvgThroughput * 100, 1) : 0;

                // API latency vs global (positive = slower/farther from the backend region) —
                // median vs global median, so an outlier session skews neither side.
                loc.ApiLatencyVsGlobalPct = globalMedianApiLatency > 0 && loc.MedianApiLatencyMs > 0
                    ? Math.Round((loc.MedianApiLatencyMs - globalMedianApiLatency) / globalMedianApiLatency * 100, 1) : 0;

                // AppLoadScore: normalize minutesPerApp to global median = 100
                loc.AppLoadScore = globalMedianMinutesPerApp > 0
                    ? Math.Round(loc.MinutesPerApp / globalMedianMinutesPerApp * 100, 0) : 0;

                // Outlier detection (minimum 3 sessions)
                if (outlierCandidate && loc.SessionCount >= 3 && globalStdDev > 0 && loc.AvgDurationMinutes > 0)
                {
                    var zScore = (loc.AvgDurationMinutes - globalAvgDuration) / globalStdDev;
                    loc.IsOutlier = Math.Abs(zScore) > 2;
                    loc.OutlierDirection = zScore > 2 ? "slow" : zScore < -2 ? "fast" : null;
                }
            }

            return new GeographicMetricsResponse
            {
                Success = true,
                // The location key breaks ties: a paged caller slices this order by offset, so it
                // has to be the same on every call (GeographicMetricsPagination).
                Locations = locations.OrderByDescending(l => l.SessionCount).ThenBy(l => l.LocationKey, StringComparer.Ordinal).ToList(),
                CloudPcLocations = cloudPcLocations.OrderByDescending(l => l.SessionCount).ThenBy(l => l.LocationKey, StringComparer.Ordinal).ToList(),
                GlobalAverages = new GlobalAverages
                {
                    AvgDurationMinutes = Math.Round(globalAvgDuration, 1),
                    MedianDurationMinutes = Math.Round(globalMedianDuration, 1),
                    AvgMinutesPerApp = Math.Round(globalAvgMinutesPerApp, 2),
                    AvgThroughputBytesPerSec = Math.Round(globalAvgThroughput, 0),
                    StdDevDurationMinutes = Math.Round(globalStdDev, 1),
                    AvgApiLatencyMs = Math.Round(globalAvgApiLatency, 0),
                    MedianApiLatencyMs = Math.Round(globalMedianApiLatency, 0),
                    AvgDoPercentPeerCaching = Math.Round(globalDoPct, 1),
                    TotalDoBytesFromPeers = globalDoPeers,
                    TotalDoBytesFromHttp = globalDoHttp
                },
                ComputedAt = DateTime.UtcNow,
                TotalSessions = sessions.Count,
                LocationsWithData = geoSessions.Count,
                CloudPcSessionsWithData = cloudPcSessions.Count
            };
        }

        /// <summary>One row per location key, with the per-location figures (no comparisons yet).</summary>
        private static List<LocationMetrics> BuildLocations(
            List<SessionSummary> geoSessions, Dictionary<string, List<AppInstallSummary>> appsBySession, string groupBy)
        {
            var groups = geoSessions.GroupBy(s => GetLocationKey(s, groupBy)).ToList();

            // The grouping level decides which structured fields are meaningful.
            // A country-grouped row aggregates many cities, so carrying the first
            // session's GeoCity/GeoRegion would mislabel a nationwide figure with
            // an arbitrary sample city (e.g. "Washington, DC" for all of "US").
            // Blank the finer-than-group fields; keep Loc as a representative
            // point so the map can still position a pin for the group.
            var level = (groupBy ?? "city").ToLowerInvariant();

            var locations = new List<LocationMetrics>();

            foreach (var group in groups)
            {
                var first = group.First();
                var succeeded = group.Where(s => s.Status == SessionStatus.Succeeded).ToList();
                var failed = group.Where(s => s.Status == SessionStatus.Failed).ToList();
                // Success rate is an outcome quota over finished enrollments only
                // (Succeeded + Failed), matching the SLA convention. In-flight sessions
                // (InProgress/Pending/Stalled/AwaitingUser) and Incomplete (terminal,
                // non-failure) must not dilute it — a site mid-rollout would otherwise
                // show a poor rate despite zero actual failures. 0 finished → 0; the
                // frontend renders "—" off Succeeded+Failed instead of a 0% badge.
                var finished = succeeded.Count + failed.Count;

                // Duration stats from succeeded sessions with valid duration
                var durations = succeeded
                    .Where(s => s.DurationSeconds.HasValue && s.DurationSeconds.Value > 0)
                    .Select(s => s.DurationSeconds!.Value / 60.0)
                    .OrderBy(d => d)
                    .ToList();

                var avgDuration = durations.Count > 0 ? durations.Average() : 0;
                var medianDuration = durations.Count > 0 ? durations[durations.Count / 2] : 0;
                var p95Duration = durations.Count > 0 ? durations[(int)(durations.Count * 0.95)] : 0;

                // App count per session
                var sessionAppCounts = group.Select(s =>
                    appsBySession.ContainsKey(s.SessionId) ? appsBySession[s.SessionId].Count : 0
                ).Where(c => c > 0).ToList();
                var avgAppCount = sessionAppCounts.Count > 0 ? sessionAppCounts.Average() : 0;
                var minutesPerApp = avgAppCount > 0 ? avgDuration / avgAppCount : 0;

                // Network throughput from app install summaries
                var locationApps = group
                    .Where(s => appsBySession.ContainsKey(s.SessionId))
                    .SelectMany(s => appsBySession[s.SessionId])
                    .Where(a => a.DownloadDurationSeconds > 0 && a.DownloadBytes > 0)
                    .ToList();
                var totalBytes = locationApps.Sum(a => a.DownloadBytes);
                var totalDownloadSecs = locationApps.Sum(a => (double)a.DownloadDurationSeconds);
                var avgThroughput = totalDownloadSecs > 0 ? totalBytes / totalDownloadSecs : 0;

                // Delivery Optimization metrics — use ALL apps with DO telemetry, not just those
                // with DownloadDurationSeconds > 0 (small/fast apps have valid DO data but < 1s duration)
                var allLocationApps = group
                    .Where(s => appsBySession.ContainsKey(s.SessionId))
                    .SelectMany(s => appsBySession[s.SessionId])
                    .ToList();
                var doAgg = DoAggregator.Compute(allLocationApps);
                var doSessionCount = group
                    .Where(s => appsBySession.ContainsKey(s.SessionId))
                    .Count(s => appsBySession[s.SessionId].Any(a => a.DoDownloadMode >= 0));

                // Agent→backend API latency: weight each session's stored average by its request
                // count so the location figure equals Σ(latency·requests)/Σ(requests) — the exact
                // whole-population average, not an average of session averages. Sessions from
                // agents predating the feature carry no data and drop out.
                // The median (upper median, same convention as durations) is the display statistic:
                // a single corrupt session average — e.g. one request spanning a sleep/hibernate
                // gap counts hours of wall clock — inflates the weighted mean by orders of
                // magnitude, while the median is unaffected.
                var latencySessions = group
                    .Where(s => s.AvgApiLatencyMs is > 0 && s.ApiRequestCount is > 0)
                    .ToList();
                var latencyRequestSum = latencySessions.Sum(s => (double)s.ApiRequestCount!.Value);
                var avgApiLatency = latencyRequestSum > 0
                    ? latencySessions.Sum(s => s.AvgApiLatencyMs!.Value * s.ApiRequestCount!.Value) / latencyRequestSum
                    : 0;
                var sortedLatencies = latencySessions
                    .Select(s => s.AvgApiLatencyMs!.Value)
                    .OrderBy(v => v)
                    .ToList();
                var medianApiLatency = sortedLatencies.Count > 0 ? sortedLatencies[sortedLatencies.Count / 2] : 0;

                locations.Add(new LocationMetrics
                {
                    LocationKey = group.Key,
                    Country = first.GeoCountry,
                    Region = level == "country" ? string.Empty : first.GeoRegion,
                    City = (level == "country" || level == "region") ? string.Empty : first.GeoCity,
                    Loc = first.GeoLoc,
                    SessionCount = group.Count(),
                    Succeeded = succeeded.Count,
                    Failed = failed.Count,
                    SuccessRate = finished > 0 ? Math.Round((double)succeeded.Count / finished * 100, 1) : 0,
                    AvgDurationMinutes = Math.Round(avgDuration, 1),
                    MedianDurationMinutes = Math.Round(medianDuration, 1),
                    P95DurationMinutes = Math.Round(p95Duration, 1),
                    AvgAppCount = Math.Round(avgAppCount, 1),
                    MinutesPerApp = Math.Round(minutesPerApp, 2),
                    AvgThroughputBytesPerSec = Math.Round(avgThroughput, 0),
                    TotalDownloadBytes = totalBytes,
                    AvgApiLatencyMs = Math.Round(avgApiLatency, 0),
                    MedianApiLatencyMs = Math.Round(medianApiLatency, 0),
                    ApiLatencySessionCount = latencySessions.Count,
                    // Delivery Optimization
                    DoSessionCount = doSessionCount,
                    AvgDoPercentPeerCaching = Math.Round(doAgg.PercentPeerCaching, 1),
                    TotalDoBytesFromPeers = doAgg.BytesFromPeers,
                    TotalDoBytesFromHttp = doAgg.BytesFromHttp,
                    TotalDoBytesFromLanPeers = doAgg.BytesFromLanPeers,
                    TotalDoBytesFromGroupPeers = doAgg.BytesFromGroupPeers,
                    TotalDoBytesFromInternetPeers = doAgg.BytesFromInternetPeers,
                    TotalDoBytesFromLinkLocalPeers = doAgg.BytesFromLinkLocalPeers,
                    TotalDoBytesFromCacheServer = doAgg.BytesFromCacheServer
                });
            }

            return locations;
        }

        internal static string GetLocationKey(SessionSummary session, string groupBy)
        {
            return groupBy.ToLower() switch
            {
                "country" => session.GeoCountry,
                "region" => JoinLocationParts(session.GeoRegion, session.GeoCountry),
                _ => JoinLocationParts(session.GeoCity, session.GeoRegion, session.GeoCountry)
            };
        }

        // Providers can omit region/city (the agent's last-resort provider returns the country
        // only), so empty parts are skipped instead of producing keys like ", DE".
        private static string JoinLocationParts(params string[] parts) =>
            string.Join(", ", parts.Where(p => !string.IsNullOrEmpty(p)));
    }
}
