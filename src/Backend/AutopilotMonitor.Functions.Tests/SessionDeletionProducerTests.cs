using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Functions.Tests.Helpers;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Deletion;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// State-machine + happy-path tests for <see cref="SessionDeletionProducer"/>. Verifies the
/// kill-switch, the SessionMissing / Poisoned / AlreadyInFlight branches, and the full
/// 7-step happy path emits the audit + queue message + correct CAS sequence.
/// </summary>
public class SessionDeletionProducerTests
{
    private const string TenantId  = "11111111-1111-1111-1111-111111111111";
    private const string SessionId = "22222222-2222-2222-2222-222222222222";

    [Fact]
    public async Task EnqueueAsync_returns_KillSwitchActive_when_global_flag_is_set()
    {
        var harness = new Harness();
        harness.SetKillSwitch(true);

        var result = await harness.Sut.EnqueueAsync(TenantId, SessionId, "admin_delete", AdminActor());

        Assert.Equal(SessionDeletionEnqueueOutcome.KillSwitchActive, result.Outcome);
        Assert.Null(result.ManifestId);

        // Verify NO downstream calls happened.
        harness.Storage.Verify(s => s.CasSetSessionDeletionStateAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task EnqueueAsync_returns_SessionNotFound_when_CAS_reports_session_missing()
    {
        var harness = new Harness();
        harness.SetSessionMissing();

        var result = await harness.Sut.EnqueueAsync(TenantId, SessionId, "admin_delete", AdminActor());

        Assert.Equal(SessionDeletionEnqueueOutcome.SessionNotFound, result.Outcome);
        // Builder, blob upload, audit, queue should NOT be called.
        harness.Builder.Verify(b => b.WriteAsync(
            It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DeletionActor>(),
            It.IsAny<DeletionRetentionContext>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task EnqueueAsync_returns_AlreadyInFlight_when_session_is_already_Running()
    {
        // Worker is actively processing — second producer call returns the existing ManifestId
        // without re-enqueueing (Codex F4: only Queued state gets the re-enqueue resume path).
        var harness = new Harness();
        harness.SetWrongState(SessionDeletionState.Running, "EXISTING-MANIFEST-1234");

        var result = await harness.Sut.EnqueueAsync(TenantId, SessionId, "admin_delete", AdminActor());

        Assert.Equal(SessionDeletionEnqueueOutcome.AlreadyInFlight, result.Outcome);
        Assert.Equal("EXISTING-MANIFEST-1234", result.ManifestId);
        Assert.Equal(SessionDeletionState.Running, result.ExistingState);
        // Builder must NOT run — we're not building a new manifest, we're reporting the existing one.
        harness.Builder.Verify(b => b.WriteAsync(
            It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DeletionActor>(),
            It.IsAny<DeletionRetentionContext>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task EnqueueAsync_returns_Poisoned_when_session_state_is_Poisoned()
    {
        var harness = new Harness();
        harness.SetWrongState(SessionDeletionState.Poisoned, "POISONED-MANIFEST");

        var result = await harness.Sut.EnqueueAsync(TenantId, SessionId, "admin_delete", AdminActor());

        Assert.Equal(SessionDeletionEnqueueOutcome.Poisoned, result.Outcome);
        Assert.Equal("POISONED-MANIFEST", result.ManifestId);
        Assert.Equal(SessionDeletionState.Poisoned, result.ExistingState);
    }

    [Fact]
    public async Task EnqueueAsync_returns_CasExhausted_on_first_CAS_etag_conflict()
    {
        var harness = new Harness();
        harness.SetCasOutcome1(TableStorageService.SessionDeletionStateCasOutcome.EtagConflict);

        var result = await harness.Sut.EnqueueAsync(TenantId, SessionId, "admin_delete", AdminActor());

        Assert.Equal(SessionDeletionEnqueueOutcome.CasExhausted, result.Outcome);
    }

    [Fact]
    public async Task EnqueueAsync_happy_path_executes_all_seven_steps_in_order()
    {
        var harness = new Harness();
        harness.SetHappyPath();

        var result = await harness.Sut.EnqueueAsync(TenantId, SessionId, "admin_delete", AdminActor());

        Assert.Equal(SessionDeletionEnqueueOutcome.Enqueued, result.Outcome);
        Assert.False(string.IsNullOrEmpty(result.ManifestId));

        // Step 1: CAS None → Preparing with new ManifestId.
        harness.Storage.Verify(s => s.CasSetSessionDeletionStateAsync(
            TenantId, SessionId,
            SessionDeletionState.None, SessionDeletionState.Preparing,
            It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once);
        // Step 2: builder.WriteAsync, straight into the upload of step 3.
        harness.Builder.Verify(b => b.WriteAsync(
            It.IsAny<Stream>(), TenantId, SessionId, "admin_delete", It.IsAny<DeletionActor>(),
            It.IsAny<DeletionRetentionContext>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()),
            Times.Once);
        // Step 3: snapshot blob upload.
        harness.Blob.Verify(b => b.UploadDeletionManifestAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<Func<Stream, CancellationToken, Task<DeletionManifestOutline>>>(), It.IsAny<CancellationToken>()),
            Times.Once);
        // Step 4: progress blob upload.
        harness.Blob.Verify(b => b.UploadInitialDeletionProgressAsync(
            TenantId, SessionId, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once);
        // Step 5: audit deletion_started.
        harness.Maintenance.Verify(m => m.LogAuditEntryAsync(
            TenantId, "deletion_started", "Session", SessionId, It.IsAny<string>(),
            It.Is<Dictionary<string, string>?>(d =>
                d != null
                && d.ContainsKey("manifestId")
                && d["reason"] == "admin_delete"
                && d.ContainsKey("snapshotBlob")
                && d.ContainsKey("snapshotSha256"))),
            Times.Once);
        // Step 6: CAS Preparing → Queued.
        harness.Storage.Verify(s => s.CasSetSessionDeletionStateAsync(
            TenantId, SessionId,
            SessionDeletionState.Preparing, SessionDeletionState.Queued,
            It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once);
        // Step 7: queue.SendMessageAsync — verify exactly one message went to the queue with the right envelope shape.
        Assert.Single(harness.QueueMessages);
        var envelope = JsonConvert.DeserializeObject<SessionDeletionEnvelope>(harness.QueueMessages[0]);
        Assert.NotNull(envelope);
        Assert.Equal(TenantId, envelope!.TenantId);
        Assert.Equal(SessionId, envelope.SessionId);
        Assert.Equal(result.ManifestId, envelope.ManifestId);
        Assert.Equal("admin_delete", envelope.Reason);
        Assert.True(envelope.EnqueuedAt > DateTime.UtcNow.AddMinutes(-5));
        // The lock is handed on to the worker, never given back.
        harness.Storage.Verify(s => s.ReleaseFailedPreparingAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task EnqueueAsync_returns_CasExhausted_when_second_CAS_fails()
    {
        // Step 6 (Preparing → Queued) failed for some reason. Snapshot + progress are already
        // uploaded. Producer surfaces CasExhausted; row stays in Preparing — maintenance GC
        // will clear after 1h.
        var harness = new Harness();
        harness.SetHappyPath();
        harness.SetCasOutcome2(TableStorageService.SessionDeletionStateCasOutcome.EtagConflict);

        var result = await harness.Sut.EnqueueAsync(TenantId, SessionId, "admin_delete", AdminActor());

        Assert.Equal(SessionDeletionEnqueueOutcome.CasExhausted, result.Outcome);
        Assert.False(string.IsNullOrEmpty(result.ManifestId)); // we DID upload the manifest

        // Queue must NOT have received the envelope.
        Assert.Empty(harness.QueueMessages);
    }

    [Fact]
    public async Task EnqueueAsync_uses_pre_allocated_manifestId_for_blob_path_consistency()
    {
        // Builder may generate its own ManifestId, but the producer's pre-allocated ManifestId
        // must win — otherwise the snapshot blob path won't match the CAS marker on the
        // Sessions row, and the worker (PR4) wouldn't be able to find the snapshot.
        var harness = new Harness();
        harness.SetHappyPath();

        var result = await harness.Sut.EnqueueAsync(TenantId, SessionId, "admin_delete", AdminActor());

        // The blob and the document written into it must both use the producer's pre-allocated ID.
        harness.Blob.Verify(b => b.UploadDeletionManifestAsync(
            TenantId, SessionId, result.ManifestId!,
            It.IsAny<Func<Stream, CancellationToken, Task<DeletionManifestOutline>>>(), It.IsAny<CancellationToken>()),
            Times.Once);
        harness.Builder.Verify(b => b.WriteAsync(
            It.IsAny<Stream>(), TenantId, SessionId, It.IsAny<string>(), It.IsAny<DeletionActor>(),
            It.IsAny<DeletionRetentionContext>(), It.IsAny<CancellationToken>(), result.ManifestId),
            Times.Once);
        // Storage CAS-1 must use the SAME ManifestId.
        harness.Storage.Verify(s => s.CasSetSessionDeletionStateAsync(
            TenantId, SessionId,
            SessionDeletionState.None, SessionDeletionState.Preparing,
            result.ManifestId, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // ── The producer gives its own lock back while nothing refers to the manifest yet ──

    [Fact]
    public async Task EnqueueAsync_releases_its_Preparing_lock_when_the_manifest_build_fails()
    {
        var harness = new Harness();
        harness.SetHappyPath();
        harness.TrackLock();
        harness.SetBuildFailure(new InvalidOperationException("inventory read failed"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Sut.EnqueueAsync(TenantId, SessionId, "tenant_offboard", AdminActor()));

        Assert.Equal("inventory read failed", ex.Message);
        // Bound to the ManifestId this call stamped, so it cannot revert anyone else's lock.
        var release = Assert.Single(harness.Releases);
        Assert.Equal(TenantId, release.TenantId);
        Assert.Equal(SessionId, release.SessionId);
        Assert.False(string.IsNullOrEmpty(harness.StampedManifestId));
        Assert.Equal(harness.StampedManifestId, release.ManifestId);
        Assert.Equal("InvalidOperationException: inventory read failed", release.Failure);
        harness.Blob.Verify(b => b.UploadInitialDeletionProgressAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Empty(harness.QueueMessages);
        // Operators learn about it, with the number of attempts that failed so far.
        var alert = Assert.Single(harness.OpsEvents);
        Assert.Equal(OpsEventTypes.SessionDeletionSnapshotFailed, alert.EventType);
        Assert.Equal(TenantId, alert.TenantId);
        Assert.Contains(SessionId, alert.Message);
        Assert.Contains("inventory read failed", alert.Details);
    }

    [Fact]
    public async Task EnqueueAsync_releases_its_Preparing_lock_when_the_snapshot_upload_fails()
    {
        var harness = new Harness();
        harness.SetHappyPath();
        harness.TrackLock();
        harness.Blob.Setup(b => b.UploadDeletionManifestAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<Func<Stream, CancellationToken, Task<DeletionManifestOutline>>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RequestFailedException(500, "snapshot upload failed"));

        await Assert.ThrowsAsync<RequestFailedException>(
            () => harness.Sut.EnqueueAsync(TenantId, SessionId, "tenant_offboard", AdminActor()));

        var release = Assert.Single(harness.Releases);
        Assert.Equal(harness.StampedManifestId, release.ManifestId);
        harness.Blob.Verify(b => b.UploadInitialDeletionProgressAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task EnqueueAsync_keeps_the_lock_once_the_progress_blob_may_exist()
    {
        // From the progress upload on, the next call resumes this cascade from its snapshot,
        // and the maintenance run leaves such a row alone too. A revert here would strand it.
        var harness = new Harness();
        harness.SetHappyPath();
        harness.TrackLock();
        harness.Blob.Setup(b => b.UploadInitialDeletionProgressAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RequestFailedException(500, "progress upload failed"));

        await Assert.ThrowsAsync<RequestFailedException>(
            () => harness.Sut.EnqueueAsync(TenantId, SessionId, "tenant_offboard", AdminActor()));

        Assert.Empty(harness.Releases);
    }

    [Fact]
    public async Task EnqueueAsync_releases_the_lock_on_its_own_deadline_when_the_caller_was_cancelled()
    {
        // A shutdown cancels the caller's token in the middle of the build. The revert that
        // follows must still go out, and it must not be able to wait forever.
        var harness = new Harness();
        harness.SetHappyPath();
        harness.TrackLock();
        using var caller = new CancellationTokenSource();
        harness.Builder.Setup(b => b.WriteAsync(
                It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<DeletionActor>(), It.IsAny<DeletionRetentionContext>(), It.IsAny<CancellationToken>(),
                It.IsAny<string?>()))
            .Returns((Stream _, string _, string _, string _, DeletionActor _, DeletionRetentionContext _, CancellationToken ct, string? _) =>
            {
                caller.Cancel();
                return Task.FromCanceled<DeletionManifestOutline>(ct);
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => harness.Sut.EnqueueAsync(TenantId, SessionId, "tenant_offboard", AdminActor(), cancellationToken: caller.Token));

        var release = Assert.Single(harness.Releases);
        Assert.False(release.TokenWasCancelled);
        Assert.True(release.TokenHadDeadline);
    }

    [Fact]
    public async Task EnqueueAsync_still_reports_the_build_failure_when_the_release_fails_too()
    {
        var harness = new Harness();
        harness.SetHappyPath();
        harness.TrackLock(releaseThrows: new RequestFailedException(503, "Server busy"));
        harness.SetBuildFailure(new InvalidOperationException("inventory read failed"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Sut.EnqueueAsync(TenantId, SessionId, "tenant_offboard", AdminActor()));

        Assert.Equal("inventory read failed", ex.Message);
        Assert.Single(harness.Releases);
        // Nothing was recorded on the row: the maintenance run reverts it and reports then.
        Assert.Empty(harness.OpsEvents);
    }

    // ── Waiting after a failure ──

    [Theory]
    [InlineData("maintenance")]
    [InlineData("admin")]
    public async Task EnqueueAsync_does_not_touch_a_session_that_still_waits_after_a_failed_attempt(string actorType)
    {
        var harness = new Harness();
        harness.SetHappyPath();
        var retryAt = DateTime.UtcNow.AddMinutes(30);
        harness.Storage.Setup(s => s.GetSessionDeletionRetryAtAsync(
                TenantId, SessionId, It.IsAny<SessionDeletionBackoff>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(retryAt);

        var result = await harness.Sut.EnqueueAsync(TenantId, SessionId, "x", new DeletionActor { Type = actorType, Actor = "a" });

        Assert.Equal(SessionDeletionEnqueueOutcome.BackingOff, result.Outcome);
        Assert.Equal(retryAt, result.RetryAt);
        harness.Storage.Verify(s => s.CasSetSessionDeletionStateAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        harness.Builder.Verify(b => b.WriteAsync(
            It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DeletionActor>(),
            It.IsAny<DeletionRetentionContext>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task EnqueueAsync_tries_again_once_the_wait_is_over()
    {
        var harness = new Harness();
        harness.SetHappyPath();
        harness.Storage.Setup(s => s.GetSessionDeletionRetryAtAsync(
                TenantId, SessionId, It.IsAny<SessionDeletionBackoff>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DateTime.UtcNow.AddMinutes(-1));

        var result = await harness.Sut.EnqueueAsync(TenantId, SessionId, "admin_delete", AdminActor());

        Assert.Equal(SessionDeletionEnqueueOutcome.Enqueued, result.Outcome);
    }

    [Fact]
    public async Task EnqueueAsync_for_a_tenant_offboarding_never_waits()
    {
        var harness = new Harness();
        harness.SetHappyPath();

        await harness.Sut.EnqueueAsync(TenantId, SessionId, "tenant_offboard", new DeletionActor { Type = "system", Actor = "offboarding" });

        harness.Storage.Verify(s => s.GetSessionDeletionRetryAtAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<SessionDeletionBackoff>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static DeletionActor AdminActor() => new DeletionActor { Type = "admin", Actor = "alice@example.com" };

    // ---------------------------------------------------------------- Harness ----

    private sealed class Harness
    {
        public Mock<TableStorageService> Storage { get; }
        public Mock<DeletionManifestBuilder> Builder { get; }
        public Mock<BlobStorageService> Blob { get; }
        public Mock<AdminConfigurationService> AdminConfig { get; }
        public Mock<IMaintenanceRepository> Maintenance { get; }
        public Mock<QueueClient> Queue { get; }
        public List<string> QueueMessages { get; } = new List<string>();

        /// <summary>The ManifestId the first CAS stamped on the row (set by <see cref="TrackLock"/>).</summary>
        public string? StampedManifestId { get; private set; }
        public List<(string TenantId, string SessionId, string ManifestId, string Failure, bool TokenWasCancelled, bool TokenHadDeadline)> Releases { get; }
            = new();
        public List<OpsEventEntry> OpsEvents { get; } = new();

        public SessionDeletionProducer Sut { get; }

        public Harness()
        {
            // TableStorageService — internal test ctor requires a TableServiceClient + ILogger.
            Storage = new Mock<TableStorageService>(
                Mock.Of<Azure.Data.Tables.TableServiceClient>(),
                NullLogger<TableStorageService>.Instance);

            // DeletionManifestBuilder — needs ISessionDeletionInventoryReader + ILogger.
            Builder = new Mock<DeletionManifestBuilder>(
                Mock.Of<ISessionDeletionInventoryReader>());

            // BlobStorageService — internal test ctor with managedIdentity flag.
            Blob = new Mock<BlobStorageService>(
                new Azure.Storage.Blobs.BlobServiceClient("UseDevelopmentStorage=true"),
                NullLogger<BlobStorageService>.Instance,
                false);

            AdminConfig = new Mock<AdminConfigurationService>(
                Mock.Of<IConfigRepository>(),
                NullLogger<AdminConfigurationService>.Instance,
                new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
            // Default: kill-switch off. Mock both the cached + uncached surfaces — PR5 finding 1
            // moved the producer's read onto IsSessionDeletionKillSwitchActiveAsync; the cached
            // setter is preserved for any sibling test that still observes it.
            AdminConfig.Setup(a => a.GetConfigurationAsync())
                       .ReturnsAsync(new AdminConfiguration { SessionDeletionKillSwitch = false });
            AdminConfig.Setup(a => a.IsSessionDeletionKillSwitchActiveAsync())
                       .ReturnsAsync(false);

            Maintenance = new Mock<IMaintenanceRepository>();
            Maintenance.Setup(m => m.LogAuditEntryAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>?>()))
                .ReturnsAsync(true);

            Queue = new Mock<QueueClient>();
            Queue.Setup(q => q.SendMessageAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns<string, CancellationToken>((body, _) =>
                {
                    QueueMessages.Add(body);
                    var receipt = QueuesModelFactory.SendReceipt("msg-id", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(7), "popReceipt", DateTimeOffset.UtcNow);
                    return Task.FromResult(Response.FromValue(receipt, new Mock<Response>().Object));
                });
            Queue.Setup(q => q.CreateIfNotExistsAsync(It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Response?)null);

            Sut = new SessionDeletionProducer(
                Storage.Object, Builder.Object, Blob.Object,
                AdminConfig.Object, Maintenance.Object, TestNotifications.CapturingOpsEvents(OpsEvents), Queue.Object,
                NullLogger<SessionDeletionProducer>.Instance);
        }

        /// <summary>
        /// Call after <see cref="SetHappyPath"/>: records the ManifestId of the first CAS and every
        /// revert of the Preparing lock, with the state of the token the revert ran on.
        /// </summary>
        public void TrackLock(Exception? releaseThrows = null)
        {
            Storage.Setup(s => s.CasSetSessionDeletionStateAsync(
                    It.IsAny<string>(), It.IsAny<string>(),
                    SessionDeletionState.None, SessionDeletionState.Preparing,
                    It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync<string, string, string, string, string?, CancellationToken, TableStorageService, TableStorageService.SessionDeletionStateCasResult>(
                    (_, _, _, _, mid, _) =>
                    {
                        StampedManifestId = mid;
                        return new TableStorageService.SessionDeletionStateCasResult
                        {
                            Outcome = TableStorageService.SessionDeletionStateCasOutcome.Updated,
                            CurrentState = SessionDeletionState.Preparing,
                            CurrentManifestId = mid,
                        };
                    });

            Storage.Setup(s => s.ReleaseFailedPreparingAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns<string, string, string, string, CancellationToken>((tenantId, sessionId, manifestId, failure, ct) =>
                {
                    Releases.Add((tenantId, sessionId, manifestId, failure, ct.IsCancellationRequested, ct.CanBeCanceled));
                    return releaseThrows != null
                        ? Task.FromException<int?>(releaseThrows)
                        : Task.FromResult<int?>(1);
                });
        }

        public void SetBuildFailure(Exception failure)
        {
            Builder.Setup(b => b.WriteAsync(
                    It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<DeletionActor>(), It.IsAny<DeletionRetentionContext>(), It.IsAny<CancellationToken>(),
                    It.IsAny<string?>()))
                .ThrowsAsync(failure);
        }

        public void SetKillSwitch(bool active)
        {
            // PR5 finding 1: producer checks the kill-switch via the uncached helper, not via
            // the 5-minute-cached GetConfigurationAsync. Mock both surfaces so the existing
            // happy-path tests still pass alongside the kill-switch test.
            AdminConfig.Setup(a => a.GetConfigurationAsync())
                       .ReturnsAsync(new AdminConfiguration { SessionDeletionKillSwitch = active });
            AdminConfig.Setup(a => a.IsSessionDeletionKillSwitchActiveAsync())
                       .ReturnsAsync(active);
        }

        public void SetSessionMissing()
        {
            Storage.Setup(s => s.CasSetSessionDeletionStateAsync(
                    It.IsAny<string>(), It.IsAny<string>(),
                    SessionDeletionState.None, SessionDeletionState.Preparing,
                    It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TableStorageService.SessionDeletionStateCasResult
                {
                    Outcome = TableStorageService.SessionDeletionStateCasOutcome.SessionMissing,
                });
        }

        public void SetWrongState(string currentState, string? currentManifestId)
        {
            Storage.Setup(s => s.CasSetSessionDeletionStateAsync(
                    It.IsAny<string>(), It.IsAny<string>(),
                    SessionDeletionState.None, SessionDeletionState.Preparing,
                    It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TableStorageService.SessionDeletionStateCasResult
                {
                    Outcome = TableStorageService.SessionDeletionStateCasOutcome.WrongState,
                    CurrentState = currentState,
                    CurrentManifestId = currentManifestId,
                });
        }

        public void SetCasOutcome1(TableStorageService.SessionDeletionStateCasOutcome outcome)
        {
            Storage.Setup(s => s.CasSetSessionDeletionStateAsync(
                    It.IsAny<string>(), It.IsAny<string>(),
                    SessionDeletionState.None, SessionDeletionState.Preparing,
                    It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TableStorageService.SessionDeletionStateCasResult { Outcome = outcome });
        }

        public void SetCasOutcome2(TableStorageService.SessionDeletionStateCasOutcome outcome)
        {
            Storage.Setup(s => s.CasSetSessionDeletionStateAsync(
                    It.IsAny<string>(), It.IsAny<string>(),
                    SessionDeletionState.Preparing, SessionDeletionState.Queued,
                    It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TableStorageService.SessionDeletionStateCasResult { Outcome = outcome });
        }

        public void SetHappyPath()
        {
            // Step 1: CAS None → Preparing.
            Storage.Setup(s => s.CasSetSessionDeletionStateAsync(
                    It.IsAny<string>(), It.IsAny<string>(),
                    SessionDeletionState.None, SessionDeletionState.Preparing,
                    It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync<string, string, string, string, string?, CancellationToken, TableStorageService, TableStorageService.SessionDeletionStateCasResult>(
                    (_, _, _, _, mid, _) => new TableStorageService.SessionDeletionStateCasResult
                    {
                        Outcome = TableStorageService.SessionDeletionStateCasOutcome.Updated,
                        CurrentState = SessionDeletionState.Preparing,
                        CurrentManifestId = mid,
                    });

            // Step 2: Builder honors the producer's pre-allocated ManifestId so SchemaHash stays consistent.
            Builder.Setup(b => b.WriteAsync(
                    It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<DeletionActor>(), It.IsAny<DeletionRetentionContext>(), It.IsAny<CancellationToken>(),
                    It.IsAny<string?>()))
                .Returns((Stream json, string tid, string sid, string reason, DeletionActor actor, DeletionRetentionContext ctx, CancellationToken ct, string? preAllocatedId) =>
                    DeletionManifestFakes.WriteAsync(new DeletionManifest
                    {
                        ManifestId = preAllocatedId ?? "BUILDER-FALLBACK",
                        TenantId = tid,
                        SessionId = sid,
                        CreatedAt = DateTime.UtcNow,
                        CreatedBy = actor,
                        Reason = reason,
                        RetentionContext = ctx,
                    }, json, ct));

            // Step 3: snapshot blob upload runs the builder and returns a pointer.
            Blob.AcceptDeletionManifestUpload(new string('a', 64));

            // Step 4: progress blob upload returns an ETag.
            Blob.Setup(b => b.UploadInitialDeletionProgressAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync("\"0xPROGRESSETAG\"");

            // Step 6: CAS Preparing → Queued.
            Storage.Setup(s => s.CasSetSessionDeletionStateAsync(
                    It.IsAny<string>(), It.IsAny<string>(),
                    SessionDeletionState.Preparing, SessionDeletionState.Queued,
                    It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TableStorageService.SessionDeletionStateCasResult
                {
                    Outcome = TableStorageService.SessionDeletionStateCasOutcome.Updated,
                    CurrentState = SessionDeletionState.Queued,
                });
        }
    }
}
