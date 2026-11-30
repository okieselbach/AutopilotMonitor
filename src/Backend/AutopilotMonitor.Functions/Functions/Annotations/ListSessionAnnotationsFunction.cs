using System;
using System.Linq;
using System.Net;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Pagination;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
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

        public ListSessionAnnotationsFunction(
            ILogger<ListSessionAnnotationsFunction> logger,
            ISessionAnnotationRepository annotationRepo,
            DetectionOptOutService optOut)
        {
            _logger = logger;
            _annotationRepo = annotationRepo;
            _optOut = optOut;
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
                var (items, nextRawToken) = await _annotationRepo.QueryPageAsync(
                    parsed.FilterTenantId, parsed.Lane, parsed.Verdict, parsed.RuleId, parsed.Query,
                    parsed.DateFrom, parsed.DateTo, parsed.PageSize, azureToken,
                    excludeGlobalAdminLane: !requestCtx.HasGlobalScope);
                var hidden = await _optOut.HiddenTenantsAsync(requestCtx, parsed.FilterTenantId);
                items = DetectionOptOutService.Without(items, hidden, a => a.TenantId);

                string? nextLink = null;
                if (!string.IsNullOrEmpty(nextRawToken))
                {
                    var wireToken = SessionAnnotationsPagination.EncodeContinuation(
                        parsed, callerTenantId, nextRawToken!);
                    nextLink = SessionAnnotationsPagination.BuildNextLink(parsed, wireToken);
                }

                return await req.OkAsync(new SessionAnnotationListResponse
                {
                    Success = true,
                    Count = items.Count,
                    Annotations = items.Select(AnnotationWire.ToWireWithScope).ToList(),
                    NextLink = nextLink,
                });
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, "ListSessionAnnotations");
            }
        }
    }
}
