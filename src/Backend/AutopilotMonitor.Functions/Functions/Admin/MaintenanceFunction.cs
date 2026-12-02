using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services.Maintenance;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Admin
{
    /// <summary>
    /// The 2-hour maintenance timer: runs the catalog tasks that are due (D-460). Which task runs when is the catalog's
    /// cadence (<see cref="MaintenanceTaskCatalog"/>); the run itself is <see cref="MaintenanceRunner"/>.
    /// </summary>
    public class MaintenanceFunction
    {
        private readonly MaintenanceRunner _runner;
        private readonly ILogger<MaintenanceFunction> _logger;

        public MaintenanceFunction(MaintenanceRunner runner, ILogger<MaintenanceFunction> logger)
        {
            _runner = runner;
            _logger = logger;
        }

        /// <summary>
        /// Every even UTC hour (NCRONTAB {second} {minute} {hour} {day} {month} {day-of-week}). The ticks are the cadence
        /// anchors: a task's period starts on one of them, and the run that falls in a period does what is still due in it.
        /// </summary>
        [Function("Maintenance")]
        public async Task Run([TimerTrigger("0 0 */2 * * *")] object timer, CancellationToken cancellationToken)
        {
            _logger.LogInformation("Maintenance timer trigger fired");
            await _runner.RunScheduledAsync(cancellationToken);
        }
    }
}
