using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Telemetry;
using AutopilotMonitor.Shared.Models;
using Microsoft.ApplicationInsights;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Admin
{
    /// <summary>
    /// The Ops › Maintenance button "Check tenants in Microsoft Entra": asks Entra's public sign-in metadata
    /// about every tenant and records the answer on each row (region; the not-found mark of D-453). Manual on
    /// purpose, no schedule. Synchronous: about 550 tenants take seconds at <see cref="TenantRegionMaintenance.CheckParallelism"/>
    /// lookups at once, bounded by <see cref="TenantRegionMaintenance.CheckBudget"/>; 409 while a check runs on
    /// this instance. Global Admin only.
    /// </summary>
    public class CheckEntraTenantsFunction
    {
        private readonly TenantRegionMaintenance _tenantRegion;
        private readonly TelemetryClient? _telemetryClient;
        private readonly ILogger<CheckEntraTenantsFunction> _logger;

        public CheckEntraTenantsFunction(
            TenantRegionMaintenance tenantRegion,
            TelemetryClient? telemetryClient,
            ILogger<CheckEntraTenantsFunction> logger)
        {
            _tenantRegion = tenantRegion;
            _telemetryClient = telemetryClient;
            _logger = logger;
        }

        [Function("CheckEntraTenants")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "maintenance/entra-tenant-check")] HttpRequestData req)
        {
            try
            {
                // Deliberately without the caller's cancellation: a closed tab must not cut the check off halfway.
                var result = await _tenantRegion.CheckAllTenantsAsync();
                if (result == null)
                    return await req.ConflictAsync("A tenant check against Microsoft Entra is already running");

                _telemetryClient.TrackEventUnsampled("EntraTenantCheckCompleted", new Dictionary<string, string>
                {
                    { "checked", result.Checked.ToString() },
                    { "found", result.Found.ToString() },
                    { "notFound", result.NotFound.ToString() },
                    { "newlyNotFound", result.NewlyNotFound.ToString() },
                    { "foundAgain", result.FoundAgain.ToString() },
                    { "failed", result.Failed.ToString() },
                    { "unchecked", result.Unchecked.ToString() },
                    { "durationMs", result.DurationMs.ToString() },
                });

                return await req.OkAsync(ToResponse(result, DateTime.UtcNow));
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, "CheckEntraTenants");
            }
        }

        internal static CheckEntraTenantsResponse ToResponse(EntraTenantCheckResult result, DateTime checkedAt) => new()
        {
            Checked = result.Checked,
            Found = result.Found,
            NotFound = result.NotFound,
            NewlyNotFound = result.NewlyNotFound,
            FoundAgain = result.FoundAgain,
            Failed = result.Failed,
            Unchecked = result.Unchecked,
            DurationMs = (int)Math.Min(result.DurationMs, int.MaxValue),
            CheckedAt = checkedAt.ToString("o"),
        };
    }
}
