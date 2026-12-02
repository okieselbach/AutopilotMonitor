using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Admin
{
    /// <summary>
    /// <c>GET /api/maintenance/tasks</c> — the maintenance catalog with every task's cadence, next timer run and last run,
    /// plus whether a run is active, the latest run and the latest request the lease turned away (D-460). Global Admin and
    /// Global Reader; the portal's maintenance card and the MCP read it. Platform-wide, no tenant data.
    /// </summary>
    public class GetMaintenanceTasksFunction
    {
        private readonly ILogger<GetMaintenanceTasksFunction> _logger;
        private readonly IMaintenanceTaskStateStore _state;
        private readonly MaintenanceRunGate _runGate;
        private readonly TimeProvider _time;

        public GetMaintenanceTasksFunction(
            ILogger<GetMaintenanceTasksFunction> logger,
            IMaintenanceTaskStateStore state,
            MaintenanceRunGate runGate,
            TimeProvider? time = null)
        {
            _logger = logger;
            _state = state;
            _runGate = runGate;
            _time = time ?? TimeProvider.System;
        }

        [Function("GetMaintenanceTasks")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "maintenance/tasks")] HttpRequestData req,
            FunctionContext context)
        {
            // Authentication + GlobalReadOrAdmin authorization enforced by PolicyEnforcementMiddleware
            try
            {
                // The lease first, the rows after it: a run writes its finish before it releases the lease, so a run the
                // probe saw end shows its finish in the rows read afterwards (read in parallel, the two would race into a
                // false "interrupted").
                var probedAt = _time.GetUtcNow();
                var leaseHeld = await _runGate.IsRunActiveAsync(context.CancellationToken);
                var tasks = _state.GetTasksAsync();
                var lastRun = _state.GetRunAsync(IMaintenanceTaskStateStore.LastRun);
                var lastSkipped = _state.GetRunAsync(IMaintenanceTaskStateStore.LastSkipped);
                await Task.WhenAll(tasks, lastRun, lastSkipped);

                return await req.OkAsync(Build(MaintenanceTaskCatalog.Definitions, tasks.Result, lastRun.Result, lastSkipped.Result,
                    leaseHeld, probedAt));
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, "GetMaintenanceTasks");
            }
        }

        /// <summary>
        /// The overview: tasks in run order; a skipped request only while it is newer than the latest run, since a later
        /// run may have done what it asked for. <paramref name="leaseHeld"/> was probed at <paramref name="probedAt"/>,
        /// before the rows were read: a run without a finish that started after the probe is running, not interrupted.
        /// </summary>
        internal static MaintenanceTasksResponse Build(
            IReadOnlyList<MaintenanceTaskDefinition> definitions,
            IReadOnlyDictionary<string, MaintenanceTaskStateRow> states,
            MaintenanceRunStateRow? lastRun,
            MaintenanceRunStateRow? lastSkipped,
            bool leaseHeld,
            DateTimeOffset probedAt)
        {
            var unfinished = lastRun != null && lastRun.FinishedAt == null;
            var runActive = leaseHeld || (unfinished && lastRun!.StartedAt >= probedAt);
            return new MaintenanceTasksResponse
            {
                RunActive = runActive,
                LastRun = lastRun == null ? null : ToInfo(lastRun, interrupted: unfinished && !runActive),
                LastSkipped = lastSkipped == null || (lastRun != null && lastSkipped.StartedAt <= lastRun.StartedAt)
                    ? null
                    : ToInfo(lastSkipped, interrupted: false),
                Tasks = definitions.Select(definition =>
                {
                    states.TryGetValue(definition.Name, out var state);
                    return new MaintenanceTaskInfo
                    {
                        Name = definition.Name,
                        Group = definition.Group,
                        Description = definition.Description,
                        PeriodHours = definition.Cadence.PeriodHours,
                        AnchorHourUtc = definition.Cadence.AnchorHourUtc,
                        AcceptsDate = definition.AcceptsDate,
                        NextDueAt = definition.Cadence.NextDue(state?.SettledPeriodStart, probedAt)?.UtcDateTime,
                        LastRun = state == null ? null : new MaintenanceTaskLastRun
                        {
                            RunId = state.LastRunId,
                            TriggeredBy = state.LastTriggeredBy,
                            StartedAt = state.LastStartedAt.UtcDateTime,
                            DurationMs = state.LastDurationMs,
                            Outcome = state.LastOutcome,
                            Summary = state.LastSummary,
                            Error = state.LastError,
                        },
                        LastSucceededAt = state?.LastSucceededAt?.UtcDateTime,
                        ConsecutiveFailures = state?.ConsecutiveFailures ?? 0,
                    };
                }).ToList(),
            };
        }

        /// <param name="interrupted">A run without a finish while no run holds the lease stopped at its current task (host restart, timeout).</param>
        private static MaintenanceRunInfo ToInfo(MaintenanceRunStateRow run, bool interrupted) => new MaintenanceRunInfo
        {
            RunId = run.RunId,
            TriggeredBy = run.TriggeredBy,
            Requested = run.Requested.ToList(),
            StartedAt = run.StartedAt.UtcDateTime,
            CurrentTask = run.CurrentTask,
            FinishedAt = run.FinishedAt?.UtcDateTime,
            Interrupted = interrupted,
        };
    }
}
