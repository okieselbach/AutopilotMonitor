using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Admin
{
    public class DeviceBlockFunction
    {
        private readonly ILogger<DeviceBlockFunction> _logger;
        private readonly BlockedDeviceService _blockedDeviceService;
        private readonly IMaintenanceRepository _maintenanceRepo;
        private readonly OpsEventService _opsEventService;
        private readonly SessionBlockRecorder _sessionBlockRecorder;

        public DeviceBlockFunction(
            ILogger<DeviceBlockFunction> logger,
            BlockedDeviceService blockedDeviceService,
            IMaintenanceRepository maintenanceRepo,
            OpsEventService opsEventService,
            SessionBlockRecorder sessionBlockRecorder)
        {
            _logger = logger;
            _blockedDeviceService = blockedDeviceService;
            _maintenanceRepo = maintenanceRepo;
            _opsEventService = opsEventService;
            _sessionBlockRecorder = sessionBlockRecorder;
        }

        /// <summary>GET /api/devices/blocked?tenantId={tenantId} — list all active blocks for a tenant</summary>
        [Function("GetBlockedDevices")]
        public async Task<HttpResponseData> GetBlockedDevices(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "devices/blocked")] HttpRequestData req)
        {
            try
            {
                // Authentication + GlobalAdminOnly authorization enforced by PolicyEnforcementMiddleware

                var tenantId = req.Query["tenantId"];
                if (string.IsNullOrEmpty(tenantId))
                    return await req.BadRequestAsync("tenantId query parameter is required");

                var blocked = await _blockedDeviceService.GetBlockedDevicesAsync(tenantId);

                var response = req.CreateResponse(HttpStatusCode.OK);
                await response.WriteAsJsonAsync(new BlockedDeviceListResponse { Success = true, Blocked = blocked });
                return response;
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, "DeviceBlock");
            }
        }

        /// <summary>POST /api/devices/block — block a device temporarily</summary>
        [Function("BlockDevice")]
        public async Task<HttpResponseData> BlockDevice(
            [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "devices/block")] HttpRequestData req)
        {
            try
            {
                // Authentication + GlobalAdminOnly authorization enforced by PolicyEnforcementMiddleware
                var userIdentifier = TenantHelper.GetUserIdentifier(req);

                var read = await req.ReadAsync<BlockDeviceRequest>();
                if (read.Error != null) return read.Error;
                var body = read.Value!;

                var tenantId = body.TenantId;
                var serialNumber = body.SerialNumber;
                var durationHours = body.DurationHours ?? 12;
                var reason = body.Reason;
                var action = body.Action ?? "Block";
                var blockedSessionId = NormalizeOptionalSessionId(body.BlockedSessionId);

                if (string.IsNullOrEmpty(tenantId) || string.IsNullOrEmpty(serialNumber))
                    return await req.BadRequestAsync("tenantId and serialNumber are required");

                if (durationHours < 1 || durationHours > 720) // max 30 days
                    return await req.BadRequestAsync("durationHours must be between 1 and 720");

                if (!string.Equals(action, "Block", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(action, "Kill", StringComparison.OrdinalIgnoreCase))
                    return await req.BadRequestAsync("action must be 'Block' or 'Kill'");

                // Normalize casing
                action = string.Equals(action, "Kill", StringComparison.OrdinalIgnoreCase) ? "Kill" : "Block";

                // Read before the block: a Kill without a session widens the block to the whole device
                // and drops the session list it replaces.
                var (alreadyBlocked, _, _, existingSessionIds) = await _blockedDeviceService.IsBlockedAsync(tenantId, serialNumber);

                var blockedAt = DateTime.UtcNow;
                await _blockedDeviceService.BlockDeviceAsync(
                    tenantId, serialNumber, durationHours, userIdentifier, reason, action, blockedSessionId);

                // The operator's reason stays on the platform side; the session record carries only the cause.
                var record = new SessionBlockRecord
                {
                    BlockedAt = blockedAt,
                    Action = action,
                    BlockedUntil = blockedAt.AddHours(durationHours),
                    Cause = SessionBlockCauses.Operator,
                };
                foreach (var sessionId in SessionsToRecord(blockedSessionId, action, alreadyBlocked, existingSessionIds))
                    await _sessionBlockRecorder.RecordAsync(tenantId, sessionId, serialNumber, record);

                var auditFields = new Dictionary<string, string>
                {
                    { "Action", action },
                    { "DurationHours", durationHours.ToString() },
                    { "Reason", reason ?? string.Empty }
                };
                if (blockedSessionId != null)
                    auditFields["BlockedSessionId"] = blockedSessionId;

                await _maintenanceRepo.LogAuditEntryAsync(
                    tenantId,
                    "CREATE",
                    AuditEntityTypes.DeviceBlock,
                    serialNumber,
                    userIdentifier,
                    auditFields
                );

                await _opsEventService.RecordDeviceBlockedAsync(tenantId, serialNumber, reason ?? "No reason", userIdentifier);

                var isKill = action == "Kill";
                _logger.LogWarning(
                    "Global Admin {User} {Action} device {SerialNumber} in tenant {TenantId} for {Hours}h. Reason: {Reason} SessionId: {SessionId}",
                    userIdentifier, isKill ? "issued KILL signal to" : "blocked", serialNumber, tenantId, durationHours, reason, blockedSessionId);

                var response = req.CreateResponse(HttpStatusCode.OK);
                await response.WriteAsJsonAsync(new BlockDeviceResponse
                {
                    Success = true,
                    Message = isKill
                        ? $"Device {serialNumber} issued remote kill signal for {durationHours} hours."
                        : $"Device {serialNumber} blocked for {durationHours} hours.",
                    UnblockAt = DateTime.UtcNow.AddHours(durationHours),
                    Action = action
                });
                return response;
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, "DeviceBlock");
            }
        }

        /// <summary>
        /// DELETE /api/devices/block?serialNumber={serialNumber}&amp;tenantId={tenantId} — unblock a device. The serial
        /// is a query value, never a path segment: serial numbers may contain '/', which the host decodes to a path
        /// separator before any route matches.
        /// </summary>
        [Function("UnblockDevice")]
        public async Task<HttpResponseData> UnblockDevice(
            [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "devices/block")] HttpRequestData req)
        {
            try
            {
                // Authentication + GlobalAdminOnly authorization enforced by PolicyEnforcementMiddleware
                var userIdentifier = TenantHelper.GetUserIdentifier(req);

                var tenantId = req.Query["tenantId"];
                if (string.IsNullOrEmpty(tenantId))
                    return await req.BadRequestAsync("tenantId query parameter is required");

                var serialNumber = req.Query["serialNumber"];
                if (string.IsNullOrEmpty(serialNumber))
                    return await req.BadRequestAsync("serialNumber query parameter is required");

                await _blockedDeviceService.UnblockDeviceAsync(tenantId, serialNumber);

                await _maintenanceRepo.LogAuditEntryAsync(
                    tenantId,
                    "DELETE",
                    AuditEntityTypes.DeviceBlock,
                    serialNumber,
                    userIdentifier
                );

                _logger.LogInformation(
                    "Global Admin {User} unblocked device {SerialNumber} in tenant {TenantId}",
                    userIdentifier, serialNumber, tenantId);

                var response = req.CreateResponse(HttpStatusCode.OK);
                await response.WriteAsJsonAsync(new SuccessMessageResponse { Success = true, Message = $"Device {serialNumber} unblocked." });
                return response;
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, "DeviceBlock");
            }
        }

        // -----------------------------------------------------------------------
        // Helpers
        // -----------------------------------------------------------------------

        /// <summary>
        /// Trims and rejects whitespace/empty sessionIds so the service layer never receives "  " as a valid session token.
        /// </summary>
        /// <summary>
        /// The sessions an operator block is recorded on: the named session, or — for a Kill that
        /// widens an existing session block to the whole device — the sessions that block named.
        /// A whole-device Block names no session and is recorded nowhere.
        /// </summary>
        internal static IReadOnlyList<string> SessionsToRecord(
            string? blockedSessionId, string action, bool alreadyBlocked, string? existingBlockedSessionIds)
        {
            if (blockedSessionId != null)
                return new[] { blockedSessionId };
            if (action != DeviceBlockActions.Kill || !alreadyBlocked || string.IsNullOrWhiteSpace(existingBlockedSessionIds))
                return Array.Empty<string>();
            return existingBlockedSessionIds!
                .Split(',')
                .Select(id => id.Trim())
                .Where(id => id.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        internal static string? NormalizeOptionalSessionId(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            return raw.Trim();
        }
    }
}
