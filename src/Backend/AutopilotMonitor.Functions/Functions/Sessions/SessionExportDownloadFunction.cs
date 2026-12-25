using System;
using System.Net;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Functions.Services.SessionExport;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Diagnostics;
using AutopilotMonitor.Shared.Models.Deletion;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Sessions
{
    /// <summary>
    /// <c>GET /api/global/session-exports/download?t=…</c>: the export of one session as gzip-compressed JSON
    /// (<see cref="SessionExportDocument"/>), for a caller that holds the ticket but no token (an operator script).
    /// <c>PublicAnonymous</c> in the catalog: authorization and the audit entry happened at mint time
    /// (<see cref="SessionExportTicketFunction"/>, Global Admin, own tenant). The HMAC ticket with
    /// <see cref="DiagnosticsDownloadTicket.SessionExportPurpose"/> is the sole authority here, and tenant and session
    /// come from the ticket alone. The document is built at download time, so it shows the session as it is then.
    /// </summary>
    public class SessionExportDownloadFunction
    {
        private readonly ILogger<SessionExportDownloadFunction> _logger;
        private readonly SessionExportService _export;
        private readonly RateLimitService _rateLimitService;

        public SessionExportDownloadFunction(
            ILogger<SessionExportDownloadFunction> logger,
            SessionExportService export,
            RateLimitService rateLimitService)
        {
            _logger = logger;
            _export = export;
            _rateLimitService = rateLimitService;
        }

        [Function("SessionExportDownload")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "global/session-exports/download")] HttpRequestData req,
            FunctionContext context)
        {
            var (reject, ticket) = await TicketDownloadPrelude.RunAsync(
                req, _rateLimitService, _logger, "export_ticket_download", DiagnosticsDownloadTicket.SessionExportPurpose);
            if (reject != null)
                return reject;

            var tenantId = ticket.TenantId;
            var sessionId = ticket.BlobName;
            try
            {
                var build = await _export.BuildAsync(tenantId, sessionId, context.CancellationToken);
                if (build.BeingDeleted)
                    return await req.ConflictAsync($"Session {sessionId} is being deleted.");
                if (build.Document == null)
                {
                    _logger.LogWarning("SessionExportDownload: session {TenantId}/{SessionId} no longer exists", tenantId, sessionId);
                    return await req.NotFoundAsync($"Session {sessionId} no longer exists.");
                }

                return await req.GzipJsonAttachmentAsync(
                    build.Document, DeletionManifestJson.SerializerOptions, SessionExportTicketFunction.FileName(sessionId), context.CancellationToken);
            }
            catch (DeletionManifestTooLargeException ex)
            {
                _logger.LogWarning(ex, "SessionExportDownload: session {TenantId}/{SessionId} is too large to export", tenantId, sessionId);
                return await req.ErrorAsync(HttpStatusCode.RequestEntityTooLarge, Constants.ApiErrorCodes.PayloadTooLarge,
                    $"Session {sessionId} is too large to export.");
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, $"SessionExportDownload tenant={tenantId} session={sessionId}");
            }
        }
    }
}
