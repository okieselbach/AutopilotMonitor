using System.Net;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Pagination;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Pagination;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Sessions;

public class SearchSessionsFunction
{
    private readonly ILogger<SearchSessionsFunction> _logger;
    private readonly ISessionRepository _sessionRepo;
    private readonly DetectionOptOutService _optOut;

    public SearchSessionsFunction(ILogger<SearchSessionsFunction> logger, ISessionRepository sessionRepo, DetectionOptOutService optOut)
    {
        _logger = logger;
        _sessionRepo = sessionRepo;
        _optOut = optOut;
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
            // backfill loop into a full scan for nothing (mirrors search/quick's minimum).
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
                        out azureToken, out var rejectReason))
                {
                    _logger.LogWarning("SearchSessions: continuation rejected ({Reason})", rejectReason);
                    return await req.BadRequestAsync($"Invalid continuation token ({rejectReason}). Restart pagination from the first page.");
                }
            }

            var page = await _sessionRepo.SearchSessionsPageAsync(
                tenantId, filter, pagination.PageSize, azureToken);
            var hidden = await _optOut.HiddenTenantsAsync(req.GetRequestContext(), tenantId);
            page = DetectionOptOutService.Without(page, hidden, s => s.TenantId);

            // Optional field projection — when the LLM only needs a few columns
            // (e.g. for counting / aggregation), this prunes the wire payload by
            // 5-20x and avoids the client-side response cap that fat
            // SessionSummary objects routinely trip.
            var fieldsParam = query["fields"];
            IReadOnlyList<object> sessionsPayload = !string.IsNullOrEmpty(fieldsParam)
                ? ProjectSessionFields(page.Items, fieldsParam!)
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

    /// <summary>
    /// Projects SessionSummary objects down to the comma-separated field set. If no
    /// field name matches, returns a sensible default subset so callers passing typos
    /// still get useful data instead of empty objects. The MCP tool find_sessions(by="filters") names
    /// these keys in the description of its fields argument; a test of the MCP server
    /// compares the two lists.
    /// </summary>
    private static List<Dictionary<string, object?>> ProjectSessionFields(
        IReadOnlyList<SessionSummary> sessions, string fieldsParam)
    {
        var fields = new HashSet<string>(
            fieldsParam.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);
        var projected = new List<Dictionary<string, object?>>(sessions.Count);
        foreach (var s in sessions)
        {
            var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            if (fields.Contains("sessionId")) dict["sessionId"] = s.SessionId;
            if (fields.Contains("tenantId")) dict["tenantId"] = s.TenantId;
            if (fields.Contains("status")) dict["status"] = s.Status.ToString();
            if (fields.Contains("serialNumber")) dict["serialNumber"] = s.SerialNumber;
            if (fields.Contains("manufacturer")) dict["manufacturer"] = s.Manufacturer;
            if (fields.Contains("model")) dict["model"] = s.Model;
            if (fields.Contains("deviceName")) dict["deviceName"] = s.DeviceName;
            if (fields.Contains("osBuild")) dict["osBuild"] = s.OsBuild;
            if (fields.Contains("osName")) dict["osName"] = s.OsName;
            if (fields.Contains("startedAt")) dict["startedAt"] = s.StartedAt;
            if (fields.Contains("completedAt")) dict["completedAt"] = s.CompletedAt;
            if (fields.Contains("durationSeconds")) dict["durationSeconds"] = s.DurationSeconds;
            if (fields.Contains("currentPhase")) dict["currentPhase"] = s.CurrentPhase;
            if (fields.Contains("failureReason")) dict["failureReason"] = s.FailureReason;
            if (fields.Contains("eventCount")) dict["eventCount"] = s.EventCount;
            if (fields.Contains("enrollmentType")) dict["enrollmentType"] = s.EnrollmentType;
            if (fields.Contains("isPreProvisioned")) dict["isPreProvisioned"] = s.IsPreProvisioned;
            if (fields.Contains("isUserDriven")) dict["isUserDriven"] = s.IsUserDriven;
            if (fields.Contains("isHybridJoin")) dict["isHybridJoin"] = s.IsHybridJoin;
            if (fields.Contains("isSelfDeployingProfile")) dict["isSelfDeployingProfile"] = s.IsSelfDeployingProfile;
            if (fields.Contains("isCloudPc")) dict["isCloudPc"] = s.IsCloudPc;
            if (fields.Contains("agentVersion")) dict["agentVersion"] = s.AgentVersion;
            if (fields.Contains("imeAgentVersion")) dict["imeAgentVersion"] = s.ImeAgentVersion;
            if (fields.Contains("geoCountry")) dict["geoCountry"] = s.GeoCountry;
            if (fields.Contains("geoAsn")) dict["geoAsn"] = s.GeoAsn;
            if (fields.Contains("geoAsOrg")) dict["geoAsOrg"] = s.GeoAsOrg;
            if (fields.Contains("rebootCount")) dict["rebootCount"] = s.RebootCount;
            if (fields.Contains("avgApiLatencyMs")) dict["avgApiLatencyMs"] = s.AvgApiLatencyMs;
            if (fields.Contains("apiRequestCount")) dict["apiRequestCount"] = s.ApiRequestCount;
            if (fields.Contains("connectionType")) dict["connectionType"] = s.ConnectionType;
            if (fields.Contains("deviceEndpoint")) dict["deviceEndpoint"] = s.DeviceEndpoint;
            if (fields.Contains("endpointFallbackReason")) dict["endpointFallbackReason"] = s.EndpointFallbackReason;
            if (fields.Contains("autopilotGroupTag")) dict["autopilotGroupTag"] = s.AutopilotGroupTag;
            if (fields.Contains("autopilotPurchaseOrderId")) dict["autopilotPurchaseOrderId"] = s.AutopilotPurchaseOrderId;
            if (fields.Contains("autopilotDisplayName")) dict["autopilotDisplayName"] = s.AutopilotDisplayName;
            if (fields.Contains("autopilotDeviceId")) dict["autopilotDeviceId"] = s.AutopilotDeviceId;
            if (fields.Contains("autopilotUserAssigned")) dict["autopilotUserAssigned"] = s.AutopilotUserAssigned;

            if (dict.Count == 0)
            {
                // No field name matched — fall back to a lean default set.
                dict["sessionId"] = s.SessionId;
                dict["tenantId"] = s.TenantId;
                dict["status"] = s.Status.ToString();
                dict["startedAt"] = s.StartedAt;
            }
            projected.Add(dict);
        }
        return projected;
    }
}
