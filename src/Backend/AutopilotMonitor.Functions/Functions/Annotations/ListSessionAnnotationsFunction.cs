using System;
using System.Linq;
using System.Net;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Pagination;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.ApplicationInsights;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Annotations
{
    /// <summary>
    /// Cross-tenant evaluation stream over all annotation lanes (the flywheel read:
    /// verdicts per rule, false-positive rates, labeled sessions). Platform scope for the
    /// aggregate; a delegated ("MSP") reader reaches it only on its managed ?tenantId= path
    /// and never sees the platform-internal globaladmin lane.
    /// </summary>
    public class ListSessionAnnotationsFunction
    {
        private readonly ILogger<ListSessionAnnotationsFunction> _logger;
        private readonly ISessionAnnotationRepository _annotationRepo;
        private readonly DetectionOptOutService _optOut;
        private readonly TelemetryClient _telemetry;

        public ListSessionAnnotationsFunction(
            ILogger<ListSessionAnnotationsFunction> logger,
            ISessionAnnotationRepository annotationRepo,
            DetectionOptOutService optOut,
            TelemetryClient telemetry)
        {
            _logger = logger;
            _annotationRepo = annotationRepo;
            _optOut = optOut;
            _telemetry = telemetry;
        }

        [Function("ListSessionAnnotations")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "global/session-annotations")] HttpRequestData req)
        {
            try
            {
                // Authentication + GlobalReadOrAdmin authorization enforced by PolicyEnforcementMiddleware
                var requestCtx = req.GetRequestContext();
                var callerTenantId = TenantHelper.GetTenantId(req);

                var query = req.Query;
                var parsed = SessionAnnotationsPagination.ParseQuery(query);
                if (parsed.Error != null)
                {
                    return await req.BadRequestAsync(parsed.Error);
                }

                string? azureToken = null;
                if (parsed.Continuation != null)
                {
                    if (!SessionAnnotationsPagination.TryAcceptContinuation(
                            parsed, callerTenantId, out azureToken, out var rejectReason))
                    {
                        _logger.LogWarning("ListSessionAnnotations: continuation rejected ({Reason})", rejectReason);
                        return await req.BadRequestAsync($"Invalid continuation token ({rejectReason}). Restart pagination from the first page.");
                    }
                }

                // Not only GA/Reader reach this route: the delegated ("MSP") read rescue admits a
                // delegated caller on its managed ?tenantId= path. The platform-internal globaladmin
                // lane stays global-scope-only, so it is excluded for everyone else.
                var hidden = await _optOut.HiddenTenantsAsync(requestCtx, parsed.FilterTenantId);
                var page = await _annotationRepo.QueryPageAsync(
                    parsed.FilterTenantId, parsed.Lane, parsed.Verdict, parsed.RuleId, parsed.Query,
                    parsed.DateFrom, parsed.DateTo, parsed.PageSize, azureToken, hidden,
                    excludeGlobalAdminLane: !requestCtx.HasGlobalScope);
                ScanPageTelemetry.TrackPartial(
                    _telemetry, SessionAnnotationsPagination.GlobalBasePath, "annotations:global", parsed.PageSize,
                    freeText: parsed.Query != null, page);

                string? nextLink = null;
                if (!string.IsNullOrEmpty(page.NextRawToken))
                {
                    var wireToken = SessionAnnotationsPagination.EncodeContinuation(
                        parsed, callerTenantId, page.NextRawToken!);
                    nextLink = SessionAnnotationsPagination.BuildNextLink(parsed, wireToken);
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
                return await req.InternalServerErrorAsync(_logger, ex, "ListSessionAnnotations");
            }
        }
    }
}
