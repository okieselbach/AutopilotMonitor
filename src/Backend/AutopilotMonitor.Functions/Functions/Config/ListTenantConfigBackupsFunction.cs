using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Config
{
    /// <summary>
    /// Lists a tenant's pre-write config snapshots — METADATA ONLY. The stored EntityJson
    /// holds the raw row including clear-text secrets (webhook URLs, SAS) and is NEVER
    /// returned here: responses reach model context via MCP. The masked DiffJson is the
    /// only change summary exposed.
    /// </summary>
    public class ListTenantConfigBackupsFunction
    {
        // Above Constants.ConfigBackupKeepCount: the answer has no "more" marker, so it must hold them all.
        private const int MaxListSize = 25;

        private readonly ILogger<ListTenantConfigBackupsFunction> _logger;
        private readonly IConfigBackupRepository _backupRepo;

        public ListTenantConfigBackupsFunction(
            ILogger<ListTenantConfigBackupsFunction> logger,
            IConfigBackupRepository backupRepo)
        {
            _logger = logger;
            _backupRepo = backupRepo;
        }

        [Function("ListTenantConfigBackups")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "config/{tenantId}/backups")] HttpRequestData req,
            string tenantId)
        {
            try
            {
                // Authentication + GlobalAdminOnly authorization enforced by PolicyEnforcementMiddleware.
                var requestCtx = req.GetRequestContext();

                var query = req.Query;
                var max = QueryParams.Int(query["max"], MaxListSize, 1, MaxListSize);

                var backups = await _backupRepo.ListByPartitionAsync(requestCtx.TargetTenantId, max);

                var response = req.CreateResponse(HttpStatusCode.OK);
                await response.WriteAsJsonAsync(new ListTenantConfigBackupsResponse
                {
                    TenantId = requestCtx.TargetTenantId,
                    Backups = backups.Select(b => new TenantConfigBackupItem
                    {
                        BackupId = b.RowKey,
                        BackupTakenAt = b.BackupTakenAt,
                        ChangedBy = b.ChangedBy,
                        Source = b.Source,
                        Reason = b.Reason,
                        Diff = TryParseDiff(StoredSecrets.AuditDetails(b.DiffJson)),
                    }),
                });
                return response;
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, "ListTenantConfigBackups");
            }
        }

        private static Dictionary<string, string>? TryParseDiff(string? diffJson)
        {
            if (string.IsNullOrWhiteSpace(diffJson)) return null;
            try
            {
                return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(diffJson);
            }
            catch (System.Text.Json.JsonException)
            {
                return null; // advisory only — a malformed stored diff must not break the listing
            }
        }
    }
}
