using System;
using System.Net;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Config
{
    public class GetTenantConfigurationFunction
    {
        private readonly ILogger<GetTenantConfigurationFunction> _logger;
        private readonly TenantConfigurationService _configService;

        public GetTenantConfigurationFunction(
            ILogger<GetTenantConfigurationFunction> logger,
            TenantConfigurationService configService)
        {
            _logger = logger;
            _configService = configService;
        }

        [Function("GetTenantConfiguration")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "config/{tenantId}")] HttpRequestData req,
            string tenantId)
        {
            try
            {
                // Authentication + MemberRead authorization enforced by PolicyEnforcementMiddleware —
                // Operators/Viewers are admitted for a READ-ONLY view (secrets redacted below).
                var requestCtx = req.GetRequestContext();
                var userIdentifier = requestCtx.UserPrincipalName;

                _logger.LogInformation($"GetTenantConfiguration: {requestCtx.TargetTenantId} by user {userIdentifier}");

                // The tenant's row or an error, never a synthesized default: this answer is the baseline
                // of the settings editor and of every read-modify-write in the portal, and the plain
                // cached read answers a storage failure with defaults. A tenant without a row still
                // gets its default row.
                var config = await _configService.GetConfigurationIfExistsAsync(requestCtx.TargetTenantId)
                    ?? await _configService.GetConfigurationAsync(requestCtx.TargetTenantId);

                // Only a caller with WRITE authority over THIS target tenant sees the full config including
                // DiagnosticsBlobSasUrl / webhook URLs / custom headers (they manage those in the Settings
                // UI). Everyone else admitted to this read tier — an own-tenant Operator/Viewer, a
                // cross-tenant Global Reader, or a delegated reader viewing one of their managed
                // tenants — gets the secrets redacted (returns
                // a copy; the cached instance is never mutated). Redact-by-default: only Global Admin (any
                // tenant) or the tenant's OWN admin clears secrets. The own-tenant check (target == JWT
                // tenant) is what keeps a delegated reader — whose target is a DIFFERENT tenant — redacted
                // even when they happen to be an admin of their own home tenant. This also prevents a
                // "***REDACTED***" placeholder from ever reaching the Settings save round-trip for an
                // own-tenant admin.
                if (ShouldRedact(requestCtx, req.Url.Query))
                    config = config.RedactedCopyForReader();

                var response = req.CreateResponse(HttpStatusCode.OK);
                await response.WriteAsJsonAsync(config);
                return response;
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, "GetTenantConfiguration");
            }
        }

        /// <summary>
        /// Redact-by-default secret clearance for the config GET. Only a caller with WRITE authority over
        /// THIS target tenant sees the unredacted secrets (SAS URLs, webhook URLs, custom headers): a Global
        /// Admin (any tenant), or the tenant's OWN admin. Everyone else admitted to this read tier — an
        /// own-tenant Operator/Viewer (read-only Settings view), a cross-tenant Global Reader, or a
        /// delegated reader viewing one of their managed tenants — is
        /// redacted. The own-tenant check (target == JWT tenant) is what keeps a delegated reader redacted
        /// even when they are an admin of their own home tenant, since their target is a DIFFERENT tenant.
        /// Extracted as a pure static so the security decision is unit-testable without an HttpRequestData mock.
        /// </summary>
        internal static bool CanViewSecrets(RequestContext ctx)
        {
            var ownTenantAdminView = ctx.IsTenantAdmin
                && string.Equals(ctx.TargetTenantId, ctx.TenantId, StringComparison.OrdinalIgnoreCase);
            return ctx.IsGlobalAdmin || ownTenantAdminView;
        }

        /// <summary>
        /// Redaction decision including the ?view=redacted opt-in, which forces the redacted
        /// copy even for callers WITH secret clearance. Exists for the MCP get_tenants(view="config")
        /// tool: a Global Admin's MCP session must never pull clear-text webhook/SAS secrets
        /// into model context. Pure static for unit-testing without an HttpRequestData mock.
        /// </summary>
        internal static bool ShouldRedact(RequestContext ctx, string query)
        {
            var forceRedacted = string.Equals(
                System.Web.HttpUtility.ParseQueryString(query)["view"],
                "redacted", StringComparison.OrdinalIgnoreCase);
            return forceRedacted || !CanViewSecrets(ctx);
        }
    }
}
