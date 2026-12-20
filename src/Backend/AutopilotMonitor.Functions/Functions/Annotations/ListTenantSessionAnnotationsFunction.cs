using System;
using System.Linq;
using System.Net;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Pagination;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.ApplicationInsights;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Annotations
{
    /// <summary>
    /// Tenant-scoped annotation list — backs the portal's Annotations overview page
    /// ("which sessions has my team already judged?"). Same filter surface as the global
    /// evaluation stream, always bound to the middleware-validated target tenant. The
    /// platform-internal globaladmin lane is excluded in the OData query for callers
    /// without global scope, so hidden rows never consume page budget.
    /// </summary>
    public class ListTenantSessionAnnotationsFunction
    {
        private readonly ILogger<ListTenantSessionAnnotationsFunction> _logger;
        private readonly ISessionAnnotationRepository _annotationRepo;
        private readonly TelemetryClient _telemetry;

        public ListTenantSessionAnnotationsFunction(
            ILogger<ListTenantSessionAnnotationsFunction> logger,
            ISessionAnnotationRepository annotationRepo,
            TelemetryClient telemetry)
        {
            _logger = logger;
            _annotationRepo = annotationRepo;
            _telemetry = telemetry;
        }

        // Route lives under the /api/sessions prefix so the platform cert-exclusion list
        // (Azure-portal-only config) needs no new entry — same convention as
        // /api/diagnostics/files. Three segments on purpose: a two-segment literal
        // ("sessions/annotations") would be eaten by the sibling "sessions/{sessionId}"
        // template (see the /api/stats/sessions incident note in lib/api.ts).
        [Function("ListTenantSessionAnnotations")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "sessions/annotations/list")] HttpRequestData req)
        {
            try
            {
                // Authentication + MemberRead authorization enforced by PolicyEnforcementMiddleware
                var requestCtx = req.GetRequestContext();
                var callerTenantId = TenantHelper.GetTenantId(req);

                var query = req.Query;
                var parsedRaw = SessionAnnotationsPagination.ParseQuery(query);
                if (parsedRaw.Error != null)
                {
                    return await req.BadRequestAsync(parsedRaw.Error);
                }

                // The tenant filter is never caller-chosen here: TargetTenantId is the
                // middleware-validated scope (own tenant; the ?tenantId drill-in is validated
                // there too). A body/query value can never widen it.
                var parsed = new SessionAnnotationsPagination.Parsed
                {
                    FilterTenantId = requestCtx.TargetTenantId,
                    Lane = parsedRaw.Lane,
                    Verdict = parsedRaw.Verdict,
                    RuleId = parsedRaw.RuleId,
                    Query = parsedRaw.Query,
                    DateFrom = parsedRaw.DateFrom,
                    DateTo = parsedRaw.DateTo,
                    PageSize = parsedRaw.PageSize,
                    Continuation = parsedRaw.Continuation,
                };

                string? azureToken = null;
                if (parsed.Continuation != null)
                {
                    if (!SessionAnnotationsPagination.TryAcceptContinuation(
                            parsed, callerTenantId, out azureToken, out var rejectReason))
                    {
                        _logger.LogWarning("ListTenantSessionAnnotations: continuation rejected ({Reason})", rejectReason);
                        return await req.BadRequestAsync($"Invalid continuation token ({rejectReason}). Restart pagination from the first page.");
                    }
                }

                // One named tenant: the detection-improvement opt-out never applies here.
                var page = await _annotationRepo.QueryPageAsync(
                    parsed.FilterTenantId, parsed.Lane, parsed.Verdict, parsed.RuleId, parsed.Query,
                    parsed.DateFrom, parsed.DateTo, parsed.PageSize, azureToken, Array.Empty<string>(),
                    excludeGlobalAdminLane: !requestCtx.HasGlobalScope);
                ScanPageTelemetry.TrackPartial(
                    _telemetry, SessionAnnotationsPagination.TenantBasePath, "annotations:tenant", parsed.PageSize,
                    freeText: parsed.Query != null, page);

                string? nextLink = null;
                if (!string.IsNullOrEmpty(page.NextRawToken))
                {
                    var wireToken = SessionAnnotationsPagination.EncodeContinuation(
                        parsed, callerTenantId, page.NextRawToken!);
                    nextLink = SessionAnnotationsPagination.BuildNextLink(
                        parsed, wireToken, SessionAnnotationsPagination.TenantBasePath);
                }

                return await req.OkAsync(new SessionAnnotationListResponse
                {
                    Success = true,
                    Count = page.Items.Count,
                    Annotations = page.Items.Select(AnnotationWire.ToWireWithScope).ToList(),
                    NextLink = nextLink,
                    Partial = page.Partial ? true : null,
                });
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, "ListTenantSessionAnnotations");
            }
        }
    }
}
