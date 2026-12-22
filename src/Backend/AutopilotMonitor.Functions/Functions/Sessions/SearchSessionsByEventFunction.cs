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

public class SearchSessionsByEventFunction
{
    private readonly ILogger<SearchSessionsByEventFunction> _logger;
    private readonly ISessionRepository _sessionRepo;
    private readonly DetectionOptOutService _optOut;
    private readonly TelemetryClient _telemetry;

    public SearchSessionsByEventFunction(
        ILogger<SearchSessionsByEventFunction> logger, ISessionRepository sessionRepo, DetectionOptOutService optOut, TelemetryClient telemetry)
    {
        _logger = logger;
        _sessionRepo = sessionRepo;
        _optOut = optOut;
        _telemetry = telemetry;
    }

    [Function("SearchSessionsByEvent")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "search/sessions-by-event")] HttpRequestData req)
        => await HandleAsync(req, isTenantScoped: true);

    [Function("SearchSessionsByEventGlobal")]
    public async Task<HttpResponseData> RunGlobal(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "global/search/sessions-by-event")] HttpRequestData req)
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
            var callerTenantId = TenantHelper.GetTenantId(req);

            if (isTenantScoped)
            {
                tenantId = callerTenantId;
                filterTenantId = null;
                scope = "search-by-event:tenant";
                basePath = "/api/search/sessions-by-event";
            }
            else
            {
                filterTenantId = query["tenantId"];
                tenantId = string.IsNullOrEmpty(filterTenantId) ? null : filterTenantId;
                scope = "search-by-event:global";
                basePath = "/api/global/search/sessions-by-event";
            }

            var eventType = query["eventType"];
            if (string.IsNullOrEmpty(eventType))
            {
                return await req.BadRequestAsync("eventType is required");
            }

            // The window bounds the session's start, as on search/sessions.
            if (!QueryParams.TryUtcInstant(query["startedAfter"], "startedAfter", out var startedAfter, out var windowError)
                || !QueryParams.TryUtcInstant(query["startedBefore"], "startedBefore", out var startedBefore, out windowError))
            {
                return await req.BadRequestAsync(windowError!);
            }

            var pagination = SearchSessionsByEventPagination.ParsePagination(query);
            if (pagination.Error != null)
            {
                return await req.BadRequestAsync(pagination.Error);
            }

            string? azureToken = null;
            if (pagination.Continuation != null)
            {
                if (!SearchSessionsByEventPagination.TryAcceptContinuation(
                        pagination.Continuation, scope, callerTenantId, filterTenantId, eventType, startedAfter, startedBefore,
                        SearchSessionsByEventPagination.MergesTenants(tenantId, startedAfter, startedBefore),
                        out azureToken, out var rejectReason))
                {
                    _logger.LogWarning("SearchSessionsByEvent: continuation rejected ({Reason})", rejectReason);
                    return await req.BadRequestAsync($"Invalid continuation token ({rejectReason}). Restart pagination from the first page.");
                }
            }

            var hidden = await _optOut.HiddenTenantsAsync(req, tenantId);
            var page = await _sessionRepo.SearchSessionsByEventPageAsync(
                tenantId, eventType, startedAfter, startedBefore, pagination.PageSize, azureToken, hidden);
            ScanPageTelemetry.TrackPartial(_telemetry, basePath, scope, pagination.PageSize, freeText: false, page);

            // fields= keeps the named SessionSummary keys (the keys of search/sessions); the nextLink
            // echoes it, so every page keeps the projection.
            var fieldsParam = query["fields"];
            IReadOnlyList<object> sessionsPayload = !string.IsNullOrEmpty(fieldsParam)
                ? SessionFieldProjection.Project(page.Items, fieldsParam!)
                : page.Items;

            string? nextLink = null;
            if (!string.IsNullOrEmpty(page.NextRawToken))
            {
                var fp = SearchSessionsByEventPagination.Fingerprint(scope, callerTenantId, filterTenantId, eventType, startedAfter, startedBefore);
                var wireToken = ContinuationToken.Encode(page.NextRawToken!, callerTenantId, fp);
                nextLink = SearchSessionsByEventPagination.BuildNextLink(basePath, pagination.PageSize, wireToken, query);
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
            return await req.InternalServerErrorAsync(_logger, ex, "Search sessions by event");
        }
    }
}
