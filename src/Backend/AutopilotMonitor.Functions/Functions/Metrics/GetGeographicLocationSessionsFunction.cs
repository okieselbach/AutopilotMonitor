using System.Net;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Metrics
{
    public class GetGeographicLocationSessionsFunction
    {
        private readonly ILogger<GetGeographicLocationSessionsFunction> _logger;
        private readonly IMaintenanceRepository _maintenanceRepo;
        private readonly IMetricsRepository _metricsRepo;

        public GetGeographicLocationSessionsFunction(
            ILogger<GetGeographicLocationSessionsFunction> logger,
            IMaintenanceRepository maintenanceRepo,
            IMetricsRepository metricsRepo)
        {
            _logger = logger;
            _maintenanceRepo = maintenanceRepo;
            _metricsRepo = metricsRepo;
        }

        [Function("GetGeographicLocationSessions")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "metrics/geographic/sessions")] HttpRequestData req,
            CancellationToken cancellationToken)
        {
            try
            {
                // Authentication + MemberRead authorization enforced by PolicyEnforcementMiddleware
                var tenantId = TenantHelper.GetTenantId(req);

                var query = req.Query;
                var locationKey = query["locationKey"];
                var country = query["country"];
                // Accept either the legacy opaque locationKey (still used by the web UI,
                // which always pairs it with groupBy) or structured country/region/city
                // filters matched against the actual Geo* fields. The structured path is
                // robust to key formatting and partial (country-only) drilldowns.
                if (string.IsNullOrEmpty(locationKey) && string.IsNullOrEmpty(country))
                {
                    return await req.BadRequestAsync("locationKey or country parameter is required");
                }

                var days = QueryParams.Int(query["days"], @default: 30, min: 1, max: 365);

                var groupBy = query["groupBy"] ?? "city";
                // Default response shape is lean (~15 fields/row) so MCP-driven callers fit
                // many sessions in a single response. UI sets ?full=1 to opt back into the
                // full LocationSessionRow shape.
                var full = string.Equals(query["full"], "1", StringComparison.Ordinal);

                _logger.LogInformation("Fetching sessions for location '{LocationKey}' tenant {TenantId} ({Days}d, groupBy={GroupBy}, country={Country}, full={Full})",
                    locationKey ?? "(none)", tenantId, days, groupBy, country ?? "(none)", full);

                // Sessions need the full row (LocationSessionRow returns nearly every column); the
                // app scan only feeds the per-session DO aggregate, so it uses the geo projection.
                // Both scans are independent — run them concurrently (same cutoff window).
                var now = DateTime.UtcNow;
                var cutoff = now.AddDays(-days);
                var sessionsTask = _maintenanceRepo.GetSessionsByDateRangeAsync(cutoff, now.AddDays(1), tenantId, cancellationToken);
                var appSummariesTask = _metricsRepo.GetGeoAppInstallSummariesAsync(cutoff, tenantId);
                await Task.WhenAll(sessionsTask, appSummariesTask);

                var sessions = await sessionsTask;
                var filtered = FilterCloudPc(
                    !string.IsNullOrEmpty(locationKey)
                        ? FilterSessionsByLocation(sessions, locationKey, groupBy)
                        : FilterSessionsByFields(sessions, country!, query["region"], query["city"]),
                    query["cloudPc"]);

                var rows = BuildRows(filtered, await appSummariesTask);

                var response = req.CreateResponse(HttpStatusCode.OK);
                if (full)
                {
                    await response.WriteAsJsonAsync(new GeographicLocationSessionsResponse { Success = true, Sessions = rows, TotalCount = rows.Count });
                }
                else
                {
                    var lean = rows.Select(ToLeanRow).ToList();
                    await response.WriteAsJsonAsync(new GeographicLocationSessionsLeanResponse { Success = true, Sessions = lean, TotalCount = lean.Count });
                }
                return response;
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, "GetGeographicLocationSessions");
            }
        }

        internal static List<SessionSummary> FilterSessionsByLocation(List<SessionSummary> sessions, string locationKey, string groupBy)
        {
            return sessions
                .Where(s => !string.IsNullOrEmpty(s.GeoCountry))
                .Where(s => GetGeographicMetricsFunction.GetLocationKey(s, groupBy) == locationKey)
                .OrderByDescending(s => s.StartedAt)
                .ToList();
        }

        /// <summary>
        /// Matches sessions against the structured Geo* fields rather than a
        /// reconstructed delimited key. <paramref name="country"/> is required;
        /// <paramref name="region"/> and <paramref name="city"/> are optional
        /// wildcards that progressively narrow the result. Case-insensitive so a
        /// country code or region/city label from get_metrics(metric="geography") resolves
        /// regardless of casing — and so a country-only drilldown returns every
        /// session in that country (the broken case the opaque-key path produced
        /// 0 results for).
        /// </summary>
        internal static List<SessionSummary> FilterSessionsByFields(
            List<SessionSummary> sessions, string country, string? region, string? city)
        {
            return sessions
                .Where(s => !string.IsNullOrEmpty(s.GeoCountry))
                .Where(s => string.Equals(s.GeoCountry, country, StringComparison.OrdinalIgnoreCase))
                .Where(s => string.IsNullOrEmpty(region) || string.Equals(s.GeoRegion, region, StringComparison.OrdinalIgnoreCase))
                .Where(s => string.IsNullOrEmpty(city) || string.Equals(s.GeoCity, city, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(s => s.StartedAt)
                .ToList();
        }

        /// <summary>
        /// Optional <c>cloudPc</c> parameter: "1"/"true" keeps only Windows 365 Cloud PC sessions,
        /// "0"/"false" only physical devices; absent or anything else keeps both. The geographic
        /// page lists Cloud PCs in a table of their own, so its drilldown names the side a row
        /// came from — the location key alone is the same for both.
        /// </summary>
        internal static List<SessionSummary> FilterCloudPc(List<SessionSummary> sessions, string? cloudPc)
        {
            bool? only = cloudPc?.Trim().ToLowerInvariant() switch
            {
                "1" or "true" => true,
                "0" or "false" => false,
                _ => null,
            };
            return only is bool isCloudPc ? sessions.Where(s => s.IsCloudPc == isCloudPc).ToList() : sessions;
        }

        internal static List<LocationSessionRow> BuildRows(
            List<SessionSummary> sessions, List<AppInstallSummary> appSummaries)
        {
            var appsBySession = appSummaries
                .GroupBy(a => a.SessionId)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            var rows = new List<LocationSessionRow>(sessions.Count);
            foreach (var s in sessions)
            {
                var apps = appsBySession.TryGetValue(s.SessionId, out var list) ? list : new List<AppInstallSummary>();
                var agg = DoAggregator.Compute(apps);
                rows.Add(LocationSessionRow.From(s, agg, apps.Count));
            }
            return rows;
        }

        /// <summary>
        /// Lean projection used as the default response shape. Fields chosen to support
        /// the typical MCP triage flow (which session, when, where, how big a deal, was
        /// DO active) while keeping per-row payload an order of magnitude smaller than
        /// the full <see cref="LocationSessionRow"/>. Callers needing the full shape
        /// pass <c>?full=1</c>.
        /// </summary>
        internal static LocationSessionLeanRow ToLeanRow(LocationSessionRow r) => new LocationSessionLeanRow
        {
            SessionId = r.SessionId,
            TenantId = r.TenantId,
            SerialNumber = r.SerialNumber,
            DeviceName = r.DeviceName,
            Manufacturer = r.Manufacturer,
            Model = r.Model,
            StartedAt = r.StartedAt,
            CompletedAt = r.CompletedAt,
            Status = r.Status,
            FailureReason = r.FailureReason,
            DurationSeconds = r.DurationSeconds,
            EnrollmentType = r.EnrollmentType,
            GeoCountry = r.GeoCountry,
            GeoCity = r.GeoCity,
            IsCloudPc = r.IsCloudPc,
            TotalAppCount = r.TotalAppCount,
            HasDoTelemetry = r.HasDoTelemetry,
            DoPercentPeerCaching = r.DoPercentPeerCaching,
        };
    }
}
