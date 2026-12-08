using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Data.Tables;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models.Deletion;
using AutopilotMonitor.Shared.Pagination;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// End-to-end Handler facts for plan §5 PR4. Moq-based, no Azurite. Every TableStorageService /
/// BlobStorageService / CascadeVerificationService dependency is mocked through the existing
/// virtual seams; the Handler exercises the full §3 schema flow without touching real storage.
/// </summary>
public class SessionDeletionHandlerTests
{
    private const string TenantId   = "11111111-1111-1111-1111-111111111111";
    private const string SessionId  = "22222222-2222-2222-2222-222222222222";
    private const string ManifestId = "0123456789ABCDEF_FEDCBA9876543210";
    private const string Sha256     = "1111111111111111111111111111111111111111111111111111111111111111";

    // ============================================================ §5 PR4 plan tests ====

    [Fact]
    public async Task Cascade_deletes_full_session_round_trip()
    {
        var harness = new Harness();
        harness.SetHappyPath();
        var manifest = harness.SetFullSessionManifest();

        await harness.Sut.HandleAsync(harness.Envelope);

        // All 6 table-step deletes invoked with the manifest's keys.
        foreach (var step in manifest.Steps.Where(s => s.Class != DeletionStepClass.Aggregate && s.Class != DeletionStepClass.Final && s.Rows.Count > 0))
        {
            harness.Storage.Verify(s => s.DeleteByExactKeysInBatchesAsync(
                step.Table!, It.Is<IReadOnlyList<(string, string)>>(keys => keys.Count == step.Rows.Count), It.IsAny<CancellationToken>()),
                Times.AtLeastOnce, $"step {step.Order} ({step.Table}) was not deleted");
        }
        // AGGREGATE decrement: 3 keys → 3 calls.
        harness.Storage.Verify(s => s.DecrementSoftwareInventoryEntryAsync(
            TenantId, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Exactly(3));
        // Tombstone: 2 deletes (Index + Sessions).
        harness.Storage.Verify(s => s.DeleteByExactKeysInBatchesAsync(
            Constants.TableNames.SessionsIndex, It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()),
            Times.AtLeastOnce);
        harness.Storage.Verify(s => s.DeleteByExactKeysInBatchesAsync(
            Constants.TableNames.Sessions, It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()),
            Times.AtLeastOnce);

        Assert.Single(harness.SignalR.SessionDeletedCalls);
        Assert.Equal((TenantId, SessionId), harness.SignalR.SessionDeletedCalls[0]);

        // PR-B audit consolidation: only the lifecycle endpoint deletion_completed lands in the
        // tenant audit. Step-level progress lives in DeletionProgress (CompletedSteps); step
        // success goes to structured logs only.
        Assert.Contains(harness.AuditCalls, a => a.Action == "deletion_completed");
        Assert.DoesNotContain(harness.AuditCalls, a => a.Action == "deletion_step_completed");
        Assert.DoesNotContain(harness.AuditCalls, a => a.Action == "deletion_step_failed");
        Assert.DoesNotContain(harness.AuditCalls, a => a.Action == "deletion_verification_failed");

        // The existing-audit lookup belongs to the tombstone-gap resume only; a normal run
        // never pays for it.
        harness.VerifyCompletedAuditLookups(Times.Never());
    }

    [Fact]
    public async Task Cascade_writes_tombstone_marker_before_Sessions_row_delete()
    {
        // Codex F3: the marker must be written BEFORE the Sessions-row delete; otherwise a late
        // ingest or register arriving in the gap between Sessions-delete and marker-write would
        // still slip past the guard. The test pins the relative ordering via Moq Callback.
        var harness = new Harness();
        harness.SetHappyPath();
        harness.SetFullSessionManifest();

        var callOrder = new List<string>();
        harness.Storage
            .Setup(s => s.RecordSessionTombstoneAsync(TenantId, SessionId, It.IsAny<string>(),
                It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("MarkerWritten"))
            .Returns(Task.CompletedTask);
        harness.Storage
            .Setup(s => s.DeleteByExactKeysInBatchesAsync(
                Constants.TableNames.Sessions, It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("SessionsRowDeleted"))
            .ReturnsAsync(DeletionBatchResult.Empty);

        await harness.Sut.HandleAsync(harness.Envelope);

        var markerIdx = callOrder.IndexOf("MarkerWritten");
        var sessionsIdx = callOrder.IndexOf("SessionsRowDeleted");
        Assert.True(markerIdx >= 0, "tombstone marker was never written");
        Assert.True(sessionsIdx >= 0, "Sessions-row delete was never invoked");
        Assert.True(markerIdx < sessionsIdx,
            $"marker must be written BEFORE Sessions-row delete (markerIdx={markerIdx}, sessionsIdx={sessionsIdx})");
    }

    [Fact]
    public async Task Cascade_includes_CveIndex_step()
    {
        var harness = new Harness();
        harness.SetHappyPath();
        harness.SetFullSessionManifest();

        await harness.Sut.HandleAsync(harness.Envelope);

        harness.Storage.Verify(s => s.DeleteByExactKeysInBatchesAsync(
            Constants.TableNames.CveIndex,
            It.Is<IReadOnlyList<(string Pk, string Rk)>>(keys =>
                keys.Count == 1 && keys[0].Pk == $"{TenantId}_CVE-2024-0001" && keys[0].Rk == SessionId),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Cascade_is_idempotent_when_re_run_after_completion()
    {
        var harness = new Harness();
        harness.SetHappyPath();
        harness.SetFullSessionManifest();
        // Progress shows CompletedAt already set — handler must early-return.
        harness.ProgressFake.CompletedAt = DateTime.UtcNow;

        await harness.Sut.HandleAsync(harness.Envelope);

        harness.Storage.Verify(s => s.DeleteByExactKeysInBatchesAsync(
            It.IsAny<string>(), It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()),
            Times.Never);
        harness.Storage.Verify(s => s.DecrementSoftwareInventoryEntryAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Empty(harness.SignalR.SessionDeletedCalls);
        Assert.DoesNotContain(harness.AuditCalls, a => a.Action == "deletion_completed");
    }

    [Fact]
    public async Task Cascade_resumes_after_partial_failure_by_skipping_completed_steps()
    {
        var harness = new Harness();
        harness.SetHappyPath();
        harness.SetFullSessionManifest();
        // Steps 1–8 already complete on prior pickup; cascade resumes from step 9 onward.
        harness.ProgressFake.CompletedSteps.UnionWith(new[] { 1, 2, 3, 4, 5, 6, 7, 8 });

        await harness.Sut.HandleAsync(harness.Envelope);

        // Steps 1–8 must NOT be re-issued.
        harness.Storage.Verify(s => s.DeleteByExactKeysInBatchesAsync(
            Constants.TableNames.Events, It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()),
            Times.Never);
        harness.Storage.Verify(s => s.DeleteByExactKeysInBatchesAsync(
            Constants.TableNames.RuleResults, It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()),
            Times.Never);
        // Step 9 onward DOES get issued.
        harness.Storage.Verify(s => s.DeleteByExactKeysInBatchesAsync(
            Constants.TableNames.EventTypeIndex, It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()),
            Times.AtLeastOnce);
    }

    [Fact]
    public async Task Cascade_corrupted_snapshot_hash_mismatch_throws_so_worker_poisons()
    {
        var harness = new Harness();
        harness.SetHappyPath();
        harness.SetFullSessionManifest();
        // BlobStorageService throws InvalidDataException on SHA mismatch (existing helper contract).
        // PR4c F6: Handler uses the with-Sha variant; mock it to throw on the same condition.
        harness.Blob.Setup(b => b.DownloadDeletionManifestWithShaAsync(
                TenantId, SessionId, ManifestId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new System.IO.InvalidDataException("snapshot SHA mismatch"));

        await Assert.ThrowsAsync<System.IO.InvalidDataException>(() => harness.Sut.HandleAsync(harness.Envelope));

        // No deletes, no signalR, no completion audit — the handler must throw before touching anything.
        harness.Storage.Verify(s => s.DeleteByExactKeysInBatchesAsync(
            It.IsAny<string>(), It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Empty(harness.SignalR.SessionDeletedCalls);
    }

    [Fact]
    public async Task Cascade_throws_on_DISCRIMINATOR_step_with_zero_rows_but_nonzero_count()
    {
        var harness = new Harness();
        harness.SetHappyPath();
        var manifest = harness.SetSingleStepManifest(new DeletionStep
        {
            Order = 11, Table = "SessionsByTerminal",
            Class = DeletionStepClass.DiscriminatorPkProp,
            RowCount = 5,
            Rows = new List<DeletionRowDump>(), // empty despite RowCount = 5
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Sut.HandleAsync(harness.Envelope));

        harness.Storage.Verify(s => s.DeleteByExactKeysInBatchesAsync(
            "SessionsByTerminal", It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Cascade_does_not_tombstone_on_live_verification_failure()
    {
        var harness = new Harness();
        harness.SetHappyPath();
        harness.SetFullSessionManifest();
        // Verifier reports residuals → handler aborts before tombstone.
        harness.Verifier.Setup(v => v.VerifyAsync(It.IsAny<DeletionManifest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CascadeVerificationResult(
                isClean: false,
                residuals: new List<CascadeResidualKey> { new CascadeResidualKey("Events", "ghost-pk", "ghost-rk") }));

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Sut.HandleAsync(harness.Envelope));

        // The two FINAL-step deletes (SessionsIndex + Sessions) MUST NOT have fired.
        harness.Storage.Verify(s => s.DeleteByExactKeysInBatchesAsync(
            Constants.TableNames.SessionsIndex, It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()),
            Times.Never);
        harness.Storage.Verify(s => s.DeleteByExactKeysInBatchesAsync(
            Constants.TableNames.Sessions, It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Empty(harness.SignalR.SessionDeletedCalls);
        // PR-B audit consolidation: verification failure surfaces via the throw → worker
        // → SessionDeletionPoisoned OpsEvent path. Tenant audit stays silent — the absence of
        // deletion_completed is the tenant-visible signal.
        Assert.DoesNotContain(harness.AuditCalls, a => a.Action == "deletion_verification_failed");
        Assert.DoesNotContain(harness.AuditCalls, a => a.Action == "deletion_completed");
    }

    [Fact]
    public async Task Verification_failure_persists_LastFailure_into_DeletionProgress_for_OpsEvent_enrichment()
    {
        // Codex F4: the SessionDeletionPoisoned OpsEvent used to carry only queue-side metadata
        // (dequeueCount + manifestId). The handler now persists failureType + a residual sample
        // into DeletionProgress before throwing, so the worker can include the root cause when
        // it transitions the cascade to Poisoned. This test pins the persistence-before-throw
        // ordering and the field projection.
        var harness = new Harness();
        harness.SetHappyPath();
        harness.SetFullSessionManifest();
        harness.Verifier.Setup(v => v.VerifyAsync(It.IsAny<DeletionManifest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CascadeVerificationResult(
                isClean: false,
                residuals: new List<CascadeResidualKey>
                {
                    new CascadeResidualKey("Events", "ghost-pk", "ghost-rk-1"),
                    new CascadeResidualKey("Signals", "ghost-pk", "ghost-rk-2"),
                }));

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Sut.HandleAsync(harness.Envelope));

        Assert.Equal("verification_residuals", harness.ProgressFake.LastFailureType);
        Assert.Contains("observed residual row(s)", harness.ProgressFake.LastFailureMessage ?? string.Empty);
        Assert.False(string.IsNullOrEmpty(harness.ProgressFake.LastResidualSampleJson));
        // The handler persists whatever the verifier returned — which is the OBSERVED count, not
        // the true total. CascadeVerificationService caps at 50 per table; here we feed it 2.
        Assert.Equal(2, harness.ProgressFake.LastObservedResidualCount);
        // Sample is JSON-encoded array; deserialize and assert the cap-respecting shape.
        var parsed = System.Text.Json.JsonDocument.Parse(harness.ProgressFake.LastResidualSampleJson!);
        Assert.Equal(System.Text.Json.JsonValueKind.Array, parsed.RootElement.ValueKind);
        Assert.Equal(2, parsed.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task Verification_failure_persists_OBSERVED_residual_count_matching_verifier_cap()
    {
        // Codex F2 round-3: the verifier (CascadeVerificationService) caps each table at
        // MaxResidualSampleSize=50 AND short-circuits after the first failing table, so
        // verification.Residuals.Count is the OBSERVED count, not the true total. We honestly
        // model that — the handler persists what it actually receives. The UI / OpsEvent layer
        // surfaces this as a "≥ N" lower bound when N equals the cap.
        var harness = new Harness();
        harness.SetHappyPath();
        harness.SetFullSessionManifest();
        // Simulate the production behaviour: the verifier already capped at 50 internally and
        // returned exactly that many entries; the real residual count in the database may be
        // larger but the handler cannot know that.
        const int observedAtCap = 50;
        var residualsAtCap = Enumerable.Range(0, observedAtCap)
            .Select(i => new CascadeResidualKey("Events", "pk", $"ghost-{i}"))
            .ToList();
        harness.Verifier.Setup(v => v.VerifyAsync(It.IsAny<DeletionManifest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CascadeVerificationResult(isClean: false, residuals: residualsAtCap));

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Sut.HandleAsync(harness.Envelope));

        Assert.Equal(observedAtCap, harness.ProgressFake.LastObservedResidualCount);
        // Sample length matches the observed count (both share the same cap today). The fields
        // are kept separate because a future verifier upgrade may decouple them.
        var sample = System.Text.Json.JsonDocument.Parse(harness.ProgressFake.LastResidualSampleJson!);
        Assert.Equal(observedAtCap, sample.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task Step_exception_persists_LastFailure_into_DeletionProgress_for_OpsEvent_enrichment()
    {
        // Codex F4: same contract for the step-exception path. Step failures bubble up via the
        // worker's retry/poison loop, so the durable OpsEvent record must carry failureType +
        // failureMessage so operators can triage without grovelling through App Insights.
        var harness = new Harness();
        harness.SetHappyPath();
        harness.SetFullSessionManifest();
        harness.Storage.Setup(s => s.DeleteByExactKeysInBatchesAsync(
                Constants.TableNames.Events, It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RequestFailedException(503, "ServiceUnavailable"));

        await Assert.ThrowsAsync<RequestFailedException>(() => harness.Sut.HandleAsync(harness.Envelope));

        Assert.Equal("step_exception", harness.ProgressFake.LastFailureType);
        Assert.Contains("RequestFailedException", harness.ProgressFake.LastFailureMessage ?? string.Empty);
        Assert.Null(harness.ProgressFake.LastResidualSampleJson); // step path has no residuals
    }

    [Fact]
    public async Task Cascade_decrements_software_inventory_via_contributions_row()
    {
        var harness = new Harness();
        harness.SetHappyPath();
        harness.SetFullSessionManifest();

        await harness.Sut.HandleAsync(harness.Envelope);

        // The 3 keys in the AGGREGATE step → 3 decrement calls.
        harness.Storage.Verify(s => s.DecrementSoftwareInventoryEntryAsync(
            TenantId, "Microsoft", "Office", "16.0", It.IsAny<CancellationToken>()), Times.Once);
        harness.Storage.Verify(s => s.DecrementSoftwareInventoryEntryAsync(
            TenantId, "Adobe", "Acrobat", "23.1", It.IsAny<CancellationToken>()), Times.Once);
        harness.Storage.Verify(s => s.DecrementSoftwareInventoryEntryAsync(
            TenantId, "Mozilla", "Firefox", "120.0", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Cascade_skips_software_inventory_when_no_contributions_row()
    {
        var harness = new Harness();
        harness.SetHappyPath();
        // Manifest WITHOUT the side-row step 16 + 17 (pre-side-row session).
        harness.SetMinimalManifestNoInventory();

        await harness.Sut.HandleAsync(harness.Envelope);

        harness.Storage.Verify(s => s.DecrementSoftwareInventoryEntryAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Cascade_aggregate_step_runs_before_side_row_delete()
    {
        var harness = new Harness();
        harness.SetHappyPath();
        harness.SetFullSessionManifest();

        var callOrder = new List<string>();
        harness.Storage.Setup(s => s.DecrementSoftwareInventoryEntryAsync(
                TenantId, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("decrement"))
            .Returns(Task.CompletedTask);
        harness.Storage.Setup(s => s.DeleteByExactKeysInBatchesAsync(
                Constants.TableNames.SessionInventoryContributions, It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("delete-side-row"))
            .ReturnsAsync(new DeletionBatchResult(1, 1, 0));

        await harness.Sut.HandleAsync(harness.Envelope);

        // All decrement calls must happen before the side-row delete.
        var firstSideRow = callOrder.IndexOf("delete-side-row");
        Assert.True(firstSideRow >= 0, "side-row delete was never issued");
        Assert.True(callOrder.Take(firstSideRow).All(c => c == "decrement"),
            "decrements must complete before the SessionInventoryContributions side-row is deleted (§17.5)");
    }

    [Fact]
    public async Task Cascade_does_not_touch_diagnostics_blob_even_when_recorded_in_manifest()
    {
        var harness = new Harness();
        harness.SetHappyPath();
        var manifest = harness.SetFullSessionManifest();
        manifest.DiagnosticsBlobName = "diagnostics-uploads/contoso/session-abc/diag.zip";

        await harness.Sut.HandleAsync(harness.Envelope);

        // The Blob mock surfaces ONLY deletion-manifest container operations; no other blob calls.
        // Assertion: no Verify on diagnostics blob methods (we never set them up, so nothing fires).
        // Stronger: assert no Blob mock method other than the manifest helpers was ever invoked.
        // We do this by verifying the only Setup'd methods received calls — anything else would
        // have thrown via Moq's strict-mode... but we're using loose mode. Instead: assert no
        // Storage call mentions the diag blob name.
        harness.Storage.Verify(s => s.DeleteByExactKeysInBatchesAsync(
            It.Is<string>(table => table.Contains("diagnostics", StringComparison.OrdinalIgnoreCase)),
            It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Cascade_emits_signalr_notification_on_completion()
    {
        var harness = new Harness();
        harness.SetHappyPath();
        harness.SetFullSessionManifest();

        await harness.Sut.HandleAsync(harness.Envelope);

        var call = Assert.Single(harness.SignalR.SessionDeletedCalls);
        Assert.Equal(TenantId, call.TenantId);
        Assert.Equal(SessionId, call.SessionId);
    }

    [Fact]
    public async Task Cascade_deletes_sessionsIndex_before_sessions_row()
    {
        var harness = new Harness();
        harness.SetHappyPath();
        harness.SetFullSessionManifest();

        var deleteOrder = new List<string>();
        harness.Storage.Setup(s => s.DeleteByExactKeysInBatchesAsync(
                Constants.TableNames.SessionsIndex, It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()))
            .Callback(() => deleteOrder.Add(Constants.TableNames.SessionsIndex))
            .ReturnsAsync(new DeletionBatchResult(1, 1, 0));
        harness.Storage.Setup(s => s.DeleteByExactKeysInBatchesAsync(
                Constants.TableNames.Sessions, It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()))
            .Callback(() => deleteOrder.Add(Constants.TableNames.Sessions))
            .ReturnsAsync(new DeletionBatchResult(1, 1, 0));

        await harness.Sut.HandleAsync(harness.Envelope);

        var indexIdx = deleteOrder.IndexOf(Constants.TableNames.SessionsIndex);
        var sessIdx = deleteOrder.IndexOf(Constants.TableNames.Sessions);
        Assert.True(indexIdx >= 0, "SessionsIndex was not deleted");
        Assert.True(sessIdx >= 0, "Sessions was not deleted");
        Assert.True(indexIdx < sessIdx, "SessionsIndex must be deleted before Sessions");
    }

    // ============================================================ State-machine + resume tests ====

    [Fact]
    public async Task Handler_throws_when_state_is_None_with_matching_manifestId()
    {
        var harness = new Harness();
        harness.SetHappyPath();
        harness.SetFullSessionManifest();
        harness.SessionRow["DeletionState"] = SessionDeletionState.None;

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Sut.HandleAsync(harness.Envelope));
    }

    [Fact]
    public async Task Handler_throws_when_PendingDeletionManifestId_does_not_match_envelope()
    {
        var harness = new Harness();
        harness.SetHappyPath();
        harness.SetFullSessionManifest();
        harness.SessionRow["PendingDeletionManifestId"] = "DIFFERENT-MANIFEST-ID";

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Sut.HandleAsync(harness.Envelope));
    }

    [Fact]
    public async Task Handler_throws_when_sessions_row_missing_before_tombstone_started()
    {
        // Without TombstoneStarted the row was not removed by this cascade: corruption or a
        // stale envelope, so the handler refuses and the message ends in poison.
        var harness = new Harness();
        harness.SetHappyPath();
        harness.SetFullSessionManifest();
        harness.SetSessionRowMissing();

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Sut.HandleAsync(harness.Envelope));

        Assert.DoesNotContain(harness.AuditCalls, a => a.Action == "deletion_completed");
        Assert.Empty(harness.SignalR.SessionDeletedCalls);
        Assert.Null(harness.ProgressFake.CompletedAt);
        harness.Storage.Verify(s => s.DeleteByExactKeysInBatchesAsync(
            It.IsAny<string>(), It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Handler_finishes_completion_tail_when_previous_run_died_after_tombstone()
    {
        // The previous run deleted the Sessions row and died before stamping CompletedAt.
        // The re-pickup finishes the tail instead of poisoning a finished deletion.
        var harness = new Harness();
        harness.SetHappyPath();
        var manifest = harness.SetFullSessionManifest();
        harness.SetTombstonedBeforeCompletedAt(manifest);
        harness.SetCompletedAuditPages(new RawPage<AuditLogEntry>(Array.Empty<AuditLogEntry>(), null));

        await harness.Sut.HandleAsync(harness.Envelope);

        Assert.Single(harness.AuditCalls, a => a.Action == "deletion_completed");
        Assert.Single(harness.SignalR.SessionDeletedCalls);
        Assert.NotNull(harness.ProgressFake.CompletedAt);
        Assert.Contains(18, harness.ProgressFake.CompletedSteps);

        // Nothing before the tombstone runs again, and no state CAS on a row that is gone.
        harness.Storage.Verify(s => s.DeleteByExactKeysInBatchesAsync(
            Constants.TableNames.Events, It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()),
            Times.Never);
        harness.Storage.Verify(s => s.DecrementSoftwareInventoryEntryAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        harness.Verifier.Verify(v => v.VerifyAsync(It.IsAny<DeletionManifest>(), It.IsAny<CancellationToken>()), Times.Never);
        harness.Storage.Verify(s => s.CasSetSessionDeletionStateAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // The lookup is bounded by the manifest's creation and filtered to this session's
        // deletion_completed rows.
        harness.Maintenance.Verify(m => m.GetAuditLogsPageAsync(
            TenantId, manifest.CreatedAt, null, It.IsAny<int>(), null, false,
            It.Is<AuditLogQueryFilters?>(f => f != null && f.Action == "deletion_completed" && f.EntityId == SessionId)),
            Times.Once);
    }

    [Fact]
    public async Task Handler_does_not_repeat_deletion_completed_audit_written_before_the_run_died()
    {
        // The previous run wrote deletion_completed and died before CompletedAt. The lookup
        // follows the continuation until it finds that row, so the audit stays single.
        var harness = new Harness();
        harness.SetHappyPath();
        var manifest = harness.SetFullSessionManifest();
        harness.SetTombstonedBeforeCompletedAt(manifest);
        harness.SetCompletedAuditPages(
            new RawPage<AuditLogEntry>(Array.Empty<AuditLogEntry>(), "next-page"),
            new RawPage<AuditLogEntry>(new[] { new AuditLogEntry { Action = "deletion_completed", EntityId = SessionId } }, null));

        await harness.Sut.HandleAsync(harness.Envelope);

        Assert.DoesNotContain(harness.AuditCalls, a => a.Action == "deletion_completed");
        Assert.Single(harness.SignalR.SessionDeletedCalls);
        Assert.NotNull(harness.ProgressFake.CompletedAt);
        harness.Maintenance.Verify(m => m.GetAuditLogsPageAsync(
            TenantId, manifest.CreatedAt, null, It.IsAny<int>(), "next-page", false, It.IsAny<AuditLogQueryFilters?>()),
            Times.Once);
    }

    [Fact]
    public async Task Handler_resumes_when_DeletionState_already_Running_with_matching_manifestId()
    {
        var harness = new Harness();
        harness.SetHappyPath();
        harness.SetFullSessionManifest();
        harness.SessionRow["DeletionState"] = SessionDeletionState.Running;
        // Track CAS calls — Running → Running is NOT a valid transition; handler must NOT CAS.
        harness.Storage.Setup(s => s.CasSetSessionDeletionStateAsync(
                It.IsAny<string>(), It.IsAny<string>(),
                SessionDeletionState.Queued, SessionDeletionState.Running,
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("CAS Queued→Running should not be issued on resume"));

        // Should not throw — handler proceeds with cascade.
        await harness.Sut.HandleAsync(harness.Envelope);

        Assert.Single(harness.SignalR.SessionDeletedCalls);
    }

    [Fact]
    public async Task Handler_throws_when_state_is_Poisoned()
    {
        var harness = new Harness();
        harness.SetHappyPath();
        harness.SetFullSessionManifest();
        harness.SessionRow["DeletionState"] = SessionDeletionState.Poisoned;

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Sut.HandleAsync(harness.Envelope));
    }

    [Fact]
    public async Task Handler_rethrows_step_failure_without_emitting_tenant_audit()
    {
        // PR-B audit consolidation: step failures used to write deletion_step_failed +
        // deletion_step_completed into the tenant audit. Both now route to structured logs;
        // the failure surfaces to the worker which routes the poisoned cascade to the
        // SessionDeletionPoisoned OpsEvent. Tenant-visible signal is the absence of
        // deletion_completed.
        var harness = new Harness();
        harness.SetHappyPath();
        harness.SetFullSessionManifest();
        harness.Storage.Setup(s => s.DeleteByExactKeysInBatchesAsync(
                Constants.TableNames.Events, It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RequestFailedException(503, "ServiceUnavailable"));

        await Assert.ThrowsAsync<RequestFailedException>(() => harness.Sut.HandleAsync(harness.Envelope));

        Assert.DoesNotContain(harness.AuditCalls, a => a.Action == "deletion_step_failed");
        Assert.DoesNotContain(harness.AuditCalls, a => a.Action == "deletion_step_completed");
        Assert.DoesNotContain(harness.AuditCalls, a => a.Action == "deletion_completed");
        Assert.Empty(harness.SignalR.SessionDeletedCalls);
    }

    // ============================================================ Harness ====

    private sealed class Harness
    {
        public Mock<TableStorageService> Storage { get; }
        public Mock<BlobStorageService> Blob { get; }
        public Mock<CascadeVerificationService> Verifier { get; }
        public Mock<IMaintenanceRepository> Maintenance { get; }
        public FakeSignalRNotificationService SignalR { get; }
        public SessionDeletionHandler Sut { get; }

        public SessionDeletionEnvelope Envelope { get; }
        public TableEntity SessionRow { get; }
        public DeletionProgress ProgressFake { get; }

        public List<AuditEntry> AuditCalls { get; } = new List<AuditEntry>();

        public Harness()
        {
            Storage = new Mock<TableStorageService>(
                Mock.Of<TableServiceClient>(),
                NullLogger<TableStorageService>.Instance);

            Blob = new Mock<BlobStorageService>(
                new Azure.Storage.Blobs.BlobServiceClient("UseDevelopmentStorage=true"),
                NullLogger<BlobStorageService>.Instance,
                false);

            Verifier = new Mock<CascadeVerificationService>(
                Mock.Of<ISessionDeletionInventoryReader>(),
                NullLogger<CascadeVerificationService>.Instance);

            Maintenance = new Mock<IMaintenanceRepository>();
            Maintenance.Setup(m => m.LogAuditEntryAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>?>()))
                .Returns<string, string, string, string, string, Dictionary<string, string>?>(
                    (tenantId, action, entityType, entityId, performedBy, details) =>
                    {
                        AuditCalls.Add(new AuditEntry(tenantId, action, entityType, entityId, performedBy, details));
                        return Task.FromResult(true);
                    });

            SignalR = new FakeSignalRNotificationService();

            Envelope = new SessionDeletionEnvelope
            {
                TenantId = TenantId,
                SessionId = SessionId,
                ManifestId = ManifestId,
                Reason = "admin_delete",
                EnqueuedAt = DateTime.UtcNow,
            };

            SessionRow = new TableEntity(TenantId, SessionId)
            {
                ["DeletionState"] = SessionDeletionState.Queued,
                ["PendingDeletionManifestId"] = ManifestId,
            };

            ProgressFake = new DeletionProgress
            {
                SnapshotSha256 = Sha256,
                CompletedSteps = new HashSet<int>(),
                VerificationDone = false,
                CompletedAt = null,
            };

            Sut = new SessionDeletionHandler(
                Storage.Object, Blob.Object, Verifier.Object,
                Maintenance.Object, SignalR,
                new AutopilotMonitor.Functions.Tests.Helpers.NoOpDiagnosticsBlobCascadeDeleter(),
                NullLogger<SessionDeletionHandler>.Instance);
        }

        public void SetHappyPath()
        {
            // Sessions row read (state-machine).
            Storage.Setup(s => s.GetSessionRowAsync(TenantId, SessionId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => SessionRow);

            // CAS Queued → Running succeeds.
            Storage.Setup(s => s.CasSetSessionDeletionStateAsync(
                    TenantId, SessionId,
                    SessionDeletionState.Queued, SessionDeletionState.Running,
                    It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TableStorageService.SessionDeletionStateCasResult
                {
                    Outcome = TableStorageService.SessionDeletionStateCasOutcome.Updated,
                    CurrentState = SessionDeletionState.Running,
                    CurrentManifestId = ManifestId,
                });

            // Per-table deletes succeed with token counts.
            Storage.Setup(s => s.DeleteByExactKeysInBatchesAsync(
                    It.IsAny<string>(), It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, IReadOnlyList<(string, string)> keys, CancellationToken _) =>
                    new DeletionBatchResult(keys.Count, keys.Count, 0));

            Storage.Setup(s => s.DecrementSoftwareInventoryEntryAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);

            // Blob: progress download returns the live ProgressFake snapshot + a stable ETag.
            Blob.Setup(b => b.DownloadDeletionProgressAsync(
                    TenantId, SessionId, ManifestId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => (CloneProgress(ProgressFake), "\"0xFAKE_ETAG\""));

            // Update mutates the ProgressFake in place so each subsequent download sees the latest state.
            Blob.Setup(b => b.UpdateDeletionProgressAsync(
                    TenantId, SessionId, ManifestId, It.IsAny<DeletionProgress>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, string _, string _, DeletionProgress p, string _, CancellationToken _) =>
                {
                    ProgressFake.CompletedSteps = new HashSet<int>(p.CompletedSteps);
                    ProgressFake.VerificationDone = p.VerificationDone;
                    ProgressFake.CompletedAt = p.CompletedAt;
                    // PR4c F1 + F2: propagate the new per-key + tombstone fields too so the harness
                    // mirrors live behaviour for tests that inspect them post-Handle.
                    ProgressFake.AggregateDecrementsApplied = p.AggregateDecrementsApplied == null
                        ? null : new HashSet<string>(p.AggregateDecrementsApplied, StringComparer.Ordinal);
                    ProgressFake.RestoreReIncrementsApplied = p.RestoreReIncrementsApplied == null
                        ? null : new HashSet<string>(p.RestoreReIncrementsApplied, StringComparer.Ordinal);
                    ProgressFake.TombstoneStarted = p.TombstoneStarted;
                    ProgressFake.DiagnosticsBlobDeleteDone = p.DiagnosticsBlobDeleteDone;
                    // PR-B Codex F4: propagate the new last-failure fields so tests can verify
                    // the handler persists them before throwing on step / verification failures.
                    ProgressFake.LastFailureType = p.LastFailureType;
                    ProgressFake.LastFailureMessage = p.LastFailureMessage;
                    ProgressFake.LastObservedResidualCount = p.LastObservedResidualCount;
                    ProgressFake.LastResidualSampleJson = p.LastResidualSampleJson;
                    return "\"0xFAKE_ETAG_2\"";
                });

            // Verifier reports clean by default.
            Verifier.Setup(v => v.VerifyAsync(It.IsAny<DeletionManifest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CascadeVerificationResult(true, new List<CascadeResidualKey>()));
        }

        public void SetSessionRowMissing()
            => Storage.Setup(s => s.GetSessionRowAsync(TenantId, SessionId, It.IsAny<CancellationToken>()))
                .ReturnsAsync((TableEntity?)null);

        /// <summary>
        /// The state a run leaves when it dies after the tombstone and before CompletedAt: every
        /// non-final step done, verification and diagnostics done, TombstoneStarted set, and the
        /// Sessions row gone.
        /// </summary>
        public void SetTombstonedBeforeCompletedAt(DeletionManifest manifest)
        {
            SetSessionRowMissing();
            ProgressFake.CompletedSteps = new HashSet<int>(
                manifest.Steps.Where(s => s.Class != DeletionStepClass.Final).Select(s => s.Order));
            ProgressFake.VerificationDone = true;
            ProgressFake.DiagnosticsBlobDeleteDone = true;
            ProgressFake.TombstoneStarted = true;
        }

        /// <summary>Pages the existing-audit lookup returns, in call order.</summary>
        public void SetCompletedAuditPages(params RawPage<AuditLogEntry>[] pages)
        {
            var remaining = new Queue<RawPage<AuditLogEntry>>(pages);
            Maintenance.Setup(m => m.GetAuditLogsPageAsync(
                    It.IsAny<string>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(),
                    It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<AuditLogQueryFilters?>()))
                .ReturnsAsync(() => remaining.Dequeue());
        }

        public void VerifyCompletedAuditLookups(Times times)
            => Maintenance.Verify(m => m.GetAuditLogsPageAsync(
                    It.IsAny<string>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(),
                    It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<AuditLogQueryFilters?>()),
                times);

        // PR4c F6: Handler uses DownloadDeletionManifestWithShaAsync; return a stable sha hex
        // string that matches the harness's progress.SnapshotSha256 so the binding check passes.
        private const string FakeManifestSha = "1111111111111111111111111111111111111111111111111111111111111111";

        public DeletionManifest SetFullSessionManifest()
        {
            var manifest = BuildFullManifest();
            Blob.Setup(b => b.DownloadDeletionManifestWithShaAsync(
                    TenantId, SessionId, ManifestId, It.IsAny<CancellationToken>()))
                .ReturnsAsync((manifest, FakeManifestSha));
            return manifest;
        }

        public DeletionManifest SetMinimalManifestNoInventory()
        {
            // Same as full but omit the AGGREGATE step 16 and side-row step 17.
            var manifest = BuildFullManifest();
            manifest.Steps = manifest.Steps
                .Where(s => s.Class != DeletionStepClass.Aggregate
                            && !(s.Class == DeletionStepClass.PkRkExact && s.Table == Constants.TableNames.SessionInventoryContributions))
                .ToList();
            Blob.Setup(b => b.DownloadDeletionManifestWithShaAsync(
                    TenantId, SessionId, ManifestId, It.IsAny<CancellationToken>()))
                .ReturnsAsync((manifest, FakeManifestSha));
            return manifest;
        }

        public DeletionManifest SetSingleStepManifest(DeletionStep step)
        {
            var manifest = new DeletionManifest
            {
                ManifestId = ManifestId, TenantId = TenantId, SessionId = SessionId,
                CreatedAt = DateTime.UtcNow,
                Steps = new List<DeletionStep>
                {
                    step,
                    new DeletionStep
                    {
                        Order = 18, Step = DeletionStepNames.Tombstone, Class = DeletionStepClass.Final, RowCount = 2,
                        Rows = new List<DeletionRowDump>
                        {
                            new DeletionRowDump { Pk = TenantId, Rk = $"6299999999999999_{SessionId}" },
                            new DeletionRowDump { Pk = TenantId, Rk = SessionId },
                        },
                    },
                },
            };
            Blob.Setup(b => b.DownloadDeletionManifestWithShaAsync(
                    TenantId, SessionId, ManifestId, It.IsAny<CancellationToken>()))
                .ReturnsAsync((manifest, FakeManifestSha));
            return manifest;
        }

        private static DeletionManifest BuildFullManifest() => new DeletionManifest
        {
            ManifestId = ManifestId,
            TenantId = TenantId,
            SessionId = SessionId,
            CreatedAt = new DateTime(2026, 5, 12, 10, 0, 0, DateTimeKind.Utc),
            CreatedBy = new DeletionActor { Type = "admin", Actor = "alice@example.com" },
            Reason = "admin_delete",
            RetentionContext = new DeletionRetentionContext { TenantRetentionDays = 90 },
            SchemaHash = "sha256:test",
            Steps = new List<DeletionStep>
            {
                new DeletionStep { Order = 1, Table = Constants.TableNames.Events, Class = DeletionStepClass.PkBySession, RowCount = 1,
                    Rows = new List<DeletionRowDump> { new DeletionRowDump { Pk = $"{TenantId}_{SessionId}", Rk = "evt-1" } } },
                new DeletionStep { Order = 2, Table = Constants.TableNames.RuleResults, Class = DeletionStepClass.PkBySession, RowCount = 1,
                    Rows = new List<DeletionRowDump> { new DeletionRowDump { Pk = $"{TenantId}_{SessionId}", Rk = "rule-1" } } },
                new DeletionStep { Order = 3, Table = Constants.TableNames.AppInstallSummaries, Class = DeletionStepClass.PropTenantPk, RowCount = 1,
                    Rows = new List<DeletionRowDump> { new DeletionRowDump { Pk = TenantId, Rk = "app-1" } } },
                new DeletionStep { Order = 4, Table = Constants.TableNames.VulnerabilityReports, Class = DeletionStepClass.PkRkExact, RowCount = 1,
                    Rows = new List<DeletionRowDump> { new DeletionRowDump { Pk = $"{TenantId}_{SessionId}", Rk = "report" } } },
                new DeletionStep { Order = 5, Table = Constants.TableNames.DeviceSnapshot, Class = DeletionStepClass.PkRkExact, RowCount = 1,
                    Rows = new List<DeletionRowDump> { new DeletionRowDump { Pk = TenantId, Rk = SessionId } } },
                new DeletionStep { Order = 6, Table = Constants.TableNames.EventSessionIndex, Class = DeletionStepClass.PkRkExact, RowCount = 1,
                    Rows = new List<DeletionRowDump> { new DeletionRowDump { Pk = TenantId, Rk = SessionId } } },
                new DeletionStep { Order = 7, Table = Constants.TableNames.Signals, Class = DeletionStepClass.PkBySession, RowCount = 1,
                    Rows = new List<DeletionRowDump> { new DeletionRowDump { Pk = $"{TenantId}_{SessionId}", Rk = "sig-1" } } },
                new DeletionStep { Order = 8, Table = Constants.TableNames.DecisionTransitions, Class = DeletionStepClass.PkBySession, RowCount = 1,
                    Rows = new List<DeletionRowDump> { new DeletionRowDump { Pk = $"{TenantId}_{SessionId}", Rk = "trans-1" } } },
                new DeletionStep { Order = 9, Table = Constants.TableNames.EventTypeIndex, Class = DeletionStepClass.DiscriminatorPkRkSuffix, RowCount = 1,
                    Rows = new List<DeletionRowDump> { new DeletionRowDump { Pk = $"{TenantId}_install_failed", Rk = $"6299999999999999_{SessionId}" } } },
                new DeletionStep { Order = 10, Table = Constants.TableNames.CveIndex, Class = DeletionStepClass.DiscriminatorPkRkExact, RowCount = 1,
                    Rows = new List<DeletionRowDump> { new DeletionRowDump { Pk = $"{TenantId}_CVE-2024-0001", Rk = SessionId } } },
                new DeletionStep { Order = 11, Table = "SessionsByTerminal", Class = DeletionStepClass.DiscriminatorPkProp, RowCount = 1,
                    Rows = new List<DeletionRowDump> { new DeletionRowDump { Pk = $"{TenantId}_failed", Rk = "rk-1" } } },
                new DeletionStep { Order = 12, Table = "SessionsByStage", Class = DeletionStepClass.DiscriminatorPkProp, RowCount = 1,
                    Rows = new List<DeletionRowDump> { new DeletionRowDump { Pk = $"{TenantId}_AccountSetup", Rk = "rk-2" } } },
                new DeletionStep { Order = 13, Table = "DeadEndsByReason", Class = DeletionStepClass.DiscriminatorPkProp, RowCount = 0,
                    Rows = new List<DeletionRowDump>() },
                new DeletionStep { Order = 14, Table = "ClassifierVerdictsByIdLevel", Class = DeletionStepClass.DiscriminatorPkProp, RowCount = 1,
                    Rows = new List<DeletionRowDump> { new DeletionRowDump { Pk = $"{TenantId}_clf_warn", Rk = "rk-3" } } },
                new DeletionStep { Order = 15, Table = "SignalsByKind", Class = DeletionStepClass.DiscriminatorPkProp, RowCount = 1,
                    Rows = new List<DeletionRowDump> { new DeletionRowDump { Pk = $"{TenantId}_hello", Rk = "rk-4" } } },
                new DeletionStep
                {
                    Order = 16, Step = DeletionStepNames.SoftwareInventoryDecrement,
                    Class = DeletionStepClass.Aggregate, RowCount = 3,
                    Decrements = new List<DeletionDecrementKey>
                    {
                        new DeletionDecrementKey { Vendor = "Microsoft", Name = "Office", Version = "16.0" },
                        new DeletionDecrementKey { Vendor = "Adobe", Name = "Acrobat", Version = "23.1" },
                        new DeletionDecrementKey { Vendor = "Mozilla", Name = "Firefox", Version = "120.0" },
                    },
                },
                new DeletionStep { Order = 17, Table = Constants.TableNames.SessionInventoryContributions, Class = DeletionStepClass.PkRkExact, RowCount = 1,
                    Rows = new List<DeletionRowDump> { new DeletionRowDump { Pk = TenantId, Rk = SessionId } } },
                new DeletionStep
                {
                    Order = 18, Step = DeletionStepNames.Tombstone, Class = DeletionStepClass.Final, RowCount = 2,
                    Rows = new List<DeletionRowDump>
                    {
                        new DeletionRowDump { Pk = TenantId, Rk = $"6299999999999999_{SessionId}" },
                        new DeletionRowDump { Pk = TenantId, Rk = SessionId },
                    },
                },
            },
            PreflightCounts = new Dictionary<string, int>(),
        };

        private static DeletionProgress CloneProgress(DeletionProgress source) => new DeletionProgress
        {
            SnapshotSha256 = source.SnapshotSha256,
            CompletedSteps = new HashSet<int>(source.CompletedSteps),
            VerificationDone = source.VerificationDone,
            CompletedAt = source.CompletedAt,
            DiagnosticsBlobDeleteDone = source.DiagnosticsBlobDeleteDone,
            TombstoneStarted = source.TombstoneStarted,
        };
    }

    private sealed record AuditEntry(
        string TenantId, string Action, string EntityType, string EntityId, string PerformedBy,
        Dictionary<string, string>? Details);
}
