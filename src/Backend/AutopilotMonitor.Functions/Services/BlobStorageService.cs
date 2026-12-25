using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Azure;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Sas;
using AutopilotMonitor.Shared.Models.Deletion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services.Deletion;

namespace AutopilotMonitor.Functions.Services
{
    /// <summary>
    /// Centralized Blob Storage service supporting both Managed Identity and connection string authentication.
    /// When AzureStorageAccountName is set, uses DefaultAzureCredential (Managed Identity).
    /// Falls back to AzureBlobStorageConnectionString for local dev or legacy deployments.
    /// </summary>
    public class BlobStorageService
    {
        // Container that holds cascade-deletion manifests (snapshot + progress blobs).
        // Plan §3 + §10: 30d Lifecycle delete + 3d soft-delete = effective max 33-day retention.
        // Single source of truth: AutopilotMonitor.Shared.Constants.BlobContainers.DeletionManifests.
        private const string DeletionManifestsContainer = AutopilotMonitor.Shared.Constants.BlobContainers.DeletionManifests;

        private readonly BlobServiceClient _blobServiceClient;
        private readonly ILogger<BlobStorageService> _logger;
        private readonly bool _usesManagedIdentity;
        private readonly UserDelegationKeyCache _delegationKeys;

        public BlobStorageService(IConfiguration configuration, ILogger<BlobStorageService> logger)
        {
            _logger = logger;

            var storageAccountName = configuration["AzureStorageAccountName"];
            var connectionString = configuration["AzureBlobStorageConnectionString"];

            if (!string.IsNullOrEmpty(storageAccountName))
            {
                var blobUri = new Uri($"https://{storageAccountName}.blob.core.windows.net");
                _blobServiceClient = new BlobServiceClient(blobUri, new DefaultAzureCredential(), StorageClientOptions.Blob());
                _usesManagedIdentity = true;
                _logger.LogInformation("Blob Storage initialized with Managed Identity (account: {Account})", storageAccountName);
            }
            else if (!string.IsNullOrEmpty(connectionString))
            {
                _blobServiceClient = new BlobServiceClient(connectionString, StorageClientOptions.Blob());
                _usesManagedIdentity = false;
                _logger.LogInformation("Blob Storage initialized with connection string");
            }
            else
            {
                throw new InvalidOperationException(
                    "Blob Storage not configured. Set either 'AzureStorageAccountName' (for Managed Identity) or 'AzureBlobStorageConnectionString'.");
            }

            _delegationKeys = new UserDelegationKeyCache(_blobServiceClient);
        }

        /// <summary>
        /// Test seam: construct directly from a (possibly Moq'd) <see cref="BlobServiceClient"/>.
        /// Used by xUnit so manifest upload/download paths can be exercised without hitting Azure.
        /// Public (not internal) because Moq's dynamic proxy assembly cannot see internal ctors
        /// even via InternalsVisibleTo.
        /// </summary>
        public BlobStorageService(BlobServiceClient blobServiceClient, ILogger<BlobStorageService> logger, bool usesManagedIdentity = false)
        {
            _blobServiceClient = blobServiceClient;
            _logger = logger;
            _usesManagedIdentity = usesManagedIdentity;
            _delegationKeys = new UserDelegationKeyCache(_blobServiceClient);
        }

        /// <summary>
        /// Gets a BlobContainerClient for the specified container.
        /// </summary>
        public BlobContainerClient GetContainerClient(string containerName)
        {
            return _blobServiceClient.GetBlobContainerClient(containerName);
        }

        /// <summary>
        /// Opens a read stream over a blob in an operator container. The caller owns the returned
        /// response (it holds the network stream). 404 propagates as <see cref="Azure.RequestFailedException"/>.
        /// Proxy alternative to <see cref="GetDownloadUrlAsync"/> for callers that must never receive a SAS.
        /// </summary>
        public virtual async Task<Azure.Response<Azure.Storage.Blobs.Models.BlobDownloadStreamingResult>> OpenReadAsync(
            string containerName, string blobName, CancellationToken cancellationToken = default)
        {
            var blobClient = _blobServiceClient.GetBlobContainerClient(containerName).GetBlobClient(blobName);
            return await blobClient.DownloadStreamingAsync(cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Best-effort blob size via a HEAD request; null on 404 or any failure. Informational only —
        /// a ticket mint must never fail because the probe did.
        /// </summary>
        public virtual async Task<long?> TryGetSizeAsync(string containerName, string blobName, CancellationToken cancellationToken = default)
        {
            try
            {
                var blobClient = _blobServiceClient.GetBlobContainerClient(containerName).GetBlobClient(blobName);
                var props = await blobClient.GetPropertiesAsync(cancellationToken: cancellationToken);
                return props.Value.ContentLength;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Size probe failed for {Container}/{Blob}", containerName, blobName);
                return null;
            }
        }

        /// <summary>
        /// Generates a time-limited download URL for a blob.
        /// Uses User Delegation SAS for Managed Identity, or the connection string SAS for legacy.
        /// </summary>
        public async Task<string> GetDownloadUrlAsync(string containerName, string blobName, TimeSpan? validity = null)
        {
            var expiresOn = DateTimeOffset.UtcNow.Add(validity ?? TimeSpan.FromMinutes(15));
            var containerClient = _blobServiceClient.GetBlobContainerClient(containerName);
            var blobClient = containerClient.GetBlobClient(blobName);

            if (_usesManagedIdentity)
            {
                // Generate User Delegation SAS (no account key needed)
                var delegationKey = await _delegationKeys.GetAsync(expiresOn);

                var sasBuilder = new BlobSasBuilder
                {
                    BlobContainerName = containerName,
                    BlobName = blobName,
                    Resource = "b",
                    StartsOn = DateTimeOffset.UtcNow.AddMinutes(-5),
                    ExpiresOn = expiresOn,
                };
                sasBuilder.SetPermissions(BlobSasPermissions.Read);

                var sasUri = new BlobUriBuilder(blobClient.Uri)
                {
                    Sas = sasBuilder.ToSasQueryParameters(delegationKey, _blobServiceClient.AccountName)
                };

                return sasUri.ToUri().ToString();
            }
            else
            {
                // Connection string with SAS token — URI already contains access token
                return blobClient.Uri.ToString();
            }
        }

        // ============================================================ Cascade-deletion manifests ====

        // Upload and download move the snapshot in blocks of this size, so neither ever holds more
        // than a few of them whatever the size of the session.
        internal const int DeletionManifestBlockBytes = 4 * 1024 * 1024;

        // A batch of rows ends at whichever limit it reaches first. Keys are small, so only their
        // number counts; 100 rows are one table transaction.
        internal const int DeletionManifestRowsPerBatch = 100;
        internal const int DeletionManifestBytesPerBatch = 4 * 1024 * 1024;
        internal const int DeletionManifestKeysPerBatch = 1000;

        /// <summary>
        /// Uploads the immutable snapshot blob for a cascade-deletion manifest. Path:
        /// <c>{tenantId}/{sessionId}/{manifestId}.snapshot.json.gz</c>. <paramref name="writeJson"/>
        /// writes the uncompressed JSON; it is gzipped and staged block by block, so the snapshot
        /// never exists in memory as a whole. The SHA-256 of the uncompressed payload is pinned to
        /// the blob's <c>sha256</c> metadata.
        /// The blob appears only with the final commit, which uses <c>If-None-Match=*</c>: a failed
        /// write leaves nothing behind, and a duplicate-id upload fails loud — the snapshot is
        /// supposed to be written exactly once per producer attempt (plan §1 P1).
        /// </summary>
        public virtual async Task<(DeletionManifestOutline Outline, DeletionManifestBlobPointer Pointer)> UploadDeletionManifestAsync(
            string tenantId, string sessionId, string manifestId,
            Func<Stream, CancellationToken, Task<DeletionManifestOutline>> writeJson,
            CancellationToken cancellationToken = default)
        {
            RequireManifestKey(tenantId, sessionId, manifestId);
            if (writeJson == null) throw new ArgumentNullException(nameof(writeJson));

            var blobName = BuildSnapshotBlobName(tenantId, sessionId, manifestId);
            await using var blocks = new BlockStagingStream(
                DeletionManifestBlockBytes, (index, block, ct) => StageDeletionManifestBlockAsync(blobName, index, block, ct));

            DeletionManifestOutline outline;
            await using (var gzip = new GZipStream(blocks, CompressionLevel.Optimal, leaveOpen: true))
            {
                outline = await writeJson(gzip, cancellationToken);
            }
            await blocks.StageRemainderAsync(cancellationToken);

            await CommitDeletionManifestBlobAsync(blobName, blocks.BlockCount, new CommitBlockListOptions
            {
                HttpHeaders = new BlobHttpHeaders
                {
                    ContentType = "application/json",
                    ContentEncoding = "gzip",
                },
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["sha256"] = outline.JsonSha256Hex,
                },
                Conditions = new BlobRequestConditions
                {
                    IfNoneMatch = ETag.All,
                },
            }, cancellationToken);

            _logger.LogInformation(
                "Uploaded deletion manifest snapshot blob={Blob} sha256={Sha} sizeBytes={Size} uncompressedBytes={UncompressedBytes}",
                blobName, outline.JsonSha256Hex, blocks.BytesStaged, outline.JsonBytes);

            return (outline, new DeletionManifestBlobPointer
            {
                ContainerName = DeletionManifestsContainer,
                BlobName = blobName,
                SnapshotSha256 = outline.JsonSha256Hex,
                SizeBytes = blocks.BytesStaged,
            });
        }

        /// <summary>
        /// Reads a stored snapshot once from start to end: gunzips it, checks its structure and
        /// verifies the uncompressed-payload SHA-256 against the blob's <c>sha256</c> metadata.
        /// Returns the outline, not the rows; those follow in bounded batches with
        /// <see cref="ReadDeletionManifestRowsAsync"/> / <see cref="ReadDeletionManifestRowKeysAsync"/>.
        /// Throws <see cref="InvalidDataException"/> on hash mismatch (corruption signal — plan §13
        /// restore semantics rely on this); rethrows the underlying <see cref="RequestFailedException"/>
        /// on 404 or other storage error.
        /// <para>
        /// The caller compares <see cref="DeletionManifestSnapshot.Sha256Hex"/> against
        /// <see cref="DeletionProgress.SnapshotSha256"/> and refuses to proceed on mismatch
        /// (snapshot↔progress binding, plan §3).
        /// </para>
        /// </summary>
        public virtual async Task<DeletionManifestSnapshot> OpenDeletionManifestAsync(
            string tenantId, string sessionId, string manifestId, CancellationToken cancellationToken = default)
        {
            RequireManifestKey(tenantId, sessionId, manifestId);

            var blobName = BuildSnapshotBlobName(tenantId, sessionId, manifestId);
            var (gzipped, metadata, etag) = await OpenDeletionManifestBlobAsync(blobName, ifMatch: null, cancellationToken);

            DeletionManifestOutline outline;
            await using (gzipped)
            await using (var json = new GZipStream(gzipped, CompressionMode.Decompress))
            {
                outline = await DeletionManifestJsonReader.ReadOutlineAsync(json, cancellationToken);
            }

            if (metadata == null || !metadata.TryGetValue("sha256", out var expectedSha256) || string.IsNullOrEmpty(expectedSha256))
            {
                throw new InvalidDataException(
                    $"Deletion manifest blob {blobName} is missing the required 'sha256' metadata; refusing to use it (corruption signal).");
            }
            if (!string.Equals(expectedSha256, outline.JsonSha256Hex, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Deletion manifest blob {blobName} SHA-256 mismatch: expected {expectedSha256}, got {outline.JsonSha256Hex} (corruption signal).");
            }
            return new DeletionManifestSnapshot(outline, etag);
        }

        /// <summary>
        /// The rows of one step in batches of at most <see cref="DeletionManifestRowsPerBatch"/> rows
        /// and about <see cref="DeletionManifestBytesPerBatch"/> bytes, read from the verified blob
        /// version while the caller consumes them. Rows the outline already carries need no read.
        /// </summary>
        public virtual IAsyncEnumerable<IReadOnlyList<DeletionRowDump>> ReadDeletionManifestRowsAsync(
            DeletionManifestSnapshot snapshot, DeletionStep step, CancellationToken cancellationToken = default)
            => DeletionManifestOutline.KeepsRows(step.Class)
                ? step.Rows.Chunk(DeletionManifestRowsPerBatch).ToAsyncEnumerable()
                : ReadDeletionManifestBatchesAsync<DeletionRowDump>(
                    snapshot, step, DeletionManifestRowsPerBatch, DeletionManifestBytesPerBatch, cancellationToken);

        /// <summary>
        /// Like <see cref="ReadDeletionManifestRowsAsync"/>, but only the keys, in batches of at most
        /// <see cref="DeletionManifestKeysPerBatch"/>.
        /// </summary>
        public virtual IAsyncEnumerable<IReadOnlyList<DeletionRowKey>> ReadDeletionManifestRowKeysAsync(
            DeletionManifestSnapshot snapshot, DeletionStep step, CancellationToken cancellationToken = default)
            => DeletionManifestOutline.KeepsRows(step.Class)
                ? step.Rows.Select(r => new DeletionRowKey(r.Pk, r.Rk)).Chunk(DeletionManifestKeysPerBatch).ToAsyncEnumerable()
                : ReadDeletionManifestBatchesAsync<DeletionRowKey>(
                    snapshot, step, DeletionManifestKeysPerBatch, int.MaxValue, cancellationToken);

        private async IAsyncEnumerable<IReadOnlyList<TRow>> ReadDeletionManifestBatchesAsync<TRow>(
            DeletionManifestSnapshot snapshot, DeletionStep step, int maxRows, int maxBytes,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (step.RowCount == 0) yield break;

            await using var json = await OpenDeletionManifestJsonAsync(snapshot, cancellationToken);
            await foreach (var batch in DeletionManifestJsonReader.ReadStepRowsAsync<TRow>(
                json, step.Order, maxRows, maxBytes, cancellationToken))
            {
                yield return batch;
            }
        }

        /// <summary>
        /// The uncompressed JSON of a verified snapshot as a stream. The caller disposes it.
        /// </summary>
        public virtual async Task<Stream> OpenDeletionManifestJsonAsync(
            DeletionManifestSnapshot snapshot, CancellationToken cancellationToken = default)
            => new GZipStream(await OpenDeletionManifestGzipAsync(snapshot, cancellationToken), CompressionMode.Decompress);

        /// <summary>The stored gzip bytes of a verified snapshot as a stream. The caller disposes it.</summary>
        public virtual async Task<Stream> OpenDeletionManifestGzipAsync(
            DeletionManifestSnapshot snapshot, CancellationToken cancellationToken = default)
        {
            var manifest = snapshot.Manifest;
            var blobName = BuildSnapshotBlobName(manifest.TenantId, manifest.SessionId, manifest.ManifestId);
            var (gzipped, _, _) = await OpenDeletionManifestBlobAsync(blobName, snapshot.ETag, cancellationToken);
            return gzipped;
        }

        private static void RequireManifestKey(string tenantId, string sessionId, string manifestId)
        {
            if (string.IsNullOrEmpty(tenantId)) throw new ArgumentException("tenantId is required", nameof(tenantId));
            if (string.IsNullOrEmpty(sessionId)) throw new ArgumentException("sessionId is required", nameof(sessionId));
            if (string.IsNullOrEmpty(manifestId)) throw new ArgumentException("manifestId is required", nameof(manifestId));
        }

        /// <summary>
        /// Test seam: stages one gzipped block of a manifest blob. The production override calls
        /// Azure Blob Storage; tests subclass this method to capture the bytes without spinning up
        /// Azurite or wrestling with BlobsModelFactory.
        /// </summary>
        protected internal virtual async Task StageDeletionManifestBlockAsync(
            string blobName, int blockIndex, ArraySegment<byte> block, CancellationToken cancellationToken)
        {
            var containerClient = _blobServiceClient.GetBlobContainerClient(DeletionManifestsContainer);
            if (blockIndex == 0) await containerClient.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
            using var content = new MemoryStream(block.Array!, block.Offset, block.Count, writable: false);
            await containerClient.GetBlockBlobClient(blobName)
                .StageBlockAsync(DeletionManifestBlockId(blockIndex), content, cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Test seam: makes the staged blocks <c>0 … blockCount - 1</c> the content of the blob.
        /// </summary>
        protected internal virtual async Task CommitDeletionManifestBlobAsync(
            string blobName, int blockCount, CommitBlockListOptions options, CancellationToken cancellationToken)
        {
            await _blobServiceClient.GetBlobContainerClient(DeletionManifestsContainer).GetBlockBlobClient(blobName)
                .CommitBlockListAsync(Enumerable.Range(0, blockCount).Select(DeletionManifestBlockId), options, cancellationToken);
        }

        // Block ids of one blob must be base64 and of equal length.
        private static string DeletionManifestBlockId(int blockIndex)
            => Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes(blockIndex.ToString("D8", System.Globalization.CultureInfo.InvariantCulture)));

        /// <summary>
        /// Test seam: opens the gzipped manifest blob with its metadata and ETag. The production
        /// override calls Azure Blob Storage, which fetches the content in ranges as it is read and
        /// fails with 412 if the blob is no longer the version <paramref name="ifMatch"/> names;
        /// tests subclass this method to return canned bytes.
        /// </summary>
        protected internal virtual async Task<(Stream Gzipped, IDictionary<string, string>? Metadata, ETag ETag)>
            OpenDeletionManifestBlobAsync(string blobName, ETag? ifMatch, CancellationToken cancellationToken)
        {
            var blobClient = _blobServiceClient.GetBlobContainerClient(DeletionManifestsContainer).GetBlobClient(blobName);
            var properties = (await blobClient.GetPropertiesAsync(
                ifMatch == null ? null : new BlobRequestConditions { IfMatch = ifMatch }, cancellationToken)).Value;
            var content = await blobClient.OpenReadAsync(new BlobOpenReadOptions(allowModifications: false)
            {
                BufferSize = DeletionManifestBlockBytes,
                Conditions = new BlobRequestConditions { IfMatch = properties.ETag },
            }, cancellationToken);
            return (content, properties.Metadata, properties.ETag);
        }

        /// <summary>
        /// Uploads the initial mutable progress blob (Plan §3 Round-2 R9 schema). Companion to
        /// the immutable snapshot uploaded by <see cref="UploadDeletionManifestAsync"/>;
        /// the snapshot SHA-256 is pinned into the progress so the worker can detect
        /// snapshot-tampering on download. Uses <c>If-None-Match=*</c> so a duplicate-id
        /// upload fails loud — the producer creates this exactly once per cascade attempt
        /// (subsequent CAS-updates by the worker land in PR4). Returns the blob's ETag for
        /// the caller's downstream CAS chain.
        /// </summary>
        public virtual async Task<string> UploadInitialDeletionProgressAsync(
            string tenantId, string sessionId, string manifestId, string snapshotSha256, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(tenantId)) throw new ArgumentException("tenantId is required", nameof(tenantId));
            if (string.IsNullOrEmpty(sessionId)) throw new ArgumentException("sessionId is required", nameof(sessionId));
            if (string.IsNullOrEmpty(manifestId)) throw new ArgumentException("manifestId is required", nameof(manifestId));
            if (string.IsNullOrEmpty(snapshotSha256)) throw new ArgumentException("snapshotSha256 is required", nameof(snapshotSha256));

            var progress = new DeletionProgress
            {
                SnapshotSha256 = snapshotSha256,
                CompletedSteps = new HashSet<int>(),
                VerificationDone = false,
                CompletedAt = null,
            };
            var json = JsonSerializer.SerializeToUtf8Bytes(progress, DeletionManifestJson.SerializerOptions);
            var blobName = BuildProgressBlobName(tenantId, sessionId, manifestId);

            var options = new BlobUploadOptions
            {
                HttpHeaders = new BlobHttpHeaders { ContentType = "application/json" },
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
            };

            var etag = await WriteDeletionProgressBlobAsync(blobName, json, options, cancellationToken);
            _logger.LogInformation(
                "Uploaded deletion progress blob={Blob} sha256={Sha} sizeBytes={Size}",
                blobName, snapshotSha256, json.Length);
            return etag.ToString();
        }

        /// <summary>
        /// Test seam: writes the progress blob with the supplied upload options. Production
        /// override calls Azure Blob Storage; tests subclass to capture the bytes + options.
        /// Returns the freshly-assigned ETag so the producer can attach it to its CAS chain.
        /// </summary>
        protected internal virtual async Task<ETag> WriteDeletionProgressBlobAsync(
            string blobName, byte[] payload, BlobUploadOptions options, CancellationToken cancellationToken)
        {
            var containerClient = _blobServiceClient.GetBlobContainerClient(DeletionManifestsContainer);
            await containerClient.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
            var blobClient = containerClient.GetBlobClient(blobName);
            using var ms = new MemoryStream(payload, writable: false);
            var response = await blobClient.UploadAsync(ms, options, cancellationToken);
            return response.Value.ETag;
        }

        /// <summary>
        /// Downloads the cascade-deletion progress blob and returns the parsed
        /// <see cref="DeletionProgress"/> alongside the current ETag. The ETag must be passed
        /// back to <see cref="UpdateDeletionProgressAsync"/> for the ETag-CAS that prevents two
        /// parallel worker invocations (e.g. queue re-delivery before visibility expires) from
        /// clobbering each other's progress writes (plan §3 + §12-Q10). Fails loud on 404 — the
        /// progress blob is uploaded by the producer before the queue message is sent, so its
        /// absence at worker pickup time is a corruption signal.
        /// </summary>
        public virtual async Task<(DeletionProgress Progress, string ETag)> DownloadDeletionProgressAsync(
            string tenantId, string sessionId, string manifestId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(tenantId)) throw new ArgumentException("tenantId is required", nameof(tenantId));
            if (string.IsNullOrEmpty(sessionId)) throw new ArgumentException("sessionId is required", nameof(sessionId));
            if (string.IsNullOrEmpty(manifestId)) throw new ArgumentException("manifestId is required", nameof(manifestId));

            var blobName = BuildProgressBlobName(tenantId, sessionId, manifestId);
            var (payload, etag) = await ReadDeletionProgressBlobAsync(blobName, cancellationToken);

            var progress = JsonSerializer.Deserialize<DeletionProgress>(payload, DeletionManifestJson.SerializerOptions);
            if (progress == null)
            {
                throw new InvalidDataException($"Deletion progress blob {blobName} deserialized to null.");
            }
            return (progress, etag.ToString());
        }

        /// <summary>
        /// Test seam: reads the progress blob bytes + current ETag. Production override calls
        /// Azure Blob Storage; tests subclass to return canned bytes without spinning up the SDK.
        /// </summary>
        protected internal virtual async Task<(byte[] Payload, ETag ETag)> ReadDeletionProgressBlobAsync(
            string blobName, CancellationToken cancellationToken)
        {
            var containerClient = _blobServiceClient.GetBlobContainerClient(DeletionManifestsContainer);
            var blobClient = containerClient.GetBlobClient(blobName);
            using var downloaded = new MemoryStream();
            var response = await blobClient.DownloadToAsync(downloaded, cancellationToken);
            var properties = await blobClient.GetPropertiesAsync(cancellationToken: cancellationToken);
            return (downloaded.ToArray(), properties.Value.ETag);
        }

        /// <summary>
        /// Writes the progress blob with <c>If-Match=ifMatchEtag</c> — single CAS attempt. On
        /// ETag mismatch (412 Precondition Failed) the underlying
        /// <see cref="RequestFailedException"/> propagates unchanged so the caller can implement
        /// the §12-Q10 bounded-retry loop (re-download progress, check whether the target step
        /// is already in <see cref="DeletionProgress.CompletedSteps"/> — concurrent-winner case
        /// — or retry the write). Returns the freshly-assigned ETag on success.
        /// </summary>
        public virtual async Task<string> UpdateDeletionProgressAsync(
            string tenantId, string sessionId, string manifestId,
            DeletionProgress progress, string ifMatchEtag,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(tenantId)) throw new ArgumentException("tenantId is required", nameof(tenantId));
            if (string.IsNullOrEmpty(sessionId)) throw new ArgumentException("sessionId is required", nameof(sessionId));
            if (string.IsNullOrEmpty(manifestId)) throw new ArgumentException("manifestId is required", nameof(manifestId));
            if (progress == null) throw new ArgumentNullException(nameof(progress));
            if (string.IsNullOrEmpty(ifMatchEtag)) throw new ArgumentException("ifMatchEtag is required", nameof(ifMatchEtag));

            var json = JsonSerializer.SerializeToUtf8Bytes(progress, DeletionManifestJson.SerializerOptions);
            var blobName = BuildProgressBlobName(tenantId, sessionId, manifestId);
            var options = new BlobUploadOptions
            {
                HttpHeaders = new BlobHttpHeaders { ContentType = "application/json" },
                Conditions = new BlobRequestConditions { IfMatch = new ETag(ifMatchEtag) },
            };

            var etag = await WriteDeletionProgressBlobAsync(blobName, json, options, cancellationToken);
            return etag.ToString();
        }

        /// <summary>
        /// Lightweight existence check for a cascade-deletion snapshot blob. Used by the
        /// producer's resume-from-Preparing path to distinguish "the prior producer crashed
        /// before uploading the snapshot" (skip resume, let GC clean up) from "snapshot is
        /// there, only the CAS Preparing→Queued failed" (safe to resume).
        /// </summary>
        public virtual async Task<bool> DeletionSnapshotExistsAsync(
            string tenantId, string sessionId, string manifestId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(tenantId)) throw new ArgumentException("tenantId is required", nameof(tenantId));
            if (string.IsNullOrEmpty(sessionId)) throw new ArgumentException("sessionId is required", nameof(sessionId));
            if (string.IsNullOrEmpty(manifestId)) throw new ArgumentException("manifestId is required", nameof(manifestId));

            var blobName = BuildSnapshotBlobName(tenantId, sessionId, manifestId);
            return await DeletionSnapshotBlobExistsAsync(blobName, cancellationToken);
        }

        /// <summary>
        /// Test seam: the production override calls Azure Blob Storage's HEAD;
        /// tests subclass to return canned true/false without spinning up an SDK client.
        /// </summary>
        protected internal virtual async Task<bool> DeletionSnapshotBlobExistsAsync(
            string blobName, CancellationToken cancellationToken)
        {
            var containerClient = _blobServiceClient.GetBlobContainerClient(DeletionManifestsContainer);
            var blobClient = containerClient.GetBlobClient(blobName);
            var response = await blobClient.ExistsAsync(cancellationToken);
            return response.Value;
        }

        private static string BuildSnapshotBlobName(string tenantId, string sessionId, string manifestId)
            => $"{tenantId}/{sessionId}/{manifestId}.snapshot.json.gz";

        private static string BuildProgressBlobName(string tenantId, string sessionId, string manifestId)
            => $"{tenantId}/{sessionId}/{manifestId}.progress.json";

        // ============================================================================== Maintenance helpers (PR6) ==
        // Defence-in-depth on top of Azure Blob Lifecycle Management. SessionDeletionMaintenanceFunction
        // sweeps these every 12h so a misconfigured / disabled Lifecycle policy can't strand manifests
        // past the documented 33-day window. Plan §5 PR6 + §10.

        /// <summary>
        /// Existence probe for the *progress* blob of a manifest. Counterpart to
        /// <see cref="DeletionSnapshotExistsAsync"/>; the stale-Preparing GC uses this to decide
        /// whether a <c>DeletionState=Preparing</c> row is safe to revert to <c>None</c>: no
        /// progress blob means no cascade step has been recorded, so reverting is safe.
        /// </summary>
        public virtual async Task<bool> DeletionProgressBlobExistsAsync(
            string tenantId, string sessionId, string manifestId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(tenantId)) throw new ArgumentException("tenantId is required", nameof(tenantId));
            if (string.IsNullOrEmpty(sessionId)) throw new ArgumentException("sessionId is required", nameof(sessionId));
            if (string.IsNullOrEmpty(manifestId)) throw new ArgumentException("manifestId is required", nameof(manifestId));

            var blobName = BuildProgressBlobName(tenantId, sessionId, manifestId);
            return await DeletionProgressBlobExistsByNameAsync(blobName, cancellationToken);
        }

        /// <summary>
        /// Test seam mirroring <see cref="DeletionSnapshotBlobExistsAsync"/> so xUnit can fake
        /// existence without spinning up a BlobServiceClient.
        /// </summary>
        protected internal virtual async Task<bool> DeletionProgressBlobExistsByNameAsync(
            string blobName, CancellationToken cancellationToken)
        {
            var containerClient = _blobServiceClient.GetBlobContainerClient(DeletionManifestsContainer);
            var blobClient = containerClient.GetBlobClient(blobName);
            var response = await blobClient.ExistsAsync(cancellationToken);
            return response.Value;
        }

        /// <summary>
        /// Enumerates <c>.snapshot.json.gz</c> blobs whose LastModified is at or before
        /// <paramref name="olderThanUtc"/>. Each yielded entry carries the parsed
        /// <c>(tenantId, sessionId, manifestId)</c> tuple plus the LastModified timestamp so the
        /// caller can audit + delete pairs (snapshot + progress) together. Snapshots are the
        /// authoritative blob — progress blobs without a matching snapshot are also swept by
        /// <see cref="DeleteDeletionManifestPairAsync"/> when the snapshot is gone, but we drive
        /// the sweep off snapshots because they're written exactly once at preflight.
        /// </summary>
        public virtual async IAsyncEnumerable<DeletionManifestBlobSummary> EnumerateOldDeletionManifestsAsync(
            DateTime olderThanUtc,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var containerClient = _blobServiceClient.GetBlobContainerClient(DeletionManifestsContainer);

            // Container may not exist in a brand-new install — treat that as "no manifests".
            if (!await containerClient.ExistsAsync(cancellationToken))
                yield break;

            await foreach (var item in containerClient.GetBlobsAsync(BlobTraits.None, BlobStates.None, prefix: null, cancellationToken: cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Only sweep snapshot blobs — driving off ".snapshot.json.gz" means we never delete
                // a progress blob whose snapshot has already been GC'd by Lifecycle (that's the
                // expected steady-state and a no-op for us anyway).
                if (!item.Name.EndsWith(".snapshot.json.gz", StringComparison.Ordinal)) continue;

                var lastModified = item.Properties.LastModified;
                if (lastModified is null || lastModified.Value.UtcDateTime > olderThanUtc) continue;

                if (!TryParseManifestBlobName(item.Name, out var tenantId, out var sessionId, out var manifestId))
                {
                    _logger.LogWarning("EnumerateOldDeletionManifestsAsync: skipping malformed blob name {Name}", item.Name);
                    continue;
                }

                yield return new DeletionManifestBlobSummary(tenantId, sessionId, manifestId, lastModified.Value.UtcDateTime);
            }
        }

        /// <summary>
        /// Enumerates every <c>.snapshot.json.gz</c> blob under a single tenant's prefix. Used by
        /// the Restore Browser admin page so a Global Admin can pick a session + manifest from a
        /// file-browser-style tree without knowing the blob path in advance. Tenant-scoped because
        /// listing across the whole container would mix tenants in the UI and pay needless I/O on
        /// the (otherwise paginated) container scan.
        /// <para>
        /// Yields entries with the parsed <c>(sessionId, manifestId)</c> tuple, the byte size of
        /// the snapshot, and the LastModified timestamp so the UI can rank by recency. Malformed
        /// blob names are logged + skipped (same contract as the maintenance enumerator).
        /// </para>
        /// </summary>
        public virtual async IAsyncEnumerable<TenantDeletionManifestEntry> EnumerateDeletionManifestsByTenantAsync(
            string tenantId,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(tenantId)) throw new ArgumentException("tenantId is required", nameof(tenantId));

            var containerClient = _blobServiceClient.GetBlobContainerClient(DeletionManifestsContainer);
            if (!await containerClient.ExistsAsync(cancellationToken))
                yield break;

            // Prefix matches the BuildSnapshotBlobName convention. The trailing slash bounds the
            // match so tenant "abc" doesn't also pull "abcde/...".
            var prefix = tenantId + "/";
            await foreach (var item in containerClient.GetBlobsAsync(
                BlobTraits.None, BlobStates.None, prefix: prefix, cancellationToken: cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Drive off snapshot blobs only — progress blobs are mutable companions to snapshots
                // and the UI fetches them lazily on selection via DownloadDeletionProgressAsync.
                if (!item.Name.EndsWith(".snapshot.json.gz", StringComparison.Ordinal)) continue;
                if (!TryParseManifestBlobName(item.Name, out var parsedTenant, out var sessionId, out var manifestId))
                {
                    _logger.LogWarning("EnumerateDeletionManifestsByTenantAsync: skipping malformed blob name {Name}", item.Name);
                    continue;
                }
                // Defensive — the prefix already filters by tenant, but a corrupted path with the
                // tenant prefix yet a different first segment shouldn't leak into the response.
                if (!string.Equals(parsedTenant, tenantId, StringComparison.Ordinal)) continue;

                var lastModified = item.Properties.LastModified?.UtcDateTime ?? DateTime.UtcNow;
                var sizeBytes = item.Properties.ContentLength ?? 0L;
                yield return new TenantDeletionManifestEntry(sessionId, manifestId, sizeBytes, lastModified);
            }
        }

        /// <summary>
        /// Returns the set of tenant IDs that currently have at least one persisted snapshot
        /// blob. Implemented via a single hierarchy listing (<c>delimiter="/"</c>) on the
        /// container — Azure returns only the first-level "virtual folder" prefixes
        /// (<c>{tenantId}/</c>) without enumerating the blobs underneath, so cost is bounded by
        /// the number of distinct tenants, not the total manifest count.
        /// <para>
        /// Powers the Restore Browser "only tenants with restore data" filter: the dropdown
        /// can intersect the AdminConfig tenant list with this set to hide tenants that have
        /// nothing to restore. A snapshot blob may still exist for a tenant that has since been
        /// offboarded (33-day TTL) — in that case the intersection drops it because the
        /// AdminConfig list is the authoritative tenant universe; offboarded-tenant recovery
        /// goes through the manifestId-direct restore route.
        /// </para>
        /// </summary>
        public virtual async Task<HashSet<string>> ListTenantsWithDeletionManifestsAsync(
            CancellationToken cancellationToken = default)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            var containerClient = _blobServiceClient.GetBlobContainerClient(DeletionManifestsContainer);
            if (!await containerClient.ExistsAsync(cancellationToken))
                return result;

            await foreach (var item in containerClient.GetBlobsByHierarchyAsync(
                traits: BlobTraits.None, states: BlobStates.None, delimiter: "/", prefix: null, cancellationToken: cancellationToken))
            {
                if (!item.IsPrefix || string.IsNullOrEmpty(item.Prefix)) continue;
                // Prefix is "{tenantId}/"; strip the trailing slash.
                var raw = item.Prefix;
                var tenantId = raw.EndsWith("/", StringComparison.Ordinal)
                    ? raw.Substring(0, raw.Length - 1)
                    : raw;
                if (tenantId.Length > 0) result.Add(tenantId);
            }
            return result;
        }

        /// <summary>
        /// Deletes both the snapshot blob and the progress blob for a (tenant, session, manifest)
        /// triple. 404 on either is treated as success — the maintenance sweep is idempotent and a
        /// re-run after a partial completion must not throw. Fail-loud on every other storage error
        /// so the caller's catch records an OpsEvent and re-throws.
        /// </summary>
        public virtual async Task DeleteDeletionManifestPairAsync(
            string tenantId, string sessionId, string manifestId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(tenantId)) throw new ArgumentException("tenantId is required", nameof(tenantId));
            if (string.IsNullOrEmpty(sessionId)) throw new ArgumentException("sessionId is required", nameof(sessionId));
            if (string.IsNullOrEmpty(manifestId)) throw new ArgumentException("manifestId is required", nameof(manifestId));

            var containerClient = _blobServiceClient.GetBlobContainerClient(DeletionManifestsContainer);
            var snapshotBlob = containerClient.GetBlobClient(BuildSnapshotBlobName(tenantId, sessionId, manifestId));
            var progressBlob = containerClient.GetBlobClient(BuildProgressBlobName(tenantId, sessionId, manifestId));

            // Soft-delete (3-day window per plan §3) is the storage-account-level setting; this
            // DeleteIfExistsAsync just moves the blobs into that soft-delete tombstone. Recovery is
            // possible within the soft-delete window — the maintenance sweep does NOT permanently
            // delete.
            await snapshotBlob.DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: cancellationToken);
            await progressBlob.DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Parses <c>{tenantId}/{sessionId}/{manifestId}.snapshot.json.gz</c> into its three components.
        /// Returns false on malformed names so the enumerator can audit-and-skip rather than throw.
        /// </summary>
        private static bool TryParseManifestBlobName(string name, out string tenantId, out string sessionId, out string manifestId)
        {
            tenantId = sessionId = manifestId = string.Empty;
            // Expected: {tenantId}/{sessionId}/{manifestId}.snapshot.json.gz
            var segments = name.Split('/');
            if (segments.Length != 3) return false;
            const string Suffix = ".snapshot.json.gz";
            if (!segments[2].EndsWith(Suffix, StringComparison.Ordinal)) return false;
            tenantId   = segments[0];
            sessionId  = segments[1];
            manifestId = segments[2].Substring(0, segments[2].Length - Suffix.Length);
            return tenantId.Length > 0 && sessionId.Length > 0 && manifestId.Length > 0;
        }
    }

    /// <summary>
    /// Summary record yielded by <see cref="BlobStorageService.EnumerateOldDeletionManifestsAsync"/>.
    /// Carries the parsed blob-name triple + the LastModified timestamp so the maintenance sweep
    /// can audit each pair (manifestId + age) it deletes.
    /// </summary>
    public sealed class DeletionManifestBlobSummary
    {
        public string TenantId { get; }
        public string SessionId { get; }
        public string ManifestId { get; }
        public DateTime LastModifiedUtc { get; }

        public DeletionManifestBlobSummary(string tenantId, string sessionId, string manifestId, DateTime lastModifiedUtc)
        {
            TenantId = tenantId;
            SessionId = sessionId;
            ManifestId = manifestId;
            LastModifiedUtc = lastModifiedUtc;
        }
    }

    /// <summary>
    /// Yielded by <see cref="BlobStorageService.EnumerateDeletionManifestsByTenantAsync"/>. The
    /// tenantId is implied by the caller's filter, so it isn't repeated on each entry. Size +
    /// timestamp let the Restore Browser sort and group manifests without needing a follow-up
    /// HEAD on each blob.
    /// </summary>
    public sealed class TenantDeletionManifestEntry
    {
        public string SessionId { get; }
        public string ManifestId { get; }
        public long SizeBytes { get; }
        public DateTime LastModifiedUtc { get; }

        public TenantDeletionManifestEntry(string sessionId, string manifestId, long sizeBytes, DateTime lastModifiedUtc)
        {
            SessionId = sessionId;
            ManifestId = manifestId;
            SizeBytes = sizeBytes;
            LastModifiedUtc = lastModifiedUtc;
        }
    }

    /// <summary>
    /// Pointer record returned by <see cref="BlobStorageService.UploadDeletionManifestAsync"/>.
    /// Producer (PR3) persists this in the audit log + uses the SHA to bind the snapshot to its
    /// progress blob.
    /// </summary>
    public class DeletionManifestBlobPointer
    {
        public string ContainerName { get; set; } = string.Empty;
        public string BlobName { get; set; } = string.Empty;
        public string SnapshotSha256 { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
    }
}
