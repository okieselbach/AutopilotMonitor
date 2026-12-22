using System.Net;
using System.Text.Json;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Pagination;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Vulnerability;
using AutopilotMonitor.Shared.Pagination;
using Microsoft.ApplicationInsights;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Sessions;

public class SearchSessionsByCveFunction
{
    private readonly ILogger<SearchSessionsByCveFunction> _logger;
    private readonly ISessionRepository _sessionRepo;
    private readonly DetectionOptOutService _optOut;
    private readonly TelemetryClient _telemetry;

    public SearchSessionsByCveFunction(
        ILogger<SearchSessionsByCveFunction> logger, ISessionRepository sessionRepo, DetectionOptOutService optOut, TelemetryClient telemetry)
    {
        _logger = logger;
        _sessionRepo = sessionRepo;
        _optOut = optOut;
        _telemetry = telemetry;
    }

    [Function("SearchSessionsByCve")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "search/sessions-by-cve")] HttpRequestData req)
        => await HandleAsync(req, isTenantScoped: true);

    [Function("SearchSessionsByCveGlobal")]
    public async Task<HttpResponseData> RunGlobal(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "global/search/sessions-by-cve")] HttpRequestData req)
        => await HandleAsync(req, isTenantScoped: false);

    private async Task<HttpResponseData> HandleAsync(HttpRequestData req, bool isTenantScoped)
    {
        try
        {
            var query = req.Query;

            string? tenantId;
            string? filterTenantId;
            string scope;
            string basePath;
            if (isTenantScoped)
            {
                tenantId = TenantHelper.GetTenantId(req);
                filterTenantId = null;
                scope = "search-by-cve:tenant";
                basePath = "/api/search/sessions-by-cve";
            }
            else
            {
                filterTenantId = query["tenantId"];
                tenantId = string.IsNullOrEmpty(filterTenantId) ? null : filterTenantId;
                scope = "search-by-cve:global";
                basePath = "/api/global/search/sessions-by-cve";
            }

            var cveId = query["cveId"];
            if (string.IsNullOrEmpty(cveId))
            {
                return await req.BadRequestAsync("cveId is required");
            }

            double? minCvssScore = double.TryParse(query["minCvssScore"], out var mcs) ? mcs : null;
            var overallRisk = query["overallRisk"];

            // The window bounds the session's start, as on search/sessions.
            if (!QueryParams.TryUtcInstant(query["startedAfter"], "startedAfter", out var startedAfter, out var windowError)
                || !QueryParams.TryUtcInstant(query["startedBefore"], "startedBefore", out var startedBefore, out windowError))
            {
                return await req.BadRequestAsync(windowError!);
            }

            var pagination = SearchSessionsByCvePagination.ParsePagination(query);
            if (pagination.Error != null)
            {
                return await req.BadRequestAsync(pagination.Error);
            }

            var callerTenantId = TenantHelper.GetTenantId(req);

            string? azureToken = null;
            if (pagination.Continuation != null)
            {
                if (!SearchSessionsByCvePagination.TryAcceptContinuation(
                        pagination.Continuation, scope, callerTenantId, filterTenantId,
                        cveId, minCvssScore, overallRisk, startedAfter, startedBefore,
                        out azureToken, out var rejectReason))
                {
                    _logger.LogWarning("SearchSessionsByCve: continuation rejected ({Reason})", rejectReason);
                    return await req.BadRequestAsync($"Invalid continuation token ({rejectReason}). Restart pagination from the first page.");
                }
            }

            var hidden = await _optOut.HiddenTenantsAsync(req, tenantId);
            var page = await _sessionRepo.SearchSessionsByCvePageAsync(
                tenantId, cveId, minCvssScore, overallRisk, startedAfter, startedBefore, pagination.PageSize, azureToken, hidden);
            ScanPageTelemetry.TrackPartial(_telemetry, basePath, scope, pagination.PageSize, freeText: false, page);

            string? nextLink = null;
            if (!string.IsNullOrEmpty(page.NextRawToken))
            {
                var fp = SearchSessionsByCvePagination.Fingerprint(
                    scope, callerTenantId, filterTenantId, cveId, minCvssScore, overallRisk, startedAfter, startedBefore);
                var wireToken = ContinuationToken.Encode(page.NextRawToken!, callerTenantId, fp);
                nextLink = SearchSessionsByCvePagination.BuildNextLink(basePath, pagination.PageSize, wireToken, query);
            }

            return await req.OkAsync(new CveSessionListResponse
            {
                Success = true,
                Count = page.Items.Count,
                Sessions = BuildRows(page.Items, query["fields"]),
                NextLink = nextLink,
                Partial = page.Partial ? true : null,
            });
        }
        catch (Exception ex)
        {
            return await req.InternalServerErrorAsync(_logger, ex, "Search sessions by CVE");
        }
    }

    /// <summary>The row key that carries the CVE's exposure on the session.</summary>
    internal const string CveKey = "cve";

    // The worker writes with exactly these settings (Program.cs), so a row built here reads like
    // any SessionSummary on the wire.
    private static readonly JsonSerializerOptions WireOptions = ApiJsonOptions.Create();

    /// <summary>
    /// The rows of one page: without fields= the full SessionSummary with cve appended; with
    /// fields= the projection of search/sessions, which carries cve only when the subset names it.
    /// The nextLink echoes fields=, so every page keeps the shape.
    /// </summary>
    internal static IReadOnlyList<object> BuildRows(IReadOnlyList<CveSessionHit> hits, string? fieldsParam)
    {
        if (string.IsNullOrEmpty(fieldsParam))
        {
            return hits.Select(hit =>
            {
                var row = JsonSerializer.SerializeToNode(hit.Session, WireOptions)!.AsObject();
                row[CveKey] = JsonSerializer.SerializeToNode(hit.Exposure, WireOptions);
                return (object)row;
            }).ToList();
        }

        var fields = SessionFieldProjection.ParseKeys(fieldsParam);
        var withCve = fields.Contains(CveKey);
        return hits.Select(hit => (object)SessionFieldProjection.ProjectRow(
            hit.Session, fields, withCve ? row => row[CveKey] = hit.Exposure : null)).ToList();
    }
}
