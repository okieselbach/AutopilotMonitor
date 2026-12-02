using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AutopilotMonitor.Functions.Services.Maintenance
{
    /// <summary>
    /// Queue envelope of a requested maintenance run (D-460). The run reports through the <c>Maintenance*</c> ops events
    /// and the task state, both under <see cref="RunId"/>.
    /// </summary>
    public sealed class MaintenanceTriggerEnvelope
    {
        /// <summary>The id the trigger answered with; a message without one gets a fresh id when it is picked up.</summary>
        public string? RunId { get; set; }

        public string TriggeredBy { get; set; } = string.Empty;

        /// <summary>The tasks to run, in catalog order; null = every task (also what a message without a selection means).</summary>
        public List<string>? Tasks { get; set; }

        /// <summary>The day the date-taking tasks work on (UTC date); null = their usual day.</summary>
        public DateTime? TargetDate { get; set; }
    }

    /// <summary>
    /// Producer for a requested maintenance run. <b>Fail-hard</b>: send failures propagate so the HTTP trigger answers
    /// 5xx instead of a hollow 202.
    /// </summary>
    public interface IMaintenanceTriggerProducer
    {
        Task EnqueueAsync(MaintenanceTriggerEnvelope envelope, CancellationToken ct = default);
    }
}
