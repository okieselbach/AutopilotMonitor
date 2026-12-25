using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Azure;
using Azure.Data.Tables;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Functions.Services.Tables;
using AutopilotMonitor.Functions.Tests.Helpers;
using AutopilotMonitor.Shared.Models.Deletion;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Verifies the gzip + SHA-256 + IfNoneMatch behaviour of the manifest upload and read helpers on
/// <see cref="BlobStorageService"/> through <see cref="InMemoryManifestBlobService"/>, which
/// replaces only the blob-IO seams (repo convention: no Azurite).
/// </summary>
public class BlobStorageServiceDeletionManifestTests
{
    private const string TenantId  = "11111111-1111-1111-1111-111111111111";
    private const string SessionId = "22222222-2222-2222-2222-222222222222";

    [Fact]
    public async Task Upload_then_open_round_trips_manifest()
    {
        var manifest = SampleManifest();
        var sut = new InMemoryManifestBlobService();

        var (written, pointer) = await Upload(sut, manifest);

        Assert.Equal($"{TenantId}/{SessionId}/{manifest.ManifestId}.snapshot.json.gz", pointer.BlobName);
        Assert.Equal("deletion-manifests", pointer.ContainerName);
        Assert.Matches("^[0-9a-f]{64}$", pointer.SnapshotSha256);
        Assert.Equal(sut.Blobs[pointer.BlobName].Length, pointer.SizeBytes);

        var snapshot = await sut.OpenDeletionManifestAsync(TenantId, SessionId, manifest.ManifestId);

        Assert.Equal(pointer.SnapshotSha256, snapshot.Sha256Hex);
        Assert.Equal(manifest.ManifestId, snapshot.Manifest.ManifestId);
        Assert.Equal(manifest.TenantId, snapshot.Manifest.TenantId);
        Assert.Equal(manifest.SessionId, snapshot.Manifest.SessionId);
        Assert.Equal(manifest.Reason, snapshot.Manifest.Reason);
        Assert.Equal(manifest.CreatedAt, snapshot.Manifest.CreatedAt);
        Assert.Equal(90, snapshot.Manifest.RetentionContext.TenantRetentionDays);
        Assert.Equal(written.Manifest.SchemaHash, snapshot.Manifest.SchemaHash);
        Assert.Equal(new[] { 250, 1, 2 }, snapshot.Manifest.Steps.Select(s => s.RowCount));
        Assert.Equal("Office", Assert.Single(snapshot.Manifest.Steps[1].Decrements!).Name);
    }

    [Fact]
    public async Task Open_leaves_the_rows_a_device_can_multiply_in_the_blob()
    {
        var sut = new InMemoryManifestBlobService();
        var manifest = SampleManifest();
        await Upload(sut, manifest);

        var snapshot = await sut.OpenDeletionManifestAsync(TenantId, SessionId, manifest.ManifestId);

        Assert.Empty(snapshot.Manifest.Steps[0].Rows);
        Assert.Equal(new[] { "index", "session" }, snapshot.Manifest.Steps[2].Rows.Select(r => r.Rk));
        Assert.Equal(DeletionManifestOutline.SampleKeysPerTable, snapshot.Outline.SampleKeys["Events"].Count);
    }

    [Fact]
    public async Task Rows_and_keys_are_read_back_in_bounded_batches_from_the_verified_version()
    {
        var sut = new InMemoryManifestBlobService();
        var manifest = SampleManifest();
        await Upload(sut, manifest);
        var snapshot = await sut.OpenDeletionManifestAsync(TenantId, SessionId, manifest.ManifestId);

        var rows = await sut.ReadDeletionManifestRowsAsync(snapshot, snapshot.Manifest.Steps[0]).ToListAsync();
        var keys = await sut.ReadDeletionManifestRowKeysAsync(snapshot, snapshot.Manifest.Steps[0]).ToListAsync();
        var tombstone = await sut.ReadDeletionManifestRowsAsync(snapshot, snapshot.Manifest.Steps[2]).ToListAsync();

        Assert.Equal(new[] { 100, 100, 50 }, rows.Select(b => b.Count));
        Assert.Equal(manifest.Steps[0].Rows.Select(r => r.Rk), rows.SelectMany(b => b).Select(r => r.Rk));
        Assert.Equal("message 249", rows[2][49].Props["Message"].Value.GetString());
        Assert.Equal(manifest.Steps[0].Rows.Select(r => (r.Pk, r.Rk)), keys.SelectMany(b => b).Select(k => (k.Pk, k.Rk)));
        Assert.Equal(2, Assert.Single(tombstone).Count);
        // The verifying read has no condition; every later one is pinned to what it verified.
        // The tombstone rows are in the outline and need no read.
        Assert.Equal(new ETag?[] { null, snapshot.ETag, snapshot.ETag }, sut.ReadConditions);
    }

    [Fact]
    public async Task Upload_sets_content_encoding_gzip_and_sha256_metadata()
    {
        var sut = new InMemoryManifestBlobService();

        var (_, pointer) = await Upload(sut, SampleManifest());

        var options = sut.LastCommitOptions!;
        Assert.Equal("application/json", options.HttpHeaders!.ContentType);
        Assert.Equal("gzip", options.HttpHeaders.ContentEncoding);
        Assert.Equal(pointer.SnapshotSha256, options.Metadata!["sha256"]);
        // Plan §1 P1: snapshot is written exactly once → IfNoneMatch=* makes overwrites fail loud.
        Assert.Equal(ETag.All, options.Conditions!.IfNoneMatch);
    }

    [Fact]
    public async Task Upload_payload_is_gzipped_manifest_json_and_carries_its_own_hash()
    {
        var manifest = SampleManifest();
        var sut = new InMemoryManifestBlobService();

        var (_, pointer) = await Upload(sut, manifest);

        var json = Gunzip(sut.Blobs[pointer.BlobName]);
        Assert.Equal(pointer.SnapshotSha256, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(json)).ToLowerInvariant());
        // Any reader of the format can still read it whole.
        var decoded = JsonSerializer.Deserialize<DeletionManifest>(json, DeletionManifestJson.SerializerOptions)!;
        Assert.Equal(manifest.ManifestId, decoded.ManifestId);
        Assert.Equal(manifest.Steps[0].Rows.Select(r => r.Rk), decoded.Steps[0].Rows.Select(r => r.Rk));
    }

    [Fact]
    public async Task Open_reads_a_snapshot_written_before_the_format_was_streamed()
    {
        // The serializer writes the properties in declaration order: counts before the rows.
        var manifest = SampleManifest();
        var sut = new InMemoryManifestBlobService();
        var (_, pointer) = await Upload(sut, manifest);
        Replace(sut, pointer.BlobName, JsonSerializer.SerializeToUtf8Bytes(manifest, DeletionManifestJson.SerializerOptions), updateHash: true);

        var snapshot = await sut.OpenDeletionManifestAsync(TenantId, SessionId, manifest.ManifestId);
        var rows = await sut.ReadDeletionManifestRowsAsync(snapshot, snapshot.Manifest.Steps[0]).ToListAsync();

        Assert.Equal("sha256:placeholder", snapshot.Manifest.SchemaHash);
        Assert.Equal(250, rows.Sum(b => b.Count));
    }

    [Fact]
    public async Task Open_fails_loud_on_sha256_mismatch()
    {
        var manifest = SampleManifest();
        var sut = new InMemoryManifestBlobService();
        await Upload(sut, manifest);

        // Tamper with the captured metadata so the recorded sha differs from the actual hash.
        sut.LastCommitOptions!.Metadata!["sha256"] = new string('0', 64);

        var ex = await Assert.ThrowsAsync<InvalidDataException>(
            () => sut.OpenDeletionManifestAsync(TenantId, SessionId, manifest.ManifestId));
        Assert.Contains("SHA-256 mismatch", ex.Message);
    }

    [Fact]
    public async Task Open_fails_loud_when_one_row_was_changed()
    {
        var manifest = SampleManifest();
        var sut = new InMemoryManifestBlobService();
        var (_, pointer) = await Upload(sut, manifest);
        var json = System.Text.Encoding.UTF8.GetString(Gunzip(sut.Blobs[pointer.BlobName]));
        Replace(sut, pointer.BlobName, System.Text.Encoding.UTF8.GetBytes(json.Replace("message 249", "message 248")), updateHash: false);

        var ex = await Assert.ThrowsAsync<InvalidDataException>(
            () => sut.OpenDeletionManifestAsync(TenantId, SessionId, manifest.ManifestId));
        Assert.Contains("SHA-256 mismatch", ex.Message);
    }

    [Fact]
    public async Task Open_fails_loud_when_sha256_metadata_missing()
    {
        var manifest = SampleManifest();
        var sut = new InMemoryManifestBlobService();
        await Upload(sut, manifest);

        sut.LastCommitOptions!.Metadata!.Remove("sha256");

        var ex = await Assert.ThrowsAsync<InvalidDataException>(
            () => sut.OpenDeletionManifestAsync(TenantId, SessionId, manifest.ManifestId));
        Assert.Contains("missing the required 'sha256' metadata", ex.Message);
    }

    [Fact]
    public async Task Upload_fails_loud_on_overwrite_attempt()
    {
        var sut = new InMemoryManifestBlobService
        {
            // Simulate the IfNoneMatch=* race — second producer for the same manifestId hits 409.
            CommitException = new RequestFailedException(409, "BlobAlreadyExists", "BlobAlreadyExists", innerException: null),
        };

        var ex = await Assert.ThrowsAsync<RequestFailedException>(() => Upload(sut, SampleManifest()));
        Assert.Equal(409, ex.Status);
    }

    [Fact]
    public async Task A_large_snapshot_goes_up_in_blocks_of_a_fixed_size_and_reads_back_whole()
    {
        // Random bytes do not compress, so the gzip stream exceeds several blocks.
        var random = new Random(42);
        var manifest = SampleManifest();
        manifest.Steps[0].Rows = Enumerable.Range(0, 300).Select(i => TableEntityDumpConverter.MapEntityToDump(
            new TableEntity($"{TenantId}_{SessionId}", $"evt-{i:D4}") { ["Message"] = Convert.ToBase64String(RandomBytes(random, 40 * 1024)) })).ToList();
        manifest.Steps[0].RowCount = 300;
        var sut = new InMemoryManifestBlobService();

        var (_, pointer) = await Upload(sut, manifest);

        Assert.True(sut.StagedBlockSizes.Count >= 3, $"{sut.StagedBlockSizes.Count} blocks");
        Assert.All(sut.StagedBlockSizes.SkipLast(1), size => Assert.Equal(sut.StagedBlockSizes[0], size));
        Assert.InRange(sut.StagedBlockSizes[^1], 1, sut.StagedBlockSizes[0]);
        Assert.Equal(pointer.SizeBytes, sut.StagedBlockSizes.Sum(size => (long)size));
        var snapshot = await sut.OpenDeletionManifestAsync(TenantId, SessionId, manifest.ManifestId);
        var rows = (await sut.ReadDeletionManifestRowsAsync(snapshot, snapshot.Manifest.Steps[0]).ToListAsync()).SelectMany(batch => batch);
        Assert.Equal(
            manifest.Steps[0].Rows.Select(r => (r.Rk, r.Props["Message"].Value.GetString())),
            rows.Select(r => (r.Rk, r.Props["Message"].Value.GetString())));
    }

    [Fact]
    public async Task Upload_that_fails_halfway_leaves_no_blob()
    {
        var sut = new InMemoryManifestBlobService();

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.UploadDeletionManifestAsync(
            TenantId, SessionId, "M-1",
            async (json, ct) =>
            {
                await json.WriteAsync(new byte[1024], ct);
                throw new InvalidOperationException("table read failed");
            }));

        Assert.Empty(sut.Blobs);
        Assert.Null(sut.LastCommitOptions);
    }

    [Theory]
    [InlineData("", SessionId, "M-1")]
    [InlineData(TenantId, "", "M-1")]
    [InlineData(TenantId, SessionId, "")]
    public async Task Upload_throws_on_missing_required_fields(string tenantId, string sessionId, string manifestId)
    {
        var sut = new InMemoryManifestBlobService();

        await Assert.ThrowsAsync<ArgumentException>(() => sut.UploadDeletionManifestAsync(
            tenantId, sessionId, manifestId, (json, ct) => DeletionManifestFakes.WriteAsync(SampleManifest(), json, ct)));
        await Assert.ThrowsAsync<ArgumentNullException>(() => sut.UploadDeletionManifestAsync(TenantId, SessionId, "M-1", null!));
    }

    // ---------------------------------------------------------------- Test fixture ----

    private static Task<(DeletionManifestOutline Outline, DeletionManifestBlobPointer Pointer)> Upload(
        InMemoryManifestBlobService sut, DeletionManifest manifest)
        => sut.UploadDeletionManifestAsync(
            manifest.TenantId, manifest.SessionId, manifest.ManifestId,
            (json, ct) => DeletionManifestFakes.WriteAsync(manifest, json, ct));

    private static byte[] RandomBytes(Random random, int count)
    {
        var bytes = new byte[count];
        random.NextBytes(bytes);
        return bytes;
    }

    private static byte[] Gunzip(byte[] gzipped)
    {
        using var gunzip = new GZipStream(new MemoryStream(gzipped), CompressionMode.Decompress);
        using var output = new MemoryStream();
        gunzip.CopyTo(output);
        return output.ToArray();
    }

    private static void Replace(InMemoryManifestBlobService sut, string blobName, byte[] json, bool updateHash)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(json);
        sut.Blobs[blobName] = output.ToArray();
        if (updateHash) sut.LastCommitOptions!.Metadata!["sha256"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(json));
    }

    private static DeletionManifest SampleManifest() => new()
    {
        ManifestId = "0123456789ABCDEF_FEDCBA9876543210",
        TenantId = TenantId,
        SessionId = SessionId,
        CreatedAt = new DateTime(2026, 5, 12, 10, 0, 0, DateTimeKind.Utc),
        CreatedBy = new DeletionActor { Type = "admin", Actor = "alice@example.com" },
        Reason = "admin_delete",
        RetentionContext = new DeletionRetentionContext { TenantRetentionDays = 90 },
        Steps = new List<DeletionStep>
        {
            new()
            {
                Order = 1, Table = "Events", Class = DeletionStepClass.PkBySession, RowCount = 250,
                Rows = Enumerable.Range(0, 250).Select(i => TableEntityDumpConverter.MapEntityToDump(
                    new TableEntity($"{TenantId}_{SessionId}", $"evt-{i:D4}") { ["Message"] = $"message {i}" })).ToList(),
            },
            new()
            {
                Order = 15, Step = DeletionStepNames.SoftwareInventoryDecrement, Class = DeletionStepClass.Aggregate, RowCount = 1,
                Decrements = new List<DeletionDecrementKey> { new() { Vendor = "Microsoft", Name = "Office", Version = "16.0" } },
            },
            new()
            {
                Order = 18, Step = DeletionStepNames.Tombstone, Class = DeletionStepClass.Final, RowCount = 2,
                Rows = new List<DeletionRowDump> { new() { Pk = TenantId, Rk = "index" }, new() { Pk = TenantId, Rk = "session" } },
            },
        },
        SchemaHash = "sha256:placeholder",
    };
}
