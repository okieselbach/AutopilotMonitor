using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Monitoring;
using AutopilotMonitor.Functions.Services.Offboarding;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models.Deletion;
using Azure;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AutopilotMonitor.Functions.Tests.Offboarding;

/// <summary>
/// <see cref="OffboardingReEnumerationGate"/>: what stops a second enumeration, what does not,
/// and that an unreadable state never counts as "nothing in the way".
/// </summary>
public sealed class OffboardingReEnumerationGateTests
{
    private const string Tenant = "33333333-3333-3333-3333-333333333333";
    private const string OtherTenant = "44444444-4444-4444-4444-444444444444";
    private const string Session = "55555555-5555-5555-5555-555555555555";
    private const string Manifest = "20261214071445_abcdef";

    [Fact]
    public async Task Nothing_queued_and_nothing_locked_lets_the_enumeration_run_again()
    {
        var harness = new Harness(queued: 0);

        Assert.Null(await harness.Sut.FindBlockerAsync(Tenant));
    }

    [Theory]
    [InlineData(1, "right now 1 still is")]
    [InlineData(7, "right now 7 still are")]
    public async Task A_message_in_the_deletion_queue_blocks_and_says_how_many(long queued, string expected)
    {
        // The count is of the whole queue: a cascade of this tenant cannot be told from another's.
        var harness = new Harness(queued);

        var blocker = await harness.Sut.FindBlockerAsync(Tenant);

        Assert.NotNull(blocker);
        Assert.Contains(expected, blocker);
    }

    [Theory]
    [InlineData(1, "1 session is still locked")]
    [InlineData(2, "2 sessions are still locked")]
    public async Task A_session_locked_without_a_progress_blob_blocks_and_points_at_the_cleanup(int locked, string expected)
    {
        var harness = new Harness(queued: 0);
        for (var i = 0; i < locked; i++)
            harness.Lock(Tenant, Session + i, Manifest, progressBlob: false);

        var blocker = await harness.Sut.FindBlockerAsync(Tenant);

        Assert.NotNull(blocker);
        Assert.Contains(expected, blocker);
        Assert.Contains("Ops → Session Cleanup", blocker);
    }

    [Fact]
    public async Task A_locked_session_with_a_progress_blob_is_left_to_the_producer()
    {
        // The producer got past its uploads; the next enumeration resumes that cascade.
        var harness = new Harness(queued: 0);
        harness.Lock(Tenant, Session, Manifest, progressBlob: true);

        Assert.Null(await harness.Sut.FindBlockerAsync(Tenant));
    }

    [Fact]
    public async Task A_lock_in_another_tenant_does_not_block()
    {
        // The blob store is strict: asking it about the foreign row would fail the test.
        var harness = new Harness(queued: 0);
        harness.Lock(OtherTenant, Session, Manifest, progressBlob: null);

        Assert.Null(await harness.Sut.FindBlockerAsync(Tenant));
    }

    [Fact]
    public async Task The_tenant_is_matched_whatever_its_casing()
    {
        var stored = Tenant.Replace('3', 'a').ToUpperInvariant();
        var harness = new Harness(queued: 0);
        harness.Lock(stored, Session, Manifest, progressBlob: false);

        Assert.NotNull(await harness.Sut.FindBlockerAsync(stored.ToLowerInvariant()));
    }

    [Fact]
    public async Task A_locked_session_without_a_manifest_id_blocks()
    {
        var harness = new Harness(queued: 0);
        harness.Lock(Tenant, Session, manifestId: null, progressBlob: null);

        Assert.NotNull(await harness.Sut.FindBlockerAsync(Tenant));
    }

    [Fact]
    public async Task An_unreadable_queue_is_not_an_empty_queue()
    {
        var harness = new Harness(queued: 0);
        harness.Queues
            .Setup(q => q.GetApproximateMessageCountAsync(Constants.QueueNames.SessionDeletion, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RequestFailedException(503, "Server busy"));

        await Assert.ThrowsAsync<RequestFailedException>(() => harness.Sut.FindBlockerAsync(Tenant));
    }

    [Fact]
    public async Task An_unreadable_progress_blob_is_not_a_released_lock()
    {
        var harness = new Harness(queued: 0);
        harness.Lock(Tenant, Session, Manifest, progressBlob: null);
        harness.Blobs
            .Setup(b => b.DeletionProgressBlobExistsAsync(Tenant, Session, Manifest, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RequestFailedException(503, "Server busy"));

        await Assert.ThrowsAsync<RequestFailedException>(() => harness.Sut.FindBlockerAsync(Tenant));
    }

    private sealed class Harness
    {
        // Strict: only the session-deletion queue may be asked, and only the blobs a test names.
        public Mock<IPoisonQueueProbe> Queues { get; } = new(MockBehavior.Strict);
        public Mock<BlobStorageService> Blobs { get; }
        public OffboardingReEnumerationGate Sut { get; }

        private readonly List<TableEntity> _preparing = new();

        public Harness(long queued)
        {
            Queues
                .Setup(q => q.GetApproximateMessageCountAsync(Constants.QueueNames.SessionDeletion, It.IsAny<CancellationToken>()))
                .ReturnsAsync(queued);

            var storage = new Mock<TableStorageService>(
                Mock.Of<TableServiceClient>(), NullLogger<TableStorageService>.Instance);
            storage
                .Setup(s => s.GetSessionsByDeletionStateAsync(SessionDeletionState.Preparing, It.IsAny<CancellationToken>()))
                .Returns(() => Rows());

            Blobs = new Mock<BlobStorageService>(
                MockBehavior.Strict,
                new BlobServiceClient("UseDevelopmentStorage=true"),
                NullLogger<BlobStorageService>.Instance,
                false);

            Sut = new OffboardingReEnumerationGate(Queues.Object, storage.Object, Blobs.Object);
        }

        /// <summary>
        /// Adds a Sessions row in Preparing. <paramref name="progressBlob"/> null leaves the blob
        /// store without an answer for it.
        /// </summary>
        public void Lock(string tenantId, string sessionId, string? manifestId, bool? progressBlob)
        {
            var row = new TableEntity(tenantId, sessionId) { ["DeletionState"] = SessionDeletionState.Preparing };
            if (manifestId != null) row["PendingDeletionManifestId"] = manifestId;
            _preparing.Add(row);

            if (manifestId != null && progressBlob is bool exists)
            {
                Blobs
                    .Setup(b => b.DeletionProgressBlobExistsAsync(tenantId, sessionId, manifestId, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(exists);
            }
        }

        private async IAsyncEnumerable<TableEntity> Rows()
        {
            foreach (var row in _preparing) yield return row;
            await Task.CompletedTask;
        }
    }
}
