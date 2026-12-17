using System.Net;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Sessions
{
    public class GetSessionFunction
    {
        private readonly ILogger<GetSessionFunction> _logger;
        private readonly ISessionRepository _sessionRepo;
        private readonly DetectionOptOutService _optOut;
        private readonly TenantConfigurationService _tenantConfig;
        private readonly AdminConfigurationService _adminConfig;

        public GetSessionFunction(
            ILogger<GetSessionFunction> logger,
            ISessionRepository sessionRepo,
            DetectionOptOutService optOut,
            TenantConfigurationService tenantConfig,
            AdminConfigurationService adminConfig)
        {
            _logger = logger;
            _sessionRepo = sessionRepo;
            _optOut = optOut;
            _tenantConfig = tenantConfig;
            _adminConfig = adminConfig;
        }

        [Function("GetSession")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "sessions/{sessionId}")] HttpRequestData req,
            string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return await req.BadRequestAsync("SessionId is required");
            }

            var sessionPrefix = $"[Session: {sessionId.Substring(0, Math.Min(8, sessionId.Length))}]";

            try
            {
                // Authentication + MemberRead authorization enforced by PolicyEnforcementMiddleware.
                // Cross-tenant access check handled by middleware (TargetTenantId); global-scope
                // callers resolve the session's owning tenant upfront (point-read).
                var requestCtx = req.GetRequestContext();
                var effectiveTenantId = await requestCtx.ResolveSessionScopeAsync(_sessionRepo, sessionId);

                var session = await _sessionRepo.GetSessionAsync(effectiveTenantId, sessionId);

                if (session == null)
                {
                    return await req.NotFoundAsync($"Session {sessionId} not found");
                }

                return await req.OkAsync(new GetSessionResponse
                {
                    Success = true,
                    Session = session,
                    // A read by id is the support path: platform roles get the session, marked support-only
                    // when its tenant withdrew detection-improvement analysis.
                    TenantDetectionImprovementOptOut =
                        requestCtx.HasGlobalScope && await _optOut.IsOptedOutAsync(effectiveTenantId) ? true : null,
                    PeerBenchmarkGroup = await PeerBenchmarkGroupAsync(requestCtx, effectiveTenantId, session),
                });
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, $"Get session '{sessionId}'");
            }
        }

        /// <summary>
        /// The session's peer benchmark group, only for a caller who sees the comparison of the session's tenant
        /// (<see cref="PeerBenchmarkVisibility"/>, the rule of the peer benchmark route). A view-only tenant's virtual
        /// machines have a group, as in its comparison. The page needs it only for a hint, so a failed read leaves it
        /// out instead of failing the session.
        /// </summary>
        private async Task<string?> PeerBenchmarkGroupAsync(RequestContext requestCtx, string tenantId, SessionSummary session)
        {
            try
            {
                var config = await _tenantConfig.GetConfigurationIfExistsAsync(tenantId);
                if (config == null) return null;
                var switchOn = (await _adminConfig.GetConfigurationAsync()).PeerBenchmarkVisibleToTenants;
                return PeerBenchmarkVisibility.IsVisible(switchOn, requestCtx.IsGlobalAdmin, config)
                    ? PeerBenchmarkRules.GroupOf(session, config.PeerBenchmarkViewOnly)
                    : null;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Peer benchmark group of session {SessionId} left out: the configuration could not be read",
                    session.SessionId);
                return null;
            }
        }
    }
}
