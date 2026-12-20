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

namespace AutopilotMonitor.Functions.Functions.Sessions
{
    public class GetAllSessionsFunction
    {
        private readonly ILogger<GetAllSessionsFunction> _logger;
        private readonly ISessionRepository _sessionRepo;
        private readonly DetectionOptOutService _optOut;

        public GetAllSessionsFunction(
            ILogger<GetAllSessionsFunction> logger,
            ISessionRepository sessionRepo,
            DetectionOptOutService optOut)
        {
            _logger = logger;
            _sessionRepo = sessionRepo;
            _optOut = optOut;
        }

        [Function("GetAllSessions")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "global/sessions")] HttpRequestData req)
        {
            _logger.LogInformation("GetAllSessions function processing request (Global Admin Mode)");

            try
            {
                // Authentication + authorization enforced by PolicyEnforcementMiddleware (GlobalReadOrDelegatedSubset).
                var userEmail = TenantHelper.GetUserIdentifier(req);
                var callerTenantId = TenantHelper.GetTenantId(req);
                var query = req.Query;

                // Delegated ("MSP") callers are admitted by the subset tier with AllowedTenantIds set; the
                // aggregate (no ?tenantId=) is then bounded to that managed subset. Null for GA/Reader = all
                // tenants. When a single ?tenantId= IS named, the repo takes the single-tenant path and this
                // bound is irrelevant (the middleware already validated the target is in the caller's scope).
                var allowedTenantIds = req.GetRequestContext().AllowedTenantIds;

                var parsed = SessionListPagination.ParseQuery(query, acceptFilterTenantId: true);
                if (parsed.Error != null)
                {
                    return await req.BadRequestAsync(parsed.Error);
                }

                if (!string.IsNullOrEmpty(parsed.FilterTenantId) && !Guid.TryParse(parsed.FilterTenantId, out _))
                {
                    return await req.BadRequestAsync("Invalid tenantId format");
                }

                _logger.LogInformation(
                    "Fetching sessions cross-tenant (filterTenantId={FilterTenant}, user={User}, days={Days}, pageSize={PageSize}, hasContinuation={HasContinuation})",
                    parsed.FilterTenantId ?? "none", userEmail, parsed.Days, parsed.PageSize, parsed.Continuation != null);

                string? azureToken = null;
                if (parsed.Continuation != null)
                {
                    if (!SessionListPagination.TryAcceptContinuation(
                            parsed.Continuation, scope: "sessions:global",
                            callerTenantId: callerTenantId, days: parsed.Days,
                            filterTenantId: parsed.FilterTenantId,
                            out azureToken, out var rejectReason))
                    {
                        _logger.LogWarning("GetAllSessions: continuation rejected ({Reason})", rejectReason);
                        return await req.BadRequestAsync($"Invalid continuation token ({rejectReason}). Restart pagination from the first page.");
                    }
                }

                // The request token ends the per-tenant fan-out when the browser tab closes or
                // the caller gives up — a cross-tenant page nobody reads must not keep 32 queries alive.
                // Hidden tenants leave before the fan-out, so the page still holds pageSize sessions.
                var hidden = await _optOut.HiddenTenantsAsync(req.GetRequestContext(), parsed.FilterTenantId);
                var page = await _sessionRepo.GetAllSessionsPageAsync(
                    parsed.FilterTenantId, parsed.Days, parsed.PageSize, azureToken, allowedTenantIds,
                    hiddenTenantIds: hidden, cancellationToken: req.FunctionContext.CancellationToken);

                string? nextLink = null;
                if (!string.IsNullOrEmpty(page.NextRawToken))
                {
                    var fp = SessionListPagination.Fingerprint(
                        scope: "sessions:global", callerTenantId: callerTenantId,
                        days: parsed.Days, filterTenantId: parsed.FilterTenantId);
                    var wireToken = ContinuationToken.Encode(page.NextRawToken!, callerTenantId, fp);
                    nextLink = SessionListPagination.BuildNextLink(
                        basePath: "/api/global/sessions",
                        pageSize: parsed.PageSize,
                        wireContinuation: wireToken,
                        days: parsed.Days,
                        filterTenantId: parsed.FilterTenantId);
                }

                return await req.OkAsync(new SessionListResponse
                {
                    Success = true,
                    Count = page.Items.Count,
                    Sessions = page.Items,
                    NextLink = nextLink,
                });
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, "GetAllSessions");
            }
        }
    }
}
