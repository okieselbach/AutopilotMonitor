using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Data.Tables;
using Azure.Storage.Queues.Models;
using AutopilotMonitor.Functions.Functions.Maintenance;
using AutopilotMonitor.Functions.Functions.Queue;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Deletion;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// End-to-end behavioural tests for <see cref="SessionDeletionMaintenanceFunction"/> (Plan §5 PR6).
/// Cover the four work-blocks (TTL sweep / Preparing-GC / Queued-detection / retention fanout),
/// the kill-switch fanout-skip path, the two watchdog OpsEvents, and the exception path.
/// </summary>
public class SessionDeletionMaintenanceFunctionTests
{
    private const string TenantA   = "11111111-1111-1111-1111-111111111111";
    private const string TenantB   = "22222222-2222-2222-2222-222222222222";
    private const string SessionA1 = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string SessionA2 = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
    private const string SessionB1 = "cccccccc-cccc-cccc-cccc-cccccccccccc";
    private const string Manifest1 = "01J0_MANIFEST_PREPARING_1";
    private const string Manifest2 = "01J0_MANIFEST_QUEUED_1";

    // ────────────────────────────────────────────────────────────────────────── Work-block dispatch ─

    [Fact]
    public async Task RunCore_executes_all_four_work_blocks_when_kill_switch_off()
    {
        var harness = new Harness();
        harness.SetKillSwitch(false);
        harness.SeedTtlBlobs(("t", "s", "m", DateTime.UtcNow.AddDays(-31)));
        harness.SeedSessionsByState(SessionDeletionState.Preparing); // no rows aged out in this scenario
        harness.SeedSessionsByState(SessionDeletionState.Queued);

        await harness.Sut.RunCoreAsync("Test", CancellationToken.None);

        harness.BlobMock.Verify(b => b.DeleteDeletionManifestPairAsync("t", "s", "m", It.IsAny<CancellationToken>()), Times.Once);
        harness.Fanout.Verify(f => f.RunAsync(It.IsAny<SessionRetentionFanoutService.FanoutResult>(), It.IsAny<SessionRetentionFanoutService.FanoutWindow>(), It.IsAny<CancellationToken>()), Times.Once);
        // PR6 follow-up F3: lifecycle status now lives on OpsEvents, not AuditLogs (the latter
        // would silently fail because PartitionKey requires a non-null tenantId).
        Assert.Contains(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceCompleted");
    }

    [Fact]
    public async Task RunCore_skips_fanout_when_kill_switch_active_but_runs_all_three_gcs()
    {
        var harness = new Harness();
        harness.SetKillSwitch(true);
        harness.SeedTtlBlobs(("t", "s", "m", DateTime.UtcNow.AddDays(-31)));

        await harness.Sut.RunCoreAsync("Test", CancellationToken.None);

        // GCs still ran — TTL sweep emitted the DeleteDeletionManifestPairAsync call.
        harness.BlobMock.Verify(b => b.DeleteDeletionManifestPairAsync("t", "s", "m", It.IsAny<CancellationToken>()), Times.Once);
        // Fanout was skipped.
        harness.Fanout.Verify(f => f.RunAsync(It.IsAny<SessionRetentionFanoutService.FanoutResult>(), It.IsAny<SessionRetentionFanoutService.FanoutWindow>(), It.IsAny<CancellationToken>()), Times.Never);
        // PR6 follow-up F3: fanout-skip + completion now both live on OpsEvents.
        Assert.Contains(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceFanoutSkipped");
        Assert.Contains(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceCompleted");
    }

    // ────────────────────────────────────────────────────────────────────────── Watchdog OpsEvents ─

    [Fact]
    public async Task RunCore_emits_LongRunning_when_body_runs_past_warning_threshold()
    {
        // Deterministic (no wall-clock race): the fanout body blocks until the WARN watchdog has
        // actually recorded its OpsEvent, then returns. Severe sits minutes out, so it can never
        // fire in the moment between warn firing and the body completing (which cancels it).
        var harness = new Harness(watchdogWarn: TimeSpan.FromMilliseconds(20), watchdogSevere: TimeSpan.FromMinutes(10));
        harness.SetKillSwitch(false);
        harness.Fanout.Setup(f => f.RunAsync(It.IsAny<SessionRetentionFanoutService.FanoutResult>(), It.IsAny<SessionRetentionFanoutService.FanoutWindow>(), It.IsAny<CancellationToken>()))
            .Returns(async (SessionRetentionFanoutService.FanoutResult r, SessionRetentionFanoutService.FanoutWindow _, CancellationToken ct) =>
            {
                r.TenantsProcessed = 1;
                await harness.WaitForEventAsync("SessionDeletionMaintenanceLongRunning");
            });

        await harness.Sut.RunCoreAsync("Test", CancellationToken.None);

        Assert.Contains(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceLongRunning");
        Assert.DoesNotContain(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceLongRunningSevere");
    }

    [Fact]
    public async Task RunCore_watchdog_reports_live_fanout_progress()
    {
        // Regression for the "tenants=0, enqueued=0" watchdog bug: the counters used to be
        // assigned only AFTER the fanout returned, so every LongRunning warning showed zeros.
        // The fanout now mutates the caller-supplied result incrementally; the watchdog snapshot
        // must reflect that progress mid-run.
        // Deterministic: counters are set at fanout entry, then the body blocks until the WARN
        // watchdog fires and snapshots them. Severe sits minutes out and never fires — no
        // body-sleep-vs-threshold race.
        var harness = new Harness(watchdogWarn: TimeSpan.FromMilliseconds(50), watchdogSevere: TimeSpan.FromMinutes(10));
        harness.SetKillSwitch(false);
        harness.Fanout.Setup(f => f.RunAsync(It.IsAny<SessionRetentionFanoutService.FanoutResult>(), It.IsAny<SessionRetentionFanoutService.FanoutWindow>(), It.IsAny<CancellationToken>()))
            .Returns(async (SessionRetentionFanoutService.FanoutResult r, SessionRetentionFanoutService.FanoutWindow _, CancellationToken ct) =>
            {
                r.TenantsProcessed = 3;
                r.SessionsEnqueued = 7;
                await harness.WaitForEventAsync("SessionDeletionMaintenanceLongRunning");
            });

        await harness.Sut.RunCoreAsync("Test", CancellationToken.None);

        var warning = Assert.Single(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceLongRunning");
        Assert.Contains("tenants=3", warning.Message);
        Assert.Contains("enqueued=7", warning.Message);
    }

    [Fact]
    public async Task RunCore_emits_LongRunningSevere_when_body_runs_past_severe_threshold()
    {
        // Deterministic: the body blocks until BOTH watchdogs have recorded their OpsEvents. The two
        // delays are independent timers, so under load the severe one can complete first; the cancel
        // in the finally would then drop a warn delay whose callback had not run yet.
        var harness = new Harness(watchdogWarn: TimeSpan.FromMilliseconds(20), watchdogSevere: TimeSpan.FromMilliseconds(60));
        harness.SetKillSwitch(false);
        harness.Fanout.Setup(f => f.RunAsync(It.IsAny<SessionRetentionFanoutService.FanoutResult>(), It.IsAny<SessionRetentionFanoutService.FanoutWindow>(), It.IsAny<CancellationToken>()))
            .Returns(async (SessionRetentionFanoutService.FanoutResult _, SessionRetentionFanoutService.FanoutWindow _, CancellationToken ct) =>
            {
                await harness.WaitForEventAsync("SessionDeletionMaintenanceLongRunning");
                await harness.WaitForEventAsync("SessionDeletionMaintenanceLongRunningSevere");
            });

        await harness.Sut.RunCoreAsync("Test", CancellationToken.None);

        // Both watchdogs fired while the body was still running.
        Assert.Contains(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceLongRunning");
        Assert.Contains(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceLongRunningSevere");
    }

    [Fact]
    public async Task RunCore_prunes_expired_tombstone_markers()
    {
        // Codex F3: maintenance physically removes tombstone-marker rows past their ExpiresAt.
        // The guard's in-flight expiry filter treats expired markers as absent, but without
        // physical pruning the SessionTombstones table would grow unbounded as cascades execute.
        var harness = new Harness();
        harness.SeedExpiredTombstones(
            ("tenant-a", "session-x", "MANIFEST-1"),
            ("tenant-a", "session-y", "MANIFEST-2"),
            ("tenant-b", "session-z", "MANIFEST-3"));

        await harness.Sut.RunCoreAsync("Test", CancellationToken.None);

        harness.StorageMock.Verify(s => s.DeleteSessionTombstoneAsync("tenant-a", "session-x", It.IsAny<CancellationToken>()), Times.Once);
        harness.StorageMock.Verify(s => s.DeleteSessionTombstoneAsync("tenant-a", "session-y", It.IsAny<CancellationToken>()), Times.Once);
        harness.StorageMock.Verify(s => s.DeleteSessionTombstoneAsync("tenant-b", "session-z", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RunCore_prunes_tombstones_even_when_kill_switch_active()
    {
        // Tombstone markers are short-lived race-shields, not policy-bound deletion artefacts;
        // the kill-switch (which pauses cascade enqueues + fanout) must NOT halt pruning, else
        // a long-running kill-switch toggle would leak markers indefinitely.
        var harness = new Harness();
        harness.SetKillSwitch(true);
        harness.SeedExpiredTombstones(("tenant-a", "session-x", "M1"));

        await harness.Sut.RunCoreAsync("Test", CancellationToken.None);

        harness.StorageMock.Verify(s => s.DeleteSessionTombstoneAsync("tenant-a", "session-x", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RunCore_emits_no_watchdog_OpsEvents_when_body_completes_before_threshold()
    {
        var harness = new Harness(watchdogWarn: TimeSpan.FromSeconds(5), watchdogSevere: TimeSpan.FromSeconds(10));
        harness.SetKillSwitch(false);

        await harness.Sut.RunCoreAsync("Test", CancellationToken.None);

        Assert.DoesNotContain(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceLongRunning");
        Assert.DoesNotContain(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceLongRunningSevere");
    }

    // ────────────────────────────────────────────────────────────────────────── Run budget + lease + lifecycle ─

    [Fact]
    public async Task RunCore_emits_BudgetExceeded_and_flags_Completed_when_fanout_hits_the_budget()
    {
        var harness = new Harness();
        harness.SetKillSwitch(false);
        harness.Fanout.Setup(f => f.RunAsync(It.IsAny<SessionRetentionFanoutService.FanoutResult>(), It.IsAny<SessionRetentionFanoutService.FanoutWindow>(), It.IsAny<CancellationToken>()))
            .Returns((SessionRetentionFanoutService.FanoutResult r, SessionRetentionFanoutService.FanoutWindow _, CancellationToken _) =>
            {
                r.TenantsProcessed = 12;
                r.SessionsEnqueued = 40;
                r.AbortedByBudget = true;
                return Task.CompletedTask;
            });

        await harness.Sut.RunCoreAsync("Test", CancellationToken.None);

        var budget = Assert.Single(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceBudgetExceeded");
        Assert.Contains("tenants=12", budget.Message);
        var completed = Assert.Single(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceCompleted");
        Assert.Contains("abortedByBudget=True", completed.Message);
    }

    [Fact]
    public async Task RunCore_emits_SkippedLocked_and_skips_everything_when_lease_is_held()
    {
        var harness = new Harness();
        harness.LockStore.Setup(l => l.AcquireLeaseAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AutopilotMonitor.Functions.Services.Backup.LeaseHeldException("held", new Exception("409")));

        await harness.Sut.RunCoreAsync("Test", CancellationToken.None);

        Assert.Contains(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceSkippedLocked");
        Assert.DoesNotContain(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceStarted");
        Assert.DoesNotContain(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceCompleted");
        harness.Fanout.Verify(f => f.RunAsync(It.IsAny<SessionRetentionFanoutService.FanoutResult>(), It.IsAny<SessionRetentionFanoutService.FanoutWindow>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunCore_emits_Started_event_with_triggeredBy()
    {
        var harness = new Harness();
        harness.SetKillSwitch(false);

        await harness.Sut.RunCoreAsync("admin@contoso.com", CancellationToken.None);

        var started = Assert.Single(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceStarted");
        Assert.Contains("admin@contoso.com", started.Message);
    }

    // ────────────────────────────────────────────────────────────────────────── Parts of a run ─

    [Fact]
    public async Task RunCore_sends_the_tenants_it_leaves_as_the_next_part()
    {
        var harness = new Harness();
        harness.FanoutLeaves(TenantB);

        await harness.Sut.RunCoreAsync("Timer", CancellationToken.None);

        var (next, visibleAfter, eventsBefore) = Assert.Single(harness.Sent);
        Assert.Equal(("Timer", TenantB, 2), (next.TriggeredBy, next.ResumeFromTenantId, next.Part));
        // The next part would skip itself on meeting the lease this one still holds.
        Assert.True(visibleAfter > AutopilotMonitor.Functions.Services.Backup.BlobBackupStore.MaintenanceLeaseDuration);
        // Sent before the run reports its end, so that a hand-over that fails is a failed run.
        Assert.DoesNotContain("SessionDeletionMaintenanceCompleted", eventsBefore);
        var completed = Assert.Single(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceCompleted");
        Assert.Contains($"\"continuesAtTenantId\":\"{TenantB}\"", completed.Details);
        Assert.Contains("\"part\":1", completed.Details);
        // A hand-over is the normal course of a long run, not a warning.
        Assert.All(harness.OpsEvents, e => Assert.Equal("Info", e.Severity));
    }

    [Fact]
    public async Task RunCore_sends_nothing_when_every_tenant_had_its_turn()
    {
        var harness = new Harness();

        await harness.Sut.RunCoreAsync("Timer", CancellationToken.None);

        Assert.Empty(harness.Sent);
        var completed = Assert.Single(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceCompleted");
        Assert.Contains("\"continuesAtTenantId\":null", completed.Details);
    }

    [Fact]
    public async Task RunCore_does_only_the_fanout_in_a_following_part()
    {
        var harness = new Harness();
        harness.SeedTtlBlobs(("t", "s", "m", DateTime.UtcNow.AddDays(-31)));
        harness.SeedSessionsByState(SessionDeletionState.Preparing, (TenantA, SessionA1, Manifest1, DateTime.UtcNow.AddHours(-2)));
        // Queued by the part before, not reached by the worker yet.
        harness.SeedSessionsByState(SessionDeletionState.Queued, (TenantA, SessionA2, Manifest2, DateTime.UtcNow.AddMinutes(-31)));
        harness.SeedExpiredTombstones((TenantA, SessionA1, Manifest1));
        var before = DateTime.UtcNow;

        await harness.Sut.RunCoreAsync(
            new SessionDeletionMaintenanceTriggerEnvelope { TriggeredBy = "Timer", ResumeFromTenantId = TenantB, Part = 2 }, CancellationToken.None);

        var window = Assert.Single(harness.Windows);
        Assert.Equal(TenantB, window.ResumeFromTenantId);
        Assert.InRange(window.HandOverAtUtc, before.AddMinutes(20), DateTime.UtcNow.AddMinutes(20));
        Assert.InRange(window.DeadlineUtc, before.AddMinutes(50), DateTime.UtcNow.AddMinutes(50));
        harness.BlobMock.Verify(b => b.DeleteDeletionManifestPairAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        harness.StorageMock.Verify(s => s.RevertStalePreparingToNoneAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        harness.StorageMock.Verify(s => s.DeleteSessionTombstoneAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.DoesNotContain(harness.OpsEvents, e => e.EventName == "SessionDeletionStrandedQueued");
        var started = Assert.Single(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceStarted");
        Assert.Contains("\"part\":2", started.Details);
    }

    [Fact]
    public async Task RunCore_hands_over_and_warns_when_the_budget_cuts_a_tenant_off()
    {
        var harness = new Harness();
        harness.FanoutLeaves(TenantB, abortedByBudget: true);

        await harness.Sut.RunCoreAsync("Timer", CancellationToken.None);

        Assert.Single(harness.Sent);
        Assert.Equal("Warning", Assert.Single(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceBudgetExceeded").Severity);
    }

    [Fact]
    public async Task RunCore_fails_when_the_next_part_cannot_be_sent()
    {
        var harness = new Harness();
        harness.FanoutLeaves(TenantB);
        harness.Producer.Setup(p => p.EnqueueAsync(It.IsAny<SessionDeletionMaintenanceTriggerEnvelope>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RequestFailedException(503, "busy"));

        await Assert.ThrowsAsync<RequestFailedException>(() => harness.Sut.RunCoreAsync("Timer", CancellationToken.None));

        Assert.Contains(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceFailed");
        Assert.DoesNotContain(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceCompleted");
    }

    // ────────────────────────────────────────────────────────────────────────── Queue function ─

    private static async Task DeliverAsync(Harness harness, string body) =>
        await new SessionDeletionMaintenanceQueueFunction(harness.Sut, NullLogger<SessionDeletionMaintenanceQueueFunction>.Instance)
            .Run(QueuesModelFactory.QueueMessage("msg", "pop", new BinaryData(body), dequeueCount: 1), CancellationToken.None);

    [Fact]
    public async Task Queue_function_runs_a_message_of_the_build_before_as_a_whole_run()
    {
        var harness = new Harness();
        harness.SeedTtlBlobs(("t", "s", "m", DateTime.UtcNow.AddDays(-31)));

        await DeliverAsync(harness, "{\"TriggeredBy\":\"admin@contoso.com\"}");

        Assert.Null(Assert.Single(harness.Windows).ResumeFromTenantId);
        harness.BlobMock.Verify(b => b.DeleteDeletionManifestPairAsync("t", "s", "m", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Queue_function_runs_the_part_the_run_before_it_sent()
    {
        var first = new Harness();
        first.FanoutLeaves(TenantB);
        await first.Sut.RunCoreAsync("Timer", CancellationToken.None);
        var second = new Harness();

        await DeliverAsync(second, JsonConvert.SerializeObject(Assert.Single(first.Sent).Envelope));

        Assert.Equal(TenantB, Assert.Single(second.Windows).ResumeFromTenantId);
        Assert.Contains("\"part\":2", Assert.Single(second.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceStarted").Details);
    }

    [Fact]
    public async Task Queue_function_throws_a_failure_so_that_the_host_delivers_the_part_again()
    {
        var harness = new Harness();
        harness.Fanout.Setup(f => f.RunAsync(It.IsAny<SessionRetentionFanoutService.FanoutResult>(), It.IsAny<SessionRetentionFanoutService.FanoutWindow>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("fanout exploded"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => DeliverAsync(harness, "{\"TriggeredBy\":\"Timer\"}"));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"ResumeFromTenantId\":\"22222222-2222-2222-2222-222222222222\"}")]
    public async Task Queue_function_drops_a_message_it_cannot_read(string body)
    {
        var harness = new Harness();

        await DeliverAsync(harness, body);

        Assert.Empty(harness.OpsEvents);
    }

    // ────────────────────────────────────────────────────────────────────────── Exception path ─

    [Fact]
    public async Task RunCore_emits_Failed_OpsEvent_and_rethrows_on_exception()
    {
        var harness = new Harness();
        harness.SetKillSwitch(false);
        // Make the fanout throw.
        harness.Fanout.Setup(f => f.RunAsync(It.IsAny<SessionRetentionFanoutService.FanoutResult>(), It.IsAny<SessionRetentionFanoutService.FanoutWindow>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("fanout exploded"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Sut.RunCoreAsync("Test", CancellationToken.None));
        Assert.Equal("fanout exploded", ex.Message);

        // PR6 follow-up F3: the SessionDeletionMaintenanceFailed OpsEvent IS the audit. The prior
        // parallel LogAuditEntryAsync(null!) call was a silent no-op and has been removed.
        Assert.Contains(harness.OpsEvents, e => e.EventName == "SessionDeletionMaintenanceFailed");
    }

    // ────────────────────────────────────────────────────────────────────────── Stranded-Queued detection ─

    [Fact]
    public async Task RunCore_emits_StrandedQueued_OpsEvent_per_stuck_row()
    {
        var harness = new Harness();
        harness.SetKillSwitch(false);
        var stuckSince = DateTime.UtcNow.AddHours(-2);
        harness.SeedSessionsByState(SessionDeletionState.Queued,
            (TenantA, SessionA1, Manifest2, stuckSince),
            (TenantB, SessionB1, Manifest2, stuckSince));

        await harness.Sut.RunCoreAsync("Test", CancellationToken.None);

        var stranded = harness.OpsEvents.Where(e => e.EventName == "SessionDeletionStrandedQueued").ToList();
        Assert.Equal(2, stranded.Count);
    }

    [Fact]
    public async Task RunCore_does_not_emit_StrandedQueued_for_rows_younger_than_threshold()
    {
        var harness = new Harness();
        harness.SetKillSwitch(false);
        var freshly = DateTime.UtcNow.AddMinutes(-5); // well under 30min
        harness.SeedSessionsByState(SessionDeletionState.Queued, (TenantA, SessionA1, Manifest2, freshly));

        await harness.Sut.RunCoreAsync("Test", CancellationToken.None);

        Assert.DoesNotContain(harness.OpsEvents, e => e.EventName == "SessionDeletionStrandedQueued");
    }

    // ────────────────────────────────────────────────────────────────────────── Preparing-GC ─

    [Fact]
    public async Task RunCore_reverts_stale_Preparing_only_when_no_progress_blob()
    {
        var harness = new Harness();
        harness.SetKillSwitch(false);
        var staleTime = DateTime.UtcNow.AddHours(-2);

        // Two stale Preparing rows: one without a progress blob (should revert), one with (skip).
        harness.SeedSessionsByState(SessionDeletionState.Preparing,
            (TenantA, SessionA1, Manifest1, staleTime),         // no progress → revert
            (TenantA, SessionA2, Manifest1 + "X", staleTime));  // has progress → skip
        harness.BlobMock
            .Setup(b => b.DeletionProgressBlobExistsAsync(TenantA, SessionA1, Manifest1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        harness.BlobMock
            .Setup(b => b.DeletionProgressBlobExistsAsync(TenantA, SessionA2, Manifest1 + "X", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        harness.StorageMock
            .Setup(s => s.RevertStalePreparingToNoneAsync(TenantA, SessionA1, Manifest1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        await harness.Sut.RunCoreAsync("Test", CancellationToken.None);

        harness.StorageMock.Verify(s => s.RevertStalePreparingToNoneAsync(TenantA, SessionA1, Manifest1, It.IsAny<CancellationToken>()), Times.Once);
        harness.StorageMock.Verify(s => s.RevertStalePreparingToNoneAsync(TenantA, SessionA2, Manifest1 + "X", It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains(harness.AuditCalls, a => a.Action == "deletion_state_recovered_from_preparing" && a.EntityId == SessionA1);
    }

    [Fact]
    public async Task RunCore_does_not_revert_recently_updated_Preparing_rows()
    {
        var harness = new Harness();
        harness.SetKillSwitch(false);
        // Row was updated 5 minutes ago — well under the 1h threshold; producer might still be working.
        var recent = DateTime.UtcNow.AddMinutes(-5);
        harness.SeedSessionsByState(SessionDeletionState.Preparing, (TenantA, SessionA1, Manifest1, recent));

        await harness.Sut.RunCoreAsync("Test", CancellationToken.None);

        harness.StorageMock.Verify(s => s.RevertStalePreparingToNoneAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ============================================================ Harness ====

    private sealed class Harness
    {
        public Mock<TableStorageService> StorageMock { get; }
        public Mock<MaintenanceBlobStub> BlobMock { get; }
        public Mock<AdminConfigurationService> AdminConfig { get; }
        public Mock<SessionRetentionFanoutService> Fanout { get; }
        public Mock<SessionDeletionMaintenanceLockStore> LockStore { get; }
        public Mock<ISessionDeletionMaintenanceTriggerProducer> Producer { get; } = new();
        public List<SessionRetentionFanoutService.FanoutWindow> Windows { get; } = new();

        /// <summary>The parts the run handed over, each with its delay and the events recorded until then.</summary>
        public List<(SessionDeletionMaintenanceTriggerEnvelope Envelope, TimeSpan? VisibleAfter, List<string> EventsBefore)> Sent { get; } = new();
        public List<CapturedOpsEvent> OpsEvents { get; } = new();
        public List<AuditEntry> AuditCalls { get; } = new();
        public SessionDeletionMaintenanceFunction Sut { get; }

        private readonly Dictionary<string, List<TableEntity>> _sessionsByState = new(StringComparer.Ordinal);
        private readonly List<DeletionManifestBlobSummary> _ttlBlobs = new();

        // Watchdog OpsEvents are recorded from concurrent watchdog tasks; _opsSync serializes the
        // OpsEvents append + waiter signalling, and _eventWaiters lets a test's fanout body block
        // until a specific watchdog OpsEvent has actually fired (see WaitForEventAsync).
        private readonly object _opsSync = new();
        private readonly Dictionary<string, TaskCompletionSource> _eventWaiters = new(StringComparer.Ordinal);

        public Harness(TimeSpan? watchdogWarn = null, TimeSpan? watchdogSevere = null)
        {
            StorageMock = new Mock<TableStorageService>(Mock.Of<TableServiceClient>(), NullLogger<TableStorageService>.Instance);
            StorageMock.Setup(s => s.GetSessionsByDeletionStateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((string state, CancellationToken _) => EnumerateAsync(_sessionsByState.TryGetValue(state, out var rows) ? rows : new List<TableEntity>()));
            StorageMock.Setup(s => s.RevertStalePreparingToNoneAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            // Codex F3: tombstone-marker pruning runs every maintenance tick; default to an empty
            // stream so unrelated tests don't need to populate it.
            StorageMock.Setup(s => s.EnumerateExpiredSessionTombstonesAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .Returns((DateTime _, CancellationToken _) => EnumerateAsync(new List<TableEntity>()));
            StorageMock.Setup(s => s.DeleteSessionTombstoneAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);

            BlobMock = new Mock<MaintenanceBlobStub>();
            BlobMock.CallBase = true;
            BlobMock.Setup(b => b.EnumerateOldDeletionManifestsAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .Returns((DateTime _, CancellationToken _) => EnumerateAsync(_ttlBlobs));
            BlobMock.Setup(b => b.DeleteDeletionManifestPairAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            BlobMock.Setup(b => b.DeletionProgressBlobExistsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);

            var memCache = new MemoryCache(new MemoryCacheOptions());
            AdminConfig = new Mock<AdminConfigurationService>(Mock.Of<IConfigRepository>(), NullLogger<AdminConfigurationService>.Instance, memCache);
            AdminConfig.Setup(a => a.IsSessionDeletionKillSwitchActiveAsync()).ReturnsAsync(false);

            var opsRepo = new Mock<IOpsEventRepository>();
            opsRepo.Setup(r => r.SaveOpsEventAsync(It.IsAny<OpsEventEntry>()))
                .Returns<OpsEventEntry>(e =>
                {
                    lock (_opsSync)
                    {
                        OpsEvents.Add(new CapturedOpsEvent(e.EventType, e.Severity, e.Message, e.Details ?? string.Empty));
                        if (_eventWaiters.TryGetValue(e.EventType, out var waiter))
                            waiter.TrySetResult();
                    }
                    return Task.CompletedTask;
                });
            var alertDispatch = TestNotifications.InertOpsAlertDispatch(AdminConfig.Object);
            var opsService = new OpsEventService(opsRepo.Object, NullLogger<OpsEventService>.Instance, alertDispatch);

            var maintRepo = new Mock<IMaintenanceRepository>();
            maintRepo.Setup(m => m.LogAuditEntryAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>?>()))
                .Returns<string, string, string, string, string, Dictionary<string, string>?>(
                    (tenantId, action, entityType, entityId, performedBy, details) =>
                    {
                        AuditCalls.Add(new AuditEntry(tenantId, action, entityType, entityId, performedBy, details));
                        return Task.FromResult(true);
                    });

            Fanout = new Mock<SessionRetentionFanoutService>(
                maintRepo.Object,
                Mock.Of<IMetricsRepository>(),
                Mock.Of<IPeerBenchmarkRepository>(),
                new Mock<TenantConfigurationService>(Mock.Of<IConfigRepository>(), NullLogger<TenantConfigurationService>.Instance, memCache).Object,
                Mock.Of<ISessionDeletionEnqueuer>(),
                AdminConfig.Object,
                NullLogger<SessionRetentionFanoutService>.Instance);
            Fanout.Setup(f => f.RunAsync(It.IsAny<SessionRetentionFanoutService.FanoutResult>(), It.IsAny<SessionRetentionFanoutService.FanoutWindow>(), It.IsAny<CancellationToken>()))
                .Callback((SessionRetentionFanoutService.FanoutResult _, SessionRetentionFanoutService.FanoutWindow window, CancellationToken _) => Windows.Add(window))
                .Returns(Task.CompletedTask);
            Producer.Setup(p => p.EnqueueAsync(It.IsAny<SessionDeletionMaintenanceTriggerEnvelope>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .Callback((SessionDeletionMaintenanceTriggerEnvelope envelope, TimeSpan? visibleAfter, CancellationToken _) =>
                    Sent.Add((envelope, visibleAfter, OpsEvents.Select(e => e.EventName).ToList())))
                .Returns(Task.CompletedTask);

            // Lease store: default acquire succeeds with a mocked lease client. The renewal loop
            // never ticks inside these millisecond-scale tests; DisposeAsync's release failure on
            // the bare mock is swallowed by the holder's try/catch.
            LockStore = new Mock<SessionDeletionMaintenanceLockStore>(
                BlobMock.Object, NullLogger<SessionDeletionMaintenanceLockStore>.Instance);
            LockStore.Setup(l => l.AcquireLeaseAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Mock<Azure.Storage.Blobs.Specialized.BlobLeaseClient>().Object);

            Sut = new SessionDeletionMaintenanceFunction(
                StorageMock.Object, BlobMock.Object, AdminConfig.Object, opsService, maintRepo.Object, Fanout.Object,
                LockStore.Object,
                Producer.Object,
                NullLogger<SessionDeletionMaintenanceFunction>.Instance,
                watchdogWarning: watchdogWarn ?? TimeSpan.FromSeconds(30),
                watchdogSevere:  watchdogSevere ?? TimeSpan.FromMinutes(1),
                runBudget: TimeSpan.FromMinutes(50));
        }

        /// <summary>The fanout ends early and names <paramref name="tenantId"/> as the first tenant it did not start.</summary>
        public void FanoutLeaves(string tenantId, bool abortedByBudget = false) =>
            Fanout.Setup(f => f.RunAsync(It.IsAny<SessionRetentionFanoutService.FanoutResult>(), It.IsAny<SessionRetentionFanoutService.FanoutWindow>(), It.IsAny<CancellationToken>()))
                .Returns((SessionRetentionFanoutService.FanoutResult r, SessionRetentionFanoutService.FanoutWindow _, CancellationToken _) =>
                {
                    r.ContinueAtTenantId = tenantId;
                    r.AbortedByBudget = abortedByBudget;
                    return Task.CompletedTask;
                });

        public void SetKillSwitch(bool active) =>
            AdminConfig.Setup(a => a.IsSessionDeletionKillSwitchActiveAsync()).ReturnsAsync(active);

        /// <summary>
        /// Deterministic watchdog gate: returns a task that completes once an OpsEvent whose type is
        /// <paramref name="eventName"/> has been recorded. A test's fanout body awaits this instead of
        /// sleeping a fixed span, so the watchdog is guaranteed to have fired before the body returns —
        /// removing the wall-clock race (body sleep vs sub-second thresholds) that flaked under CI load.
        /// </summary>
        public Task WaitForEventAsync(string eventName)
        {
            lock (_opsSync)
            {
                if (OpsEvents.Any(e => e.EventName == eventName))
                    return Task.CompletedTask;
                if (!_eventWaiters.TryGetValue(eventName, out var waiter))
                {
                    waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _eventWaiters[eventName] = waiter;
                }
                return waiter.Task;
            }
        }

        public void SeedTtlBlobs(params (string TenantId, string SessionId, string ManifestId, DateTime LastModified)[] entries)
        {
            foreach (var e in entries)
                _ttlBlobs.Add(new DeletionManifestBlobSummary(e.TenantId, e.SessionId, e.ManifestId, e.LastModified));
        }

        public void SeedSessionsByState(string state, params (string TenantId, string SessionId, string ManifestId, DateTime Timestamp)[] entries)
        {
            if (!_sessionsByState.TryGetValue(state, out var list))
            {
                list = new List<TableEntity>();
                _sessionsByState[state] = list;
            }
            foreach (var e in entries)
            {
                var entity = new TableEntity(e.TenantId, e.SessionId)
                {
                    ["DeletionState"] = state,
                    ["PendingDeletionManifestId"] = e.ManifestId,
                };
                entity.Timestamp = new DateTimeOffset(DateTime.SpecifyKind(e.Timestamp, DateTimeKind.Utc));
                list.Add(entity);
            }
        }

        public void SeedExpiredTombstones(params (string TenantId, string SessionId, string ManifestId)[] entries)
        {
            var expired = entries.Select(e => new TableEntity(e.TenantId, e.SessionId)
            {
                [AutopilotMonitor.Shared.Models.Deletion.SessionTombstoneRecord.Columns.ManifestId] = e.ManifestId,
                [AutopilotMonitor.Shared.Models.Deletion.SessionTombstoneRecord.Columns.TombstonedAt] = DateTime.UtcNow.AddDays(-10),
                [AutopilotMonitor.Shared.Models.Deletion.SessionTombstoneRecord.Columns.ExpiresAt] = DateTime.UtcNow.AddDays(-3),
            }).ToList();

            StorageMock.Setup(s => s.EnumerateExpiredSessionTombstonesAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .Returns((DateTime _, CancellationToken _) => EnumerateAsync(expired));
        }

        private static async IAsyncEnumerable<T> EnumerateAsync<T>(IEnumerable<T> source)
        {
            foreach (var item in source) yield return item;
            await Task.CompletedTask;
        }
    }

    /// <summary>
    /// Subclass that exposes the BlobStorageService maintenance helpers as overrideable members on
    /// a no-arg ctor so Moq can intercept without spinning up a real BlobServiceClient.
    /// </summary>
    public class MaintenanceBlobStub : BlobStorageService
    {
        public MaintenanceBlobStub()
            : base(new Azure.Storage.Blobs.BlobServiceClient("UseDevelopmentStorage=true"), NullLogger<BlobStorageService>.Instance, false)
        {
        }
    }

    private sealed record CapturedOpsEvent(string EventType, string Severity, string Message, string Details)
    {
        // Convenience alias: the production code names the discriminator field "EventType" on
        // OpsEventEntry; the test code historically referred to it as EventName. Keep the alias so
        // assertions read naturally ("Assert.Contains(... e => e.EventName == ...)" ).
        public string EventName => EventType;
    }

    private sealed record AuditEntry(string TenantId, string Action, string EntityType, string EntityId, string PerformedBy, Dictionary<string, string>? Details);
}
