using System;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services.Monitoring;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models.Deletion;

namespace AutopilotMonitor.Functions.Services.Offboarding
{
    /// <summary>
    /// Default <see cref="IOffboardingReEnumerationGate"/>. The enumeration lists Sessions rows,
    /// and two kinds of deletion do not show up there the way the drain needs them:
    /// <list type="bullet">
    ///   <item>
    ///     A cascade deletes its Sessions row before it is done. From then on a second
    ///     enumeration cannot see it, the drain would not wait for it, and the tenant wipe
    ///     could start underneath it. Its queue message is the only trace, so the whole
    ///     session-deletion queue has to be empty. The count that is read includes the
    ///     messages a worker currently holds, and it never reads lower than the queue is.
    ///   </item>
    ///   <item>
    ///     A session locked in <c>Preparing</c> without a progress blob makes the producer
    ///     answer AlreadyInFlight with a manifest nothing will ever complete (it resumes a
    ///     <c>Preparing</c> row only when snapshot and progress blob both exist), and the
    ///     drain would wait for it until it times out. The maintenance run reverts such a
    ///     row by this same rule once the lock is an hour old.
    ///   </item>
    /// </list>
    /// Everything else a second enumeration meets (None, Queued, Running, Preparing with a
    /// progress blob) still has its row and is resumed or reported by the producer.
    /// </summary>
    public class OffboardingReEnumerationGate : IOffboardingReEnumerationGate
    {
        private readonly IPoisonQueueProbe _queues;
        private readonly TableStorageService _storage;
        private readonly BlobStorageService _blobs;

        public OffboardingReEnumerationGate(
            IPoisonQueueProbe queues, TableStorageService storage, BlobStorageService blobs)
        {
            _queues = queues;
            _storage = storage;
            _blobs = blobs;
        }

        public async Task<string?> FindBlockerAsync(string tenantId, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(tenantId)) throw new ArgumentException("tenantId is required", nameof(tenantId));

            var queued = await _queues.GetApproximateMessageCountAsync(Constants.QueueNames.SessionDeletion, ct);
            if (queued > 0)
            {
                return "The offboarding was interrupted while it queued the tenant's sessions. It can be retried "
                    + $"once no session deletion is queued or running; right now {queued} still {(queued == 1 ? "is" : "are")}.";
            }

            var locked = 0;
            await foreach (var row in _storage.GetSessionsByDeletionStateAsync(SessionDeletionState.Preparing, ct))
            {
                if (!string.Equals(row.PartitionKey, tenantId, StringComparison.OrdinalIgnoreCase)) continue;

                var manifestId = row.GetString("PendingDeletionManifestId");
                if (string.IsNullOrEmpty(manifestId)
                    || !await _blobs.DeletionProgressBlobExistsAsync(row.PartitionKey, row.RowKey, manifestId, ct))
                {
                    locked++;
                }
            }

            if (locked > 0)
            {
                return "The offboarding was interrupted while it queued the tenant's sessions, and "
                    + $"{locked} {(locked == 1 ? "session is" : "sessions are")} still locked from that. A session cleanup "
                    + "run releases such a lock once it is an hour old: run it under Ops → Session Cleanup, then retry.";
            }

            return null;
        }
    }
}
