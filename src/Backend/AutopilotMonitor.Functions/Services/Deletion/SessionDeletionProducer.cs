using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Azure.Storage.Queues;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services.Queueing;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models.Deletion;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace AutopilotMonitor.Functions.Services.Deletion
{
    /// <summary>
    /// Outcome of <see cref="SessionDeletionProducer.EnqueueAsync"/>. Producers translate
    /// these into HTTP statuses (PR5: admin-delete) or audit + skip (PR6: maintenance fanout).
    /// </summary>
    public enum SessionDeletionEnqueueOutcome
    {
        /// <summary>Cascade was enqueued successfully; <see cref="SessionDeletionEnqueueResult.ManifestId"/> is set.</summary>
        Enqueued,
        /// <summary>Global kill-switch is active — caller returns 503 / skips fanout.</summary>
        KillSwitchActive,
        /// <summary>Sessions row not found — caller returns 404.</summary>
        SessionNotFound,
        /// <summary>Another cascade is already in flight for this session (state ∈ Preparing/Queued/Running).
        ///     Treated as success-resume: the existing cascade will run; the caller may surface its
        ///     ManifestId as 200 OK (idempotent) or 409 Conflict (admin-delete UX). PR5/PR6 decide.</summary>
        AlreadyInFlight,
        /// <summary>Sessions row is Poisoned — operator must restore via <c>POST /restore</c> first.
        ///     Caller returns 409 with a "use restore endpoint" hint.</summary>
        Poisoned,
        /// <summary>Persistent ETag-CAS contention — bounded retries exhausted. Caller returns 503.</summary>
        CasExhausted,
        /// <summary>An earlier attempt failed to produce the snapshot and the wait after it
        ///     (<see cref="SessionDeletionBackoff"/>) is not over; <see cref="SessionDeletionEnqueueResult.RetryAt"/>
        ///     is set. Nothing was read. Caller returns 503 with Retry-After, or skips.</summary>
        BackingOff,
    }

    public class SessionDeletionEnqueueResult
    {
        public SessionDeletionEnqueueOutcome Outcome { get; set; }
        public string? ManifestId { get; set; }
        public string? ExistingState { get; set; }
        public string? Reason { get; set; }
        /// <summary>UTC time the next attempt may start; only with <see cref="SessionDeletionEnqueueOutcome.BackingOff"/>.</summary>
        public DateTime? RetryAt { get; set; }
    }

    /// <summary>
    /// Cascade-delete producer (Plan §5 PR3). Sequence per <c>EnqueueAsync</c>:
    /// <list type="number">
    ///   <item>Check <see cref="AdminConfiguration.SessionDeletionKillSwitch"/> → 503 if true.</item>
    ///   <item>Leave the session alone while the wait after a failed attempt runs (<see cref="SessionDeletionBackoff"/>).</item>
    ///   <item>CAS Sessions.DeletionState: <c>None → Preparing</c>, stamp new ManifestId.</item>
    ///   <item>Build the manifest (<see cref="DeletionManifestBuilder"/>) straight into the immutable
    ///         snapshot blob — writers are now blocked, and the rows never sit in memory together.</item>
    ///   <item>Upload mutable progress blob (PR3 helper).</item>
    ///   <item>Audit <c>deletion_started</c>.</item>
    ///   <item>CAS Sessions.DeletionState: <c>Preparing → Queued</c>.</item>
    ///   <item>Send <see cref="SessionDeletionEnvelope"/> to the <c>session-deletion</c> queue.</item>
    /// </list>
    /// Crash recovery contract (Plan §5 PR3 step 4): if the producer crashes after the first CAS,
    /// the row is left in <c>Preparing</c> with no in-flight queue message. The cascade-maintenance
    /// function (PR6) clears Preparing-with-no-progress-blob rows older than 1h back to <c>None</c>.
    /// A producer that is still running when the snapshot fails (an exception, or a cancelled
    /// token at shutdown) reverts its own row at once instead of leaving it for that hour.
    /// Either way the failure is recorded on the row and raises an ops event.
    /// States <c>Queued</c>, <c>Running</c>, <c>Poisoned</c> are NEVER auto-cleared — operator action only.
    /// </summary>
    public sealed class SessionDeletionProducer : ISessionDeletionEnqueuer
    {
        private readonly TableStorageService _storage;
        private readonly DeletionManifestBuilder _builder;
        private readonly BlobStorageService _blob;
        private readonly AdminConfigurationService _adminConfig;
        private readonly IMaintenanceRepository _maintenanceRepo;
        private readonly OpsEventService _opsEvents;
        private readonly QueueClient _queueClient;
        private readonly ILogger<SessionDeletionProducer> _logger;

        private int _queueEnsured; // 0 = not yet ensured, 1 = CreateIfNotExistsAsync has run

        /// <summary>
        /// Deadline of the one table write that gives the lock back. Its own, because the
        /// caller's token is usually cancelled already when that write is needed.
        /// </summary>
        internal static readonly TimeSpan PreparingLockReleaseTimeout = TimeSpan.FromSeconds(5);

        private const int MaxFailureChars = 300;

        public SessionDeletionProducer(
            TableStorageService storage,
            DeletionManifestBuilder builder,
            BlobStorageService blob,
            AdminConfigurationService adminConfig,
            IMaintenanceRepository maintenanceRepo,
            OpsEventService opsEvents,
            QueueClientFactory queueFactory,
            ILogger<SessionDeletionProducer> logger)
        {
            _storage = storage;
            _builder = builder;
            _blob = blob;
            _adminConfig = adminConfig;
            _maintenanceRepo = maintenanceRepo;
            _opsEvents = opsEvents;
            _logger = logger;
            _queueClient = queueFactory.Create(Constants.QueueNames.SessionDeletion);
        }

        /// <summary>
        /// Test seam: construct directly with a (possibly Moq'd) <see cref="QueueClient"/>.
        /// Used by xUnit so the producer's full state-machine flow can be exercised against
        /// an in-memory queue without spinning Azurite.
        /// </summary>
        internal SessionDeletionProducer(
            TableStorageService storage,
            DeletionManifestBuilder builder,
            BlobStorageService blob,
            AdminConfigurationService adminConfig,
            IMaintenanceRepository maintenanceRepo,
            OpsEventService opsEvents,
            QueueClient queueClient,
            ILogger<SessionDeletionProducer> logger)
        {
            _storage = storage;
            _builder = builder;
            _blob = blob;
            _adminConfig = adminConfig;
            _maintenanceRepo = maintenanceRepo;
            _opsEvents = opsEvents;
            _queueClient = queueClient;
            _logger = logger;
        }

        /// <summary>
        /// Acquires the cascade lock, builds + uploads the manifest, audits, and enqueues.
        /// Idempotent across crashes: a second producer call against an already-locked session
        /// returns <see cref="SessionDeletionEnqueueOutcome.AlreadyInFlight"/> with the existing
        /// ManifestId; PR5/PR6 callers translate per their UX (admin → 409 Conflict, maintenance
        /// → skip + audit).
        /// </summary>
        public async Task<SessionDeletionEnqueueResult> EnqueueAsync(
            string tenantId, string sessionId, string reason, DeletionActor actor,
            DeletionRetentionContext? retentionContext = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(tenantId)) throw new ArgumentException("tenantId is required", nameof(tenantId));
            if (string.IsNullOrEmpty(sessionId)) throw new ArgumentException("sessionId is required", nameof(sessionId));
            if (actor == null) throw new ArgumentNullException(nameof(actor));

            // Step 0: kill-switch (Plan §1 P8 / §9). Independent of per-tenant flag — that's the caller's job (PR5/PR6).
            // PR5 finding 1: uncached, fail-closed read so a flip-ON is honored across scaled-out
            // Function-host instances within seconds instead of up to 5 minutes (the cache TTL).
            if (await _adminConfig.IsSessionDeletionKillSwitchActiveAsync().ConfigureAwait(false))
            {
                _logger.LogWarning(
                    "SessionDeletionProducer rejected (kill-switch active). tenant={TenantId} session={SessionId}",
                    tenantId, sessionId);
                return new SessionDeletionEnqueueResult { Outcome = SessionDeletionEnqueueOutcome.KillSwitchActive };
            }

            // An attempt that failed read up to the whole session. Do not repeat that at once.
            if (SessionDeletionBackoff.For(actor) is { } backoff)
            {
                var retryAt = await _storage.GetSessionDeletionRetryAtAsync(
                    tenantId, sessionId, backoff, cancellationToken).ConfigureAwait(false);
                if (retryAt > DateTime.UtcNow)
                {
                    _logger.LogInformation(
                        "SessionDeletionProducer: earlier snapshot attempts failed, waiting until {RetryAt:o}. tenant={TenantId} session={SessionId}",
                        retryAt, tenantId, sessionId);
                    return new SessionDeletionEnqueueResult { Outcome = SessionDeletionEnqueueOutcome.BackingOff, RetryAt = retryAt };
                }
            }

            // Step 1: CAS None → Preparing with new ManifestId.
            var manifestId = NewManifestId();
            var cas1 = await _storage.CasSetSessionDeletionStateAsync(
                tenantId, sessionId,
                fromState: SessionDeletionState.None,
                toState: SessionDeletionState.Preparing,
                newManifestId: manifestId,
                cancellationToken).ConfigureAwait(false);

            switch (cas1.Outcome)
            {
                case TableStorageService.SessionDeletionStateCasOutcome.SessionMissing:
                    return new SessionDeletionEnqueueResult { Outcome = SessionDeletionEnqueueOutcome.SessionNotFound };

                case TableStorageService.SessionDeletionStateCasOutcome.WrongState:
                    if (cas1.CurrentState == SessionDeletionState.Poisoned)
                    {
                        return new SessionDeletionEnqueueResult
                        {
                            Outcome = SessionDeletionEnqueueOutcome.Poisoned,
                            ManifestId = cas1.CurrentManifestId,
                            ExistingState = cas1.CurrentState,
                        };
                    }
                    if (cas1.CurrentState == SessionDeletionState.Queued && !string.IsNullOrEmpty(cas1.CurrentManifestId))
                    {
                        // Resume: snapshot + progress blobs were uploaded by a prior producer
                        // call but the SendMessageAsync step failed (or the queue message was
                        // lost). Re-send the envelope with the EXISTING ManifestId so PR4's
                        // worker picks it up. Idempotent — if the queue already has a message,
                        // duplicates are handled by the worker via the manifest's CAS-bound
                        // progress blob (Plan §5 PR3 step 4 + §16-R12).
                        return await ResumeBySendingQueueMessageAsync(
                            tenantId, sessionId, cas1.CurrentManifestId!, cas1.CurrentState!, reason, cancellationToken).ConfigureAwait(false);
                    }
                    if (cas1.CurrentState == SessionDeletionState.Preparing && !string.IsNullOrEmpty(cas1.CurrentManifestId))
                    {
                        // Codex round-2 follow-up F4: a prior producer crashed AFTER uploading
                        // the snapshot + progress blobs but BEFORE the CAS Preparing→Queued
                        // step. Plan §10 GC only clears Preparing rows without a progress blob,
                        // so this case would otherwise sit forever. Probe both blobs; if both
                        // are there, attempt the missing CAS Preparing→Queued + queue send to
                        // finish the resume. The worker reads both, so a row whose producer
                        // died between the two uploads is not resumed: its message could only
                        // fail until it is poisoned. That row, like one without a snapshot,
                        // gets AlreadyInFlight and is left to the maintenance GC.
                        var resumable = false;
                        try
                        {
                            resumable = await _blob.DeletionSnapshotExistsAsync(
                                    tenantId, sessionId, cas1.CurrentManifestId!, cancellationToken).ConfigureAwait(false)
                                && await _blob.DeletionProgressBlobExistsAsync(
                                    tenantId, sessionId, cas1.CurrentManifestId!, cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex,
                                "Blob probe failed while attempting Preparing-resume; falling back to AlreadyInFlight. tenant={TenantId} session={SessionId} manifestId={ManifestId}",
                                tenantId, sessionId, cas1.CurrentManifestId);
                        }
                        if (resumable)
                        {
                            var resumeCas = await _storage.CasSetSessionDeletionStateAsync(
                                tenantId, sessionId,
                                fromState: SessionDeletionState.Preparing,
                                toState: SessionDeletionState.Queued,
                                newManifestId: null,
                                cancellationToken).ConfigureAwait(false);
                            if (resumeCas.Outcome == TableStorageService.SessionDeletionStateCasOutcome.Updated)
                            {
                                _logger.LogInformation(
                                    "Preparing-resume: snapshot and progress blob present, CAS Preparing→Queued succeeded. tenant={TenantId} session={SessionId} manifestId={ManifestId}",
                                    tenantId, sessionId, cas1.CurrentManifestId);
                                return await ResumeBySendingQueueMessageAsync(
                                    tenantId, sessionId, cas1.CurrentManifestId!, SessionDeletionState.Preparing, reason, cancellationToken).ConfigureAwait(false);
                            }
                            _logger.LogInformation(
                                "Preparing-resume: CAS Preparing→Queued lost (outcome={Outcome}, currentState={CurrentState}); reporting AlreadyInFlight",
                                resumeCas.Outcome, resumeCas.CurrentState);
                            // Fall through to AlreadyInFlight below.
                        }
                    }
                    if (SessionDeletionState.IsLocked(cas1.CurrentState))
                    {
                        // Preparing that cannot be resumed (or Running) — caller decides UX
                        // (admin → 409 Conflict, maintenance → skip + audit). Preparing without
                        // progress blob is GC'd after 1h by PR6's maintenance function; Running
                        // is the worker actively processing.
                        return new SessionDeletionEnqueueResult
                        {
                            Outcome = SessionDeletionEnqueueOutcome.AlreadyInFlight,
                            ManifestId = cas1.CurrentManifestId,
                            ExistingState = cas1.CurrentState,
                        };
                    }
                    // Should not happen — None is the only other valid value.
                    return new SessionDeletionEnqueueResult
                    {
                        Outcome = SessionDeletionEnqueueOutcome.AlreadyInFlight,
                        ExistingState = cas1.CurrentState,
                    };

                case TableStorageService.SessionDeletionStateCasOutcome.EtagConflict:
                    // Concurrent writer raced our Update. PR3 keeps the producer simple — return
                    // CasExhausted; caller can retry (admin click) or skip (maintenance).
                    return new SessionDeletionEnqueueResult { Outcome = SessionDeletionEnqueueOutcome.CasExhausted };

                case TableStorageService.SessionDeletionStateCasOutcome.Updated:
                    break; // happy path falls through
                default:
                    throw new InvalidOperationException("Unhandled CAS outcome: " + cas1.Outcome);
            }

            // Steps 2 and 3: build the manifest straight into the immutable snapshot blob. Pass our
            // pre-allocated ManifestId so the builder stamps it on the manifest AND computes
            // SchemaHash over it (Codex finding #3). The guard now blocks any new writers
            // across the wired sites (PR3 wiring), so enumeration is consistent.
            //
            // Until the progress blob of step 4 exists
            // nothing refers to this ManifestId, and that is the rule the maintenance run
            // reverts a Preparing row by. So a failure up to here gives the lock back at once.
            // From step 4 on the row is left alone: once the progress blob exists the next
            // call resumes it through the Preparing and Queued branches above, and a row whose
            // step 4 failed before the blob was written is reverted by the maintenance run.
            var ctx = retentionContext ?? new DeletionRetentionContext();
            DeletionManifestBlobPointer pointer;
            try
            {
                (_, pointer) = await _blob.UploadDeletionManifestAsync(
                    tenantId, sessionId, manifestId,
                    (json, ct) => _builder.WriteAsync(
                        json, tenantId, sessionId, reason, actor, ctx, ct, preAllocatedManifestId: manifestId),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var failure = DescribeFailure(ex);
                var failures = await TryReleasePreparingLockAsync(tenantId, sessionId, manifestId, failure).ConfigureAwait(false);
                _logger.LogError(ex,
                    "Preparing the deletion manifest failed for tenant={TenantId} session={SessionId} manifestId={ManifestId}; {LockOutcome}",
                    tenantId, sessionId, manifestId,
                    failures != null ? "Preparing lock released" : "row left in Preparing for GC recovery");
                // Without the release the GC records this attempt, so only one of the two reports it.
                if (failures != null)
                    await _opsEvents.RecordSessionDeletionSnapshotFailedAsync(tenantId, sessionId, manifestId, failure, failures.Value).ConfigureAwait(false);
                throw;
            }

            // Step 4: Upload the mutable progress blob (initial state — no completed steps).
            await _blob.UploadInitialDeletionProgressAsync(
                tenantId, sessionId, manifestId, pointer.SnapshotSha256, cancellationToken).ConfigureAwait(false);

            // Step 5: Audit deletion_started. Captures the manifest pointer + reason for the audit trail.
            await _maintenanceRepo.LogAuditEntryAsync(
                tenantId,
                action: "deletion_started",
                entityType: "Session",
                entityId: sessionId,
                performedBy: actor.Actor,
                details: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["manifestId"] = manifestId,
                    ["reason"] = reason,
                    ["actorType"] = actor.Type,
                    ["snapshotBlob"] = pointer.BlobName,
                    ["snapshotSha256"] = pointer.SnapshotSha256,
                    ["snapshotSizeBytes"] = pointer.SizeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
                }).ConfigureAwait(false);

            // Step 6: CAS Preparing → Queued. Manifest + progress blob are uploaded; the cascade
            // is now ready for the worker.
            var cas2 = await _storage.CasSetSessionDeletionStateAsync(
                tenantId, sessionId,
                fromState: SessionDeletionState.Preparing,
                toState: SessionDeletionState.Queued,
                newManifestId: null,
                cancellationToken).ConfigureAwait(false);
            if (cas2.Outcome != TableStorageService.SessionDeletionStateCasOutcome.Updated)
            {
                _logger.LogError(
                    "Failed CAS Preparing→Queued: tenant={TenantId} session={SessionId} manifestId={ManifestId} outcome={Outcome} currentState={CurrentState}",
                    tenantId, sessionId, manifestId, cas2.Outcome, cas2.CurrentState);
                // Snapshot + progress blobs are already uploaded; row is in Preparing. Maintenance
                // GC will clear after 1h if no progress blob exists. Operator may need to act.
                return new SessionDeletionEnqueueResult
                {
                    Outcome = SessionDeletionEnqueueOutcome.CasExhausted,
                    ManifestId = manifestId,
                    ExistingState = cas2.CurrentState,
                };
            }

            // Step 7: Enqueue the envelope.
            await EnsureQueueExistsAsync(cancellationToken).ConfigureAwait(false);
            var envelope = new SessionDeletionEnvelope
            {
                TenantId = tenantId,
                SessionId = sessionId,
                ManifestId = manifestId,
                Reason = reason,
                EnqueuedAt = DateTime.UtcNow,
            };
            var body = JsonConvert.SerializeObject(envelope);
            await _queueClient.SendMessageAsync(body, cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "SessionDeletionProducer enqueued: tenant={TenantId} session={SessionId} manifestId={ManifestId} reason={Reason} actor={Actor}",
                tenantId, sessionId, manifestId, reason, actor.Actor);

            return new SessionDeletionEnqueueResult
            {
                Outcome = SessionDeletionEnqueueOutcome.Enqueued,
                ManifestId = manifestId,
            };
        }

        /// <summary>
        /// Reverts this producer's own <c>Preparing</c> row to <c>None</c> and records the failure on
        /// it. The revert is bound to the ManifestId this call allocated, so it never touches a row
        /// another producer or the maintenance run has moved on. A failure here is not an error of
        /// its own: the maintenance run reverts the row after an hour, as it did before.
        /// Returns the number of failed attempts so far; null when the row was not reverted.
        /// </summary>
        private async Task<int?> TryReleasePreparingLockAsync(string tenantId, string sessionId, string manifestId, string failure)
        {
            try
            {
                using var deadline = new CancellationTokenSource(PreparingLockReleaseTimeout);
                return await _storage.ReleaseFailedPreparingAsync(
                    tenantId, sessionId, manifestId, failure, deadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Releasing the Preparing lock failed for tenant={TenantId} session={SessionId} manifestId={ManifestId}",
                    tenantId, sessionId, manifestId);
                return null;
            }
        }

        // Azure SDK messages carry the whole response after their first line.
        private static string DescribeFailure(Exception ex)
        {
            var text = $"{ex.GetType().Name}: {ResponseHelper.FirstLine(ex.Message)}";
            return text.Length <= MaxFailureChars ? text : text.Substring(0, MaxFailureChars);
        }

        /// <summary>
        /// Sends a SessionDeletionEnvelope with the SUPPLIED ManifestId (the stranded one we're
        /// recovering) and returns <see cref="SessionDeletionEnqueueOutcome.Enqueued"/> with
        /// <c>Reason="resume"</c>. Used by both the Queued-resume and Preparing-resume paths so
        /// the recovery is consistent and the audit log shows a unified ":resume" marker.
        /// </summary>
        private async Task<SessionDeletionEnqueueResult> ResumeBySendingQueueMessageAsync(
            string tenantId, string sessionId, string existingManifestId, string fromState,
            string originalReason, CancellationToken cancellationToken)
        {
            await EnsureQueueExistsAsync(cancellationToken).ConfigureAwait(false);
            var resumeEnvelope = new SessionDeletionEnvelope
            {
                TenantId = tenantId,
                SessionId = sessionId,
                ManifestId = existingManifestId,
                Reason = originalReason + ":resume",
                EnqueuedAt = DateTime.UtcNow,
            };
            await _queueClient.SendMessageAsync(JsonConvert.SerializeObject(resumeEnvelope), cancellationToken).ConfigureAwait(false);
            _logger.LogInformation(
                "SessionDeletionProducer re-enqueued (resume) from {FromState}: tenant={TenantId} session={SessionId} manifestId={ManifestId}",
                fromState, tenantId, sessionId, existingManifestId);
            return new SessionDeletionEnqueueResult
            {
                Outcome = SessionDeletionEnqueueOutcome.Enqueued,
                ManifestId = existingManifestId,
                ExistingState = fromState,
                Reason = "resume",
            };
        }

        private async Task EnsureQueueExistsAsync(CancellationToken cancellationToken)
        {
            if (System.Threading.Interlocked.CompareExchange(ref _queueEnsured, 1, 0) == 0)
            {
                try
                {
                    await _queueClient.CreateIfNotExistsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "session-deletion queue create-if-not-exists failed; continuing — SendMessageAsync will surface a real error if the queue is genuinely missing");
                    System.Threading.Interlocked.Exchange(ref _queueEnsured, 0);
                }
            }
        }

        private static string NewManifestId()
        {
            // ULID-shaped string (matching DeletionManifestBuilder): lex-sortable timestamp prefix
            // + random tail. PR3 doesn't need a strict ULID library; the producer just needs an
            // identifier that's unique per cascade attempt.
            var ticks = DateTime.UtcNow.Ticks;
            var prefix = ticks.ToString("X16");
            var tail = Guid.NewGuid().ToString("N").Substring(0, 16).ToUpperInvariant();
            return prefix + "_" + tail;
        }
    }
}
