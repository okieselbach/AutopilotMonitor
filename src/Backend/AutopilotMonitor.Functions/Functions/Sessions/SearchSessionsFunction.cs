using System.Net;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Pagination;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Pagination;
using Microsoft.ApplicationInsights;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Sessions;

public class SearchSessionsFunction
{
    private readonly ILogger<SearchSessionsFunction> _logger;
    private readonly ISessionRepository _sessionRepo;
    private readonly DetectionOptOutService _optOut;
    private readonly TelemetryClient _telemetry;

    public SearchSessionsFunction(
        ILogger<SearchSessionsFunction> logger, ISessionRepository sessionRepo, DetectionOptOutService optOut, TelemetryClient telemetry)
    {
        _logger = logger;
        _sessionRepo = sessionRepo;
        _optOut = optOut;
        _telemetry = telemetry;
    }

    [Function("SearchSessions")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "search/sessions")] HttpRequestData req)
        => await HandleAsync(req, isTenantScoped: true);

    [Function("SearchSessionsGlobal")]
    public async Task<HttpResponseData> RunGlobal(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "global/search/sessions")] HttpRequestData req)
        => await HandleAsync(req, isTenantScoped: false);

    private async Task<HttpResponseData> HandleAsync(HttpRequestData req, bool isTenantScoped)
    {
        try
        {
            var query = req.Query;

            // The endpoint binding tenantId — for tenant-scoped routes the JWT
            // is authoritative. For global routes the JWT just identifies the
            // caller; tenantId in the query is a filter, not authorization.
            string? tenantId;
            string callerTenantId = TenantHelper.GetTenantId(req);
            string? filterTenantId = null;
            string scope;
            string basePath;

            if (isTenantScoped)
            {
                tenantId = callerTenantId;
                scope = "search:tenant";
                basePath = "/api/search/sessions";
            }
            else
            {
                filterTenantId = query["tenantId"];
                if (!string.IsNullOrWhiteSpace(filterTenantId))
                {
                    // Interpolated into OData filters downstream — GUID-gate the raw query value.
                    if (!Guid.TryParse(filterTenantId, out var parsedTenantId))
                    {
                        return await req.BadRequestAsync("tenantId must be a GUID");
                    }
                    filterTenantId = parsedTenantId.ToString("D");
                }
                tenantId = filterTenantId;
                scope = "search:global";
                basePath = "/api/global/search/sessions";
            }

            var filter = BuildFilter(query);

            // Free-text minimum: a 1-char substring matches nearly every row and turns the
            // page fill into a scan for nothing (mirrors search/quick's minimum).
            if (filter.Q != null && filter.Q.Length < 2)
            {
                return await req.BadRequestAsync("q must be at least 2 characters");
            }

            var pagination = SearchSessionsPagination.ParsePagination(query);
            if (pagination.Error != null)
            {
                return await req.BadRequestAsync(pagination.Error);
            }

            string? azureToken = null;
            if (pagination.Continuation != null)
            {
                if (!SearchSessionsPagination.TryAcceptContinuation(
                        pagination.Continuation, scope, callerTenantId, filterTenantId, filter,
                        SearchSessionsPagination.MergesTenants(tenantId, filter),
                        out azureToken, out var rejectReason))
                {
                    _logger.LogWarning("SearchSessions: continuation rejected ({Reason})", rejectReason);
                    return await req.BadRequestAsync($"Invalid continuation token ({rejectReason}). Restart pagination from the first page.");
                }
            }

            // The search leaves the opted-out tenants out while it fills the page, so the page stays full.
            var hidden = await _optOut.HiddenTenantsAsync(req, tenantId);
            var page = await _sessionRepo.SearchSessionsPageAsync(
                tenantId, filter, pagination.PageSize, azureToken, hidden);
            ScanPageTelemetry.TrackPartial(_telemetry, basePath, scope, pagination.PageSize, filter.Q != null, page);

            // Optional field projection — when the LLM only needs a few columns
            // (e.g. for counting / aggregation), this prunes the wire payload by
            // 5-20x and avoids the client-side response cap that fat
            // SessionSummary objects routinely trip.
            var fieldsParam = query["fields"];
            IReadOnlyList<object> sessionsPayload = !string.IsNullOrEmpty(fieldsParam)
                ? SessionFieldProjection.Project(page.Items, fieldsParam!)
                : page.Items;

            string? nextLink = null;
            if (!string.IsNullOrEmpty(page.NextRawToken))
            {
                var fp = SearchSessionsPagination.Fingerprint(scope, callerTenantId, filterTenantId, filter);
                var wireToken = ContinuationToken.Encode(page.NextRawToken!, callerTenantId, fp);
                nextLink = SearchSessionsPagination.BuildNextLink(
                    basePath, pagination.PageSize, wireToken, query);
            }

            return await req.OkAsync(new SearchSessionsResponse
            {
                Success = true,
                Count = page.Items.Count,
                Sessions = sessionsPayload,
                NextLink = nextLink,
                Partial = page.Partial ? true : null,
            });
        }
        catch (Exception ex)
        {
            return await req.InternalServerErrorAsync(_logger, ex, "Search sessions");
        }
    }

    private static SessionSearchFilter BuildFilter(System.Collections.Specialized.NameValueCollection query)
    {
        var filter = new SessionSearchFilter
        {
            Status = query["status"],
            SerialNumber = query["serialNumber"],
            DeviceName = query["deviceName"],
            Manufacturer = query["manufacturer"],
            Model = query["model"],
            OsBuild = query["osBuild"],
            EnrollmentType = query["enrollmentType"],
            GeoCountry = query["geoCountry"],
            AgentVersion = query["agentVersion"],
            ImeAgentVersion = query["imeAgentVersion"],
            AgentVersionPrefix = query["agentVersionPrefix"],
            ImeAgentVersionPrefix = query["imeAgentVersionPrefix"],
            ConnectionType = query["connectionType"],
            GroupTag = string.IsNullOrWhiteSpace(query["groupTag"]) ? null : query["groupTag"]!.Trim(),
            DeviceEndpoint = string.IsNullOrWhiteSpace(query["deviceEndpoint"]) ? null : query["deviceEndpoint"]!.Trim(),
            // Free-text search (dashboard search box); trimmed, empty → null.
            Q = string.IsNullOrWhiteSpace(query["q"]) ? null : query["q"]!.Trim(),
        };

        if (bool.TryParse(query["isPreProvisioned"], out var ipp)) filter.IsPreProvisioned = ipp;
        if (bool.TryParse(query["isHybridJoin"], out var ihj)) filter.IsHybridJoin = ihj;
        if (bool.TryParse(query["isSelfDeployingProfile"], out var isdp)) filter.IsSelfDeployingProfile = isdp;
        if (bool.TryParse(query["isCloudPc"], out var icp)) filter.IsCloudPc = icp;
        filter.StartedAfter = QueryParams.UtcInstant(query["startedAfter"]);
        filter.StartedBefore = QueryParams.UtcInstant(query["startedBefore"]);
        filter.RebootCountMin = QueryParams.IntOrNull(query["rebootCountMin"]);
        filter.RebootCountMax = QueryParams.IntOrNull(query["rebootCountMax"]);

        // Dynamic device property filters: any query param starting with "prop."
        var deviceProperties = new Dictionary<string, string>();
        foreach (string? key in query.AllKeys)
        {
            if (key != null && key.StartsWith("prop.", StringComparison.OrdinalIgnoreCase))
            {
                var propName = key.Substring(5);
                var value = query[key];
                if (!string.IsNullOrEmpty(value))
                    deviceProperties[propName] = value;
            }
        }
        if (deviceProperties.Count > 0)
            filter.DeviceProperties = deviceProperties;

        return filter;
    }
}
