using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Functions.Maintenance;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Functions.Services.Queueing;
using AutopilotMonitor.Shared;
using Azure.Storage.Queues.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Queue
{
    /// <summary>
    /// Host-managed consumer of the <c>session-deletion-maintenance</c> queue: the runs a Global Admin asks for and the
    /// following parts of a long run. The host keeps the message invisible while the part goes on.
    /// <para>
    /// A failing part throws, so the host delivers it again after a minute: it begins with the same tenant, and the
    /// sessions it already queued are in deletion and no longer read. A part that meets another run's lease returns
    /// normally, because that run goes through every tenant itself.
    /// </para>
    /// </summary>
    public sealed class SessionDeletionMaintenanceQueueFunction
    {
        private readonly SessionDeletionMaintenanceFunction _maintenance;
        private readonly ILogger<SessionDeletionMaintenanceQueueFunction> _logger;

        public SessionDeletionMaintenanceQueueFunction(
            SessionDeletionMaintenanceFunction maintenance, ILogger<SessionDeletionMaintenanceQueueFunction> logger)
        {
            _maintenance = maintenance;
            _logger = logger;
        }

        [Function("SessionDeletionMaintenanceQueue")]
        public async Task Run(
            [QueueTrigger(Constants.QueueNames.SessionDeletionMaintenance, Connection = Constants.QueueNames.TriggerConnection)]
            QueueMessage message,
            CancellationToken cancellationToken)
        {
            if (!QueueEnvelopeReader.TryRead<SessionDeletionMaintenanceTriggerEnvelope>(
                    message, _logger, out var envelope,
                    validate: e => !string.IsNullOrWhiteSpace(e.TriggeredBy)))
                return;

            await _maintenance.RunCoreAsync(envelope, cancellationToken);
        }
    }
}
