using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using Microsoft.Azure.Functions.Worker;

namespace AutopilotMonitor.Functions.Functions.Infrastructure
{
    /// <summary>
    /// Asks the Function App for devices for its health every two minutes
    /// (<see cref="DeviceApiAvailabilityProbe"/>). The app that runs the timers asks the other
    /// app, so only a deployment with both does it (<see cref="BackendRoleSetting.ProbesDeviceApi"/>).
    /// </summary>
    public class DeviceApiAvailabilityTimerFunction
    {
        private readonly DeviceApiAvailabilityProbe _probe;
        private readonly BackendProcessShape _shape;

        public DeviceApiAvailabilityTimerFunction(DeviceApiAvailabilityProbe probe, BackendProcessShape shape)
        {
            _probe = probe;
            _shape = shape;
        }

        /// <summary>
        /// NCRONTAB "0 */2 * * * *": every two minutes. The platform gives up an idle process of
        /// the app for devices after a few minutes (measured: 3 to 6). At this pace one stays up,
        /// and with it the queue polling workers, which only that app runs.
        /// </summary>
        [Function("DeviceApiAvailabilityTimer")]
        public async Task Run([TimerTrigger("0 */2 * * * *")] object timer, CancellationToken ct)
        {
            if (!_shape.Role.ProbesDeviceApi())
                return;

            await _probe.RunAsync(ct);
        }
    }
}
