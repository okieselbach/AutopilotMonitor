using System;
using System.Threading;
using System.Threading.Tasks;

namespace AutopilotMonitor.Functions.Services.Deletion
{
    /// <summary>
    /// Envelope of the <c>session-deletion-maintenance</c> queue: a run a Global Admin asked for, or
    /// the next part of a run that reached its hand-over time. Tiny on purpose — the run has no
    /// per-job state row; the OpsEvents lifecycle
    /// (Started / BudgetExceeded / SkippedLocked / Completed / Failed) is the status surface.
    /// <para>
    /// Without <see cref="ResumeFromTenantId"/> a message is a whole run from the front, which is
    /// also what a build that does not know the field makes of it.
    /// </para>
    /// </summary>
    public sealed class SessionDeletionMaintenanceTriggerEnvelope
    {
        /// <summary>
        /// Who started the run — the requesting Global Admin (UPN) or <c>Timer</c>; every part keeps it.
        /// Flows into the Started OpsEvent.
        /// </summary>
        public string TriggeredBy { get; set; } = string.Empty;

        /// <summary>First tenant of a following part; null = a run from the front.</summary>
        public string? ResumeFromTenantId { get; set; }

        /// <summary>Number of the part within its run, from 1; missing = 1.</summary>
        public int? Part { get; set; }
    }

    /// <summary>
    /// Producer for the <c>session-deletion-maintenance</c> queue. <b>Fail-hard</b>:
    /// SendMessageAsync exceptions propagate so the HTTP trigger can return 5xx — silent
    /// enqueue loss would leave the operator with a 202 and no run ever starting, and a run
    /// without its remaining tenants and without a trace of that.
    /// </summary>
    public interface ISessionDeletionMaintenanceTriggerProducer
    {
        /// <param name="envelope">The run or the part to start.</param>
        /// <param name="visibleAfter">Delay before the message can be picked up; null = at once.</param>
        /// <param name="ct">Cancels the send.</param>
        Task EnqueueAsync(SessionDeletionMaintenanceTriggerEnvelope envelope, TimeSpan? visibleAfter = null, CancellationToken ct = default);
    }
}
