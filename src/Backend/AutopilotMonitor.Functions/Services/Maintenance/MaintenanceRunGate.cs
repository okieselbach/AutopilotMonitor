using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services.Backup;
using Azure.Storage.Blobs.Specialized;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services.Maintenance
{
    /// <summary>
    /// Single-flight gate for the platform maintenance run: the 2h timer, a requested run and a second host instance
    /// all enter through <see cref="RunExclusiveAsync"/>, so two runs never work on the same tables at the same time.
    /// </summary>
    public class MaintenanceRunGate
    {
        private readonly MaintenanceRunLockStore _lockStore;
        private readonly OpsEventService _opsEvents;
        private readonly ILogger<MaintenanceRunGate> _logger;

        public MaintenanceRunGate(MaintenanceRunLockStore lockStore, OpsEventService opsEvents, ILogger<MaintenanceRunGate> logger)
        {
            _lockStore = lockStore;
            _opsEvents = opsEvents;
            _logger = logger;
        }

        /// <summary>
        /// Read-only probe for the trigger and the task overview: a held lease means a run is active right now, so the
        /// caller is told instead of queuing a request that would only be skipped. It never takes the lease, so a
        /// request at the full hour cannot push the timer's run aside (D-460). Racing the probe is benign: the queued
        /// run lands on the SkippedLocked path and is kept as the last skipped request.
        /// </summary>
        public virtual Task<bool> IsRunActiveAsync(CancellationToken ct = default) => _lockStore.IsLeasedAsync(ct);

        /// <summary>
        /// Runs <paramref name="body"/> under the maintenance-run lease. Returns false without running it when another
        /// run holds the lease (SkippedLocked). The Started event is written AFTER the lease is held, so a skip never
        /// looks like an active run, and the lease is released LAST, so the body's terminal ops event is still
        /// exclusive. The token the body gets is cancelled when the lease cannot be renewed; the runner then stops
        /// between two tasks.
        /// </summary>
        public virtual async Task<bool> RunExclusiveAsync(string triggeredBy, string runId, IReadOnlyList<string> requested,
            Func<CancellationToken, Task> body)
        {
            BlobLeaseClient lease;
            try
            {
                lease = await _lockStore.AcquireLeaseAsync().ConfigureAwait(false);
            }
            catch (LeaseHeldException)
            {
                _logger.LogWarning("Maintenance: lease held by another run — skipping run {RunId} (triggeredBy={TriggeredBy})", runId, triggeredBy);
                await _opsEvents.RecordMaintenanceSkippedLockedAsync(triggeredBy, runId, requested).ConfigureAwait(false);
                return false;
            }

            using var leaseLost = new CancellationTokenSource();
            var leaseHolder = new MaintenanceLeaseHolder(lease, leaseLost, _logger);
            try
            {
                await _opsEvents.RecordMaintenanceStartedAsync(triggeredBy, runId, requested).ConfigureAwait(false);
                await body(leaseLost.Token).ConfigureAwait(false);
                return true;
            }
            finally
            {
                if (leaseHolder.RenewalFailureReason != null)
                    _logger.LogWarning("Maintenance: the run lease could not be renewed during run {RunId} ({Reason}) — the run stopped before its next task",
                        runId, leaseHolder.RenewalFailureReason);
                await leaseHolder.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
