using System;
using System.Diagnostics;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Maintenance;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Maintenance
{
    /// <summary>
    /// The cadence of the stalled-session sweep
    /// (<see cref="MaintenanceService.MarkStalledSessionsAsTimedOutAsync"/>): every hour at minute
    /// 30, so the sweep-induced classification latency is ≤1h (a 5h-silent session is terminalized
    /// after ~6h worst case). A maintenance run does the same sweep only on request
    /// (<c>stalledSessions</c>, D-460). Thresholds (2h silence → Stalled, SessionTimeoutHours →
    /// terminal) live in the sweep.
    /// <para>
    /// No lease/serialization on purpose (unlike <see cref="SessionDeletionMaintenanceFunction"/>):
    /// the sweep is idempotent — terminal states are never overwritten, the silence guard protects
    /// live sessions, and a doubled pass is a no-op — so overlapping with a requested run is harmless.
    /// </para>
    /// </summary>
    public class SessionSweepFunction
    {
        // Minute 30: off the even-hour maintenance ticks. const per repo convention.
        private const string Cron = "0 30 * * * *";

        private readonly MaintenanceService _maintenanceService;
        private readonly OpsEventService _opsEventService;
        private readonly ILogger<SessionSweepFunction> _logger;

        public SessionSweepFunction(
            MaintenanceService maintenanceService,
            OpsEventService opsEventService,
            ILogger<SessionSweepFunction> logger)
        {
            _maintenanceService = maintenanceService;
            _opsEventService = opsEventService;
            _logger = logger;
        }

        [Function("SessionSweep")]
        public async Task Run([TimerTrigger(Cron)] object timer)
        {
            _logger.LogInformation("SessionSweep timer trigger fired");
            var sw = Stopwatch.StartNew();

            // A failed tenant is logged inside the sweep and does not fail the pass (the reporter's
            // figures are for the maintenance run); only a pass that could not run at all is Failed.
            MaintenanceService.SessionSweepResult result;
            try
            {
                result = await _maintenanceService.MarkStalledSessionsAsTimedOutAsync(new MaintenanceTaskReporter());
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to check for stalled sessions");
                await _opsEventService.RecordSessionSweepFailedAsync(ex.Message);
                return;
            }
            sw.Stop();

            await _opsEventService.RecordSessionSweepCompletedAsync(
                result.StalledMarked, result.TimedOut, (int)sw.ElapsedMilliseconds);
        }
    }
}
