using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Admin
{
    /// <summary>
    /// <c>POST /api/maintenance/trigger</c> — a Global Admin requests a maintenance run (D-460): the tasks the body
    /// names, or every task (<c>all</c>, or no body). The run takes minutes, so the request only queues it: <c>202</c>
    /// with the run id and the tasks in run order, <c>400</c> for a selection or date the catalog refuses
    /// (<see cref="MaintenanceRunSelection"/>), <c>409</c> with <c>Retry-After</c> while a run is active, <c>500</c> when
    /// the enqueue failed — never a hollow success. The run reports through the <c>Maintenance*</c> ops events and
    /// <c>GET maintenance/tasks</c>.
    /// </summary>
    public class TriggerMaintenanceFunction
    {
        /// <summary>When to ask again after a 409: a timer run takes a few minutes.</summary>
        internal const int RetryAfterSeconds = 120;

        private readonly ILogger<TriggerMaintenanceFunction> _logger;
        private readonly IMaintenanceTriggerProducer _producer;
        private readonly MaintenanceRunGate _runGate;
        private readonly TimeProvider _time;

        public TriggerMaintenanceFunction(
            ILogger<TriggerMaintenanceFunction> logger,
            IMaintenanceTriggerProducer producer,
            MaintenanceRunGate runGate,
            TimeProvider? time = null)
        {
            _logger = logger;
            _producer = producer;
            _runGate = runGate;
            _time = time ?? TimeProvider.System;
        }

        /// <summary>Body (optional): <c>{ "tasks": ["aggregateMetrics", …] }</c> or <c>{ "all": true }</c>, each with an optional <c>"date": "yyyy-MM-dd"</c>.</summary>
        [Function("TriggerMaintenance")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "maintenance/trigger")] HttpRequestData req,
            FunctionContext context)
        {
            // Authentication + GlobalAdminOnly authorization enforced by PolicyEnforcementMiddleware
            var userEmail = TenantHelper.GetUserIdentifier(req) ?? "GlobalAdmin";
            var ct = context.CancellationToken;

            try
            {
                var read = await req.ReadOptionalAsync<TriggerMaintenanceRequest>();
                if (read.Error != null) return read.Error;

                var now = _time.GetUtcNow();
                var selection = MaintenanceRunSelection.Resolve(read.Value, now);
                if (selection.Error != null)
                    return await req.BadRequestAsync(selection.Error, hint: selection.Hint);

                if (await _runGate.IsRunActiveAsync(ct))
                    return await req.ErrorAsync(HttpStatusCode.Conflict, Constants.ApiErrorCodes.Conflict,
                        "A maintenance run is active.",
                        hint: "Request the run again once it has finished; GET maintenance/tasks shows the task it is on.",
                        retryAfterSeconds: RetryAfterSeconds);

                var runId = Guid.NewGuid().ToString("N");
                await _producer.EnqueueAsync(new MaintenanceTriggerEnvelope
                {
                    RunId = runId,
                    TriggeredBy = userEmail,
                    Tasks = selection.Tasks?.ToList(),
                    TargetDate = selection.TargetDate,
                }, ct);

                var tasks = selection.Resolved.ToList();
                _logger.LogInformation("TriggerMaintenance: run {RunId} queued (triggeredBy={TriggeredBy}, tasks={Tasks}, date={Date:yyyy-MM-dd})",
                    runId, userEmail, selection.Tasks == null ? MaintenanceRunner.RequestedAll : string.Join(",", tasks), selection.TargetDate);

                return await req.JsonAsync(HttpStatusCode.Accepted, new TriggerMaintenanceResponse
                {
                    Message = "Maintenance run queued",
                    RunId = runId,
                    TriggeredBy = userEmail,
                    TriggeredAt = now.UtcDateTime,
                    Tasks = tasks,
                    TargetDate = selection.TargetDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                });
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, "TriggerMaintenance");
            }
        }
    }
}
