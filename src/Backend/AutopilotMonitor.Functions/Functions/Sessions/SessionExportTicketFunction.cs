using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Functions.Raw;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Functions.Services.SessionExport;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Diagnostics;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Deletion;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Sessions
{
    /// <summary>
    /// <c>POST /api/global/sessions/{sessionId}/export-ticket</c>: a short-lived download URL for every stored row of one
    /// session (<see cref="SessionExportDownloadFunction"/>). Global Admin only (catalog entry plus the in-body re-check),
    /// and only for a session of the caller's own tenant: the tenant comes from the token, and only that partition is
    /// read, so a session of another tenant is never looked up. A session from elsewhere is copied into the own tenant
    /// first (<c>global/sessions/{sessionId}/copy</c>), which replaces its identities.
    /// <para>
    /// The ticket binds tenant and session with <see cref="DiagnosticsDownloadTicket.SessionExportPurpose"/>. The audit
    /// entry is written here, because the download is anonymous: no entry, no ticket.
    /// </para>
    /// </summary>
    public class SessionExportTicketFunction
    {
        public const string DestinationLabel = "SessionExport";

        private readonly ILogger<SessionExportTicketFunction> _logger;
        private readonly ISessionDeletionInventoryReader _reader;
        private readonly IMaintenanceRepository _audit;

        public SessionExportTicketFunction(
            ILogger<SessionExportTicketFunction> logger,
            ISessionDeletionInventoryReader reader,
            IMaintenanceRepository audit)
        {
            _logger = logger;
            _reader = reader;
            _audit = audit;
        }

        internal static string FileName(string sessionId) => $"session-export_{sessionId}.json.gz";

        [Function("SessionExportTicket")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "global/sessions/{sessionId}/export-ticket")] HttpRequestData req,
            string sessionId,
            FunctionContext context)
        {
            if (await RawGlobalAdminGate.DenyUnlessGlobalAdminAsync(req, context) is { } denied)
                return denied;

            if (!Guid.TryParse(sessionId, out var parsed))
                return await req.BadRequestAsync("sessionId must be a GUID.");
            var session = parsed.ToString("D");

            try
            {
                var tenantId = TenantHelper.GetTenantId(req).ToLowerInvariant();
                var row = await _reader.GetSessionRowAsync(tenantId, session, context.CancellationToken);
                if (row == null)
                {
                    return await req.NotFoundAsync(
                        $"Session {session} was not found in your own tenant; only sessions of your own tenant are exported.",
                        hint: "For a session of another tenant, copy it into your own tenant first with manage_session(action=\"copy\"), then export the copy.");
                }
                if (SessionDeletionState.IsLocked(row.GetString("DeletionState")))
                    return await req.ConflictAsync($"Session {session} is being deleted.");

                var actor = TenantHelper.GetUserIdentifier(req);
                var issuedAt = DateTimeOffset.UtcNow;
                var expiresAt = issuedAt.Add(DiagnosticsDownloadTicket.DefaultTtl).UtcDateTime;
                var recorded = await _audit.LogAuditEntryAsync(
                    Constants.AuditGlobalTenantId,
                    action: SessionExportService.AuditAction,
                    entityType: "Session",
                    entityId: session,
                    performedBy: actor,
                    details: new Dictionary<string, string>
                    {
                        ["tenantId"] = tenantId,
                        ["sessionId"] = session,
                        ["status"] = row.GetString("Status") ?? string.Empty,
                        ["expiresAt"] = expiresAt.ToString("O", CultureInfo.InvariantCulture),
                    });
                if (!recorded)
                {
                    _logger.LogWarning("SessionExportTicket: audit entry for {TenantId}/{SessionId} failed; no ticket issued", tenantId, session);
                    return await req.ErrorAsync(HttpStatusCode.ServiceUnavailable, Constants.ApiErrorCodes.ServiceUnavailable,
                        "The export could not be recorded in the audit log, so no download link was issued.",
                        hint: "Try again in a minute.", retryAfterSeconds: 60);
                }

                var ticket = DiagnosticsDownloadTicket.Encode(
                    tenantId, session, DestinationLabel, issuedAt, DiagnosticsDownloadTicket.SessionExportPurpose);
                return await req.OkAsync(new SessionExportTicketResponse
                {
                    Success = true,
                    Url = $"/api/global/session-exports/download?t={Uri.EscapeDataString(ticket)}",
                    ExpiresAt = expiresAt,
                    TenantId = tenantId,
                    SessionId = session,
                    FileName = FileName(session),
                });
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, $"SessionExportTicket session={session}");
            }
        }
    }
}
