using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Deletion;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.Helpers;

/// <summary>
/// Stand-ins for the streamed deletion snapshot. A test states a complete
/// <see cref="DeletionManifest"/>; what the code under test receives is what production hands out:
/// an outline without the rows a device can multiply, and those rows only in batches.
/// </summary>
internal static class DeletionManifestFakes
{
    /// <summary>Writes a complete manifest the way the builder does.</summary>
    public static async Task<DeletionManifestOutline> WriteAsync(DeletionManifest manifest, Stream utf8Json, CancellationToken cancellationToken = default)
    {
        using var writer = new DeletionManifestJsonWriter(utf8Json, HeaderOf(manifest), keepAllRowsBudget: null);
        foreach (var step in manifest.Steps)
        {
            writer.BeginStep(WithoutRows(step, rowCount: step.Class == DeletionStepClass.Aggregate ? step.RowCount : 0));
            foreach (var row in step.Rows) await writer.WriteRowAsync(row, cancellationToken);
            await writer.EndStepAsync(cancellationToken);
        }
        return await writer.CompleteAsync(manifest.PreflightCounts, cancellationToken);
    }

    /// <summary>
    /// The verified snapshot of <paramref name="manifest"/>. A step keeps the row count it states,
    /// also when that is wrong.
    /// </summary>
    public static DeletionManifestSnapshot SnapshotOf(DeletionManifest manifest, string sha256Hex)
    {
        var outline = HeaderOf(manifest);
        outline.PreflightCounts = manifest.PreflightCounts;
        outline.SchemaHash = manifest.SchemaHash;
        foreach (var step in manifest.Steps)
        {
            var copy = WithoutRows(step, step.RowCount);
            if (DeletionManifestOutline.KeepsRows(step.Class)) copy.Rows = step.Rows;
            outline.Steps.Add(copy);
        }
        return new DeletionManifestSnapshot(
            new DeletionManifestOutline(outline, new Dictionary<string, List<DeletionRowKeySample>>(), jsonBytes: 0, sha256Hex), new ETag("\"0xSNAPSHOT\""));
    }

    /// <summary>
    /// Has the mock serve <paramref name="manifest"/>, which is asked for on every call, as the
    /// snapshot of any session.
    /// </summary>
    public static void ServeDeletionManifest(this Mock<BlobStorageService> blob, Func<DeletionManifest> manifest, string sha256Hex)
    {
        blob.Setup(b => b.OpenDeletionManifestAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => SnapshotOf(manifest(), sha256Hex));
        blob.Setup(b => b.ReadDeletionManifestRowsAsync(
                It.IsAny<DeletionManifestSnapshot>(), It.IsAny<DeletionStep>(), It.IsAny<CancellationToken>()))
            .Returns((DeletionManifestSnapshot _, DeletionStep step, CancellationToken _) => Batches(RowsOf(manifest(), step)));
        blob.Setup(b => b.ReadDeletionManifestRowKeysAsync(
                It.IsAny<DeletionManifestSnapshot>(), It.IsAny<DeletionStep>(), It.IsAny<CancellationToken>()))
            .Returns((DeletionManifestSnapshot _, DeletionStep step, CancellationToken _) => ReadKeys(manifest(), step));
    }

    /// <summary>The keys of a step in batches, for the callers that take the reader as a delegate.</summary>
    public static IAsyncEnumerable<IReadOnlyList<DeletionRowKey>> ReadKeys(DeletionManifest manifest, DeletionStep step)
        => Batches(RowsOf(manifest, step).Select(r => new DeletionRowKey(r.Pk, r.Rk)));

    /// <summary>Has the mock run the producer's write callback and answer like a successful upload.</summary>
    public static void AcceptDeletionManifestUpload(this Mock<BlobStorageService> blob, string sha256Hex)
        => blob.Setup(b => b.UploadDeletionManifestAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<Func<Stream, CancellationToken, Task<DeletionManifestOutline>>>(), It.IsAny<CancellationToken>()))
            .Returns(async (string tenantId, string sessionId, string manifestId,
                Func<Stream, CancellationToken, Task<DeletionManifestOutline>> writeJson, CancellationToken ct) =>
                (await writeJson(Stream.Null, ct), new DeletionManifestBlobPointer
                {
                    ContainerName = "deletion-manifests",
                    BlobName = $"{tenantId}/{sessionId}/{manifestId}.snapshot.json.gz",
                    SnapshotSha256 = sha256Hex,
                    SizeBytes = 12345,
                }));

    private static List<DeletionRowDump> RowsOf(DeletionManifest manifest, DeletionStep step)
        => manifest.Steps.First(s => s.Order == step.Order).Rows;

    private static IAsyncEnumerable<IReadOnlyList<T>> Batches<T>(IEnumerable<T> rows)
        => rows.Chunk(BlobStorageService.DeletionManifestRowsPerBatch).ToAsyncEnumerable();

    private static DeletionManifest HeaderOf(DeletionManifest manifest) => new()
    {
        ManifestId = manifest.ManifestId,
        ManifestVersion = manifest.ManifestVersion,
        TenantId = manifest.TenantId,
        SessionId = manifest.SessionId,
        CreatedAt = manifest.CreatedAt,
        CreatedBy = manifest.CreatedBy,
        Reason = manifest.Reason,
        RetentionContext = manifest.RetentionContext,
        DiagnosticsBlobName = manifest.DiagnosticsBlobName,
        DiagnosticsBlobDestination = manifest.DiagnosticsBlobDestination,
    };

    private static DeletionStep WithoutRows(DeletionStep step, int rowCount) => new()
    {
        Order = step.Order,
        Table = step.Table,
        Step = step.Step,
        Class = step.Class,
        RowCount = rowCount,
        Decrements = step.Decrements,
    };
}

/// <summary>
/// <see cref="BlobStorageService"/> whose deletion snapshots and progress live in memory: everything
/// above the SDK calls runs for real, without Azurite.
/// </summary>
internal class InMemoryManifestBlobService : BlobStorageService
{
    private readonly ConcurrentDictionary<(string Blob, int Block), byte[]> _staged = new();
    private readonly Dictionary<string, (byte[] Payload, int Version)> _progress = new(StringComparer.Ordinal);

    public InMemoryManifestBlobService()
        : base(new BlobServiceClient("UseDevelopmentStorage=true"), NullLogger<BlobStorageService>.Instance, usesManagedIdentity: false)
    {
    }

    /// <summary>Committed blobs by name; a test may replace the bytes.</summary>
    public Dictionary<string, byte[]> Blobs { get; } = new(StringComparer.Ordinal);

    public CommitBlockListOptions? LastCommitOptions { get; private set; }
    public List<int> StagedBlockSizes { get; } = new();
    public Exception? CommitException { get; set; }

    /// <summary>The ETag condition of every read, null where the read had none.</summary>
    public List<ETag?> ReadConditions { get; } = new();

    protected internal override Task StageDeletionManifestBlockAsync(
        string blobName, int blockIndex, ArraySegment<byte> block, CancellationToken cancellationToken)
    {
        StagedBlockSizes.Add(block.Count);
        _staged[(blobName, blockIndex)] = block.ToArray();
        return Task.CompletedTask;
    }

    protected internal override Task CommitDeletionManifestBlobAsync(
        string blobName, int blockCount, CommitBlockListOptions options, CancellationToken cancellationToken)
    {
        if (CommitException != null) throw CommitException;
        LastCommitOptions = options;
        using var content = new MemoryStream();
        for (var i = 0; i < blockCount; i++)
        {
            Assert.True(_staged.TryRemove((blobName, i), out var block), $"block {i} was committed but not staged");
            content.Write(block);
        }
        Blobs[blobName] = content.ToArray();
        return Task.CompletedTask;
    }

    protected internal override Task<(Stream Gzipped, IDictionary<string, string>? Metadata, ETag ETag)>
        OpenDeletionManifestBlobAsync(string blobName, ETag? ifMatch, CancellationToken cancellationToken)
    {
        ReadConditions.Add(ifMatch);
        return Task.FromResult<(Stream, IDictionary<string, string>?, ETag)>(
            (new MemoryStream(Blobs[blobName], writable: false), LastCommitOptions?.Metadata, new ETag("\"0xCOMMITTED\"")));
    }

    protected internal override Task<bool> DeletionSnapshotBlobExistsAsync(string blobName, CancellationToken cancellationToken)
        => Task.FromResult(Blobs.ContainsKey(blobName));

    protected internal override Task<ETag> WriteDeletionProgressBlobAsync(
        string blobName, byte[] payload, BlobUploadOptions options, CancellationToken cancellationToken)
    {
        var version = _progress.TryGetValue(blobName, out var current) ? current.Version : 0;
        if (options.Conditions.IfMatch is { } expected && expected != VersionTag(version))
            throw new RequestFailedException(412, "The condition specified using HTTP conditional header(s) is not met.");
        _progress[blobName] = (payload, version + 1);
        return Task.FromResult(VersionTag(version + 1));
    }

    protected internal override Task<(byte[] Payload, ETag ETag)> ReadDeletionProgressBlobAsync(
        string blobName, CancellationToken cancellationToken)
    {
        var (payload, version) = _progress[blobName];
        return Task.FromResult((payload, VersionTag(version)));
    }

    private static ETag VersionTag(int version) => new($"\"{version}\"");
}
