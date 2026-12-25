using Azure.Data.Tables;
using Azure.Storage.Blobs.Models;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Functions.Tests.Helpers;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models.Deletion;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// A session whose deletion snapshot cannot be produced: the failure is recorded, the session waits
/// before anything reads it again, and neither the other sessions of the tenant nor the other tenants
/// are held back. Retention fanout, producer, builder and the Sessions-row writes are the production
/// ones; tables and blobs are in memory.
/// </summary>
public class SessionDeletionRetryTests
{
    private const string FirstTenant = "11111111-1111-1111-1111-111111111111";
    private const string SecondTenant = "22222222-2222-2222-2222-222222222222";

    // Tables return rows by row key, so the broken session is the first one retention gets.
    private const string Broken = "00000000-0000-4000-8000-000000000001";
    private const string Healthy = "00000000-0000-4000-8000-000000000002";
    private const string OtherTenants = "00000000-0000-4000-8000-000000000003";

    [Fact]
    public async Task Retention_goes_on_after_a_failed_session_and_leaves_it_alone_on_the_next_run()
    {
        var rig = new Rig();

        var first = await rig.Flow.RunRetentionAsync();

        Assert.Equal((2, 1, 0), (first.SessionsEnqueued, first.SessionsFailed, first.TenantsFailed));
        Assert.Equal(new[] { Healthy, OtherTenants }, rig.Flow.Queued.Select(q => q.SessionId));
        Assert.Equal(1, rig.SignalReadsOf(FirstTenant, Broken));

        var second = await rig.Flow.RunRetentionAsync();

        Assert.Equal(1, rig.SignalReadsOf(FirstTenant, Broken));
        Assert.Equal((0, 0, 0), (second.SessionsEnqueued, second.SessionsFailed, second.TenantsFailed));
        Assert.Single(rig.Flow.OpsEvents);
    }

    [Fact]
    public async Task The_failure_is_on_the_row_and_in_the_ops_events()
    {
        var rig = new Rig();

        await rig.Flow.RunRetentionAsync();

        var row = rig.Sessions[FirstTenant, Broken];
        Assert.Equal(SessionDeletionState.None, row.GetString("DeletionState"));
        Assert.False(row.ContainsKey("PendingDeletionManifestId"));
        Assert.Equal(1, row.GetInt32(SessionDeletionBackoff.Columns.FailureCount));
        Assert.Equal("IOException: the snapshot cannot be stored", row.GetString(SessionDeletionBackoff.Columns.LastFailure));
        var reported = Assert.Single(rig.Flow.OpsEvents);
        Assert.Equal(OpsEventTypes.SessionDeletionSnapshotFailed, reported.EventType);
        Assert.Equal(FirstTenant, reported.TenantId);
        Assert.Contains(Broken, reported.Message);
        Assert.Contains("the snapshot cannot be stored", reported.Message);
    }

    [Fact]
    public async Task Once_the_wait_is_over_retention_tries_again_and_a_working_snapshot_deletes_the_session()
    {
        var rig = new Rig();
        await rig.Flow.RunRetentionAsync();
        rig.Blobs.BrokenSession = null;
        rig.Sessions.MergeFromOutside(new TableEntity(FirstTenant, Broken)
        {
            [SessionDeletionBackoff.Columns.LastFailedAt] = DateTime.UtcNow - SessionDeletionBackoff.Retention.First - TimeSpan.FromMinutes(1),
        });

        var result = await rig.Flow.RunRetentionAsync();

        Assert.Equal(1, result.SessionsEnqueued);
        Assert.Equal(Broken, rig.Flow.Queued.Last().SessionId);
        Assert.Equal(SessionDeletionState.Queued, rig.Sessions[FirstTenant, Broken].GetString("DeletionState"));
    }

    [Fact]
    public async Task A_repeated_delete_request_is_told_when_to_come_back_without_reading_the_session()
    {
        var rig = new Rig();
        await Assert.ThrowsAsync<IOException>(() => rig.Flow.RequestDeletionAsync(FirstTenant, Broken));

        var again = await rig.Flow.RequestDeletionAsync(FirstTenant, Broken);

        Assert.Equal(SessionDeletionEnqueueOutcome.BackingOff, again.Outcome);
        Assert.InRange(again.RetryAt!.Value - DateTime.UtcNow,
            SessionDeletionBackoff.Admin.First - TimeSpan.FromMinutes(1), SessionDeletionBackoff.Admin.First);
        Assert.Equal(1, rig.SignalReadsOf(FirstTenant, Broken));
    }

    [Fact]
    public async Task Releasing_the_lock_of_an_attempt_that_has_moved_on_records_nothing()
    {
        var rig = new Rig();
        rig.Sessions.MergeFromOutside(new TableEntity(FirstTenant, Broken)
        {
            ["DeletionState"] = SessionDeletionState.Queued, ["PendingDeletionManifestId"] = "MANIFEST-1",
        });

        Assert.Null(await rig.Storage.ReleaseFailedPreparingAsync(FirstTenant, Broken, "MANIFEST-1", "too late"));

        Assert.Equal(SessionDeletionState.Queued, rig.Sessions[FirstTenant, Broken].GetString("DeletionState"));
        Assert.False(rig.Sessions[FirstTenant, Broken].ContainsKey(SessionDeletionBackoff.Columns.FailureCount));
    }

    // ---------------------------------------------------------------- the wait itself

    [Theory]
    [InlineData(1, 24)]
    [InlineData(2, 48)]
    [InlineData(3, 96)]
    [InlineData(4, 168)]
    [InlineData(5, 168)]
    [InlineData(int.MaxValue, 168)]
    public void The_retention_wait_doubles_up_to_a_week(int failures, int expectedHours)
    {
        var failedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

        Assert.Equal(failedAt.AddHours(expectedHours), SessionDeletionBackoff.Retention.RetryAt(failures, failedAt));
    }

    [Fact]
    public void The_retention_wait_outlasts_the_time_to_the_next_run()
        => Assert.True(SessionDeletionBackoff.Retention.First > TimeSpan.FromHours(12));

    [Fact]
    public void A_session_without_a_failure_does_not_wait()
    {
        var row = new TableEntity(FirstTenant, Healthy);

        Assert.Null(SessionDeletionBackoff.Retention.RetryAt(row));
        Assert.False(SessionDeletionBackoff.Retention.IsWaiting(row, DateTime.UtcNow));
    }

    [Theory]
    [InlineData("maintenance", true)]
    [InlineData("admin", true)]
    [InlineData("system", false)]
    public void The_offboarding_of_a_tenant_never_waits(string actorType, bool waits)
        => Assert.Equal(waits, SessionDeletionBackoff.For(new DeletionActor { Type = actorType, Actor = "x" }) != null);

    // ---------------------------------------------------------------- rig

    private sealed class Rig
    {
        private readonly InMemoryTable _signals = new();

        public Rig()
        {
            Sessions = new InMemoryTable(Session(FirstTenant, Broken), Session(FirstTenant, Healthy), Session(SecondTenant, OtherTenants));
            var empty = new InMemoryTable();
            var tables = new Mock<TableServiceClient>();
            tables.Setup(s => s.GetTableClient(It.IsAny<string>())).Returns((string name) => name switch
            {
                Constants.TableNames.Sessions => Sessions.Client,
                Constants.TableNames.Signals => _signals.Client,
                _ => empty.Client,
            });
            Storage = new TableStorageService(tables.Object, NullLogger<TableStorageService>.Instance);
            Flow = new SessionDeletionFlow(Storage, Storage, Blobs);
            Flow.AddTenant(FirstTenant);
            Flow.AddTenant(SecondTenant);
            Flow.Maintenance.Setup(m => m.GetSessionsOlderThanAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<bool>()))
                .Returns((string tenantId, DateTime cutoff, int max, bool onlyDeletable) =>
                    Storage.GetSessionsOlderThanAsync(tenantId, cutoff, max, onlyDeletable));
        }

        public InMemoryTable Sessions { get; }
        public BlobsRefusingOneSession Blobs { get; } = new() { BrokenSession = Broken };
        public TableStorageService Storage { get; }
        public SessionDeletionFlow Flow { get; }

        /// <summary>How often the Signals partition of a session was read.</summary>
        public int SignalReadsOf(string tenantId, string sessionId) => _signals.Queries.Count(partition => partition == $"{tenantId}_{sessionId}");

        private static TableEntity Session(string tenantId, string sessionId) => new(tenantId, sessionId)
        {
            ["Status"] = "Succeeded", ["StartedAt"] = new DateTimeOffset(DateTime.UtcNow.AddDays(-100)),
        };
    }

    private sealed class BlobsRefusingOneSession : InMemoryManifestBlobService
    {
        public string? BrokenSession { get; set; }

        protected internal override Task CommitDeletionManifestBlobAsync(
            string blobName, int blockCount, CommitBlockListOptions options, CancellationToken cancellationToken)
            => BrokenSession != null && blobName.Contains(BrokenSession, StringComparison.Ordinal)
                ? throw new IOException("the snapshot cannot be stored")
                : base.CommitDeletionManifestBlobAsync(blobName, blockCount, options, cancellationToken);
    }
}
