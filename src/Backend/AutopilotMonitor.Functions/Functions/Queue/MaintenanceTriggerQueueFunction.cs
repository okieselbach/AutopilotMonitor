using System;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Functions.Services.Queueing;
using AutopilotMonitor.Shared;
using Azure.Storage.Queues.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Queue
{
    /// <summary>
    /// Host-managed consumer of the <c>maintenance-trigger</c> queue (D-460; D-255's self-polling worker before): runs a
    /// requested maintenance run. The host keeps the message invisible while the run goes on, and the run's own time
    /// budget ends it well inside the host's function timeout. A run is never retried blindly, and nothing here throws:
    /// <see cref="MaintenanceRunner"/> reports instead (a failing task on <c>MaintenanceCompleted</c>, a fault around the
    /// tasks as <c>MaintenanceFailed</c>, a request the lease turned away as the last skipped request of
    /// <c>GET maintenance/tasks</c>), and an unreadable message is dropped.
    /// </summary>
    public sealed class MaintenanceTriggerQueueFunction
    {
        private readonly MaintenanceRunner _runner;
        private readonly ILogger<MaintenanceTriggerQueueFunction> _logger;

        public MaintenanceTriggerQueueFunction(MaintenanceRunner runner, ILogger<MaintenanceTriggerQueueFunction> logger)
        {
            _runner = runner;
            _logger = logger;
        }

        [Function("MaintenanceTriggerQueue")]
        public async Task Run(
            [QueueTrigger(Constants.QueueNames.MaintenanceTrigger, Connection = Constants.QueueNames.TriggerConnection)]
            QueueMessage message,
            CancellationToken cancellationToken)
        {
            if (!QueueEnvelopeReader.TryRead<MaintenanceTriggerEnvelope>(
                    message, _logger, out var envelope,
                    validate: e => !string.IsNullOrWhiteSpace(e.TriggeredBy)))
                return;

            var runId = string.IsNullOrWhiteSpace(envelope.RunId) ? Guid.NewGuid().ToString("N") : envelope.RunId!;
            await _runner.RunRequestedAsync(
                new RequestedMaintenanceRun(runId, envelope.TriggeredBy, envelope.Tasks, envelope.TargetDate), cancellationToken);
        }
    }
}
