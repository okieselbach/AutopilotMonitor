using System.Collections.Generic;
using Azure;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Deletion;

namespace AutopilotMonitor.Functions.Services.Deletion
{
    /// <summary>
    /// A deletion manifest without the rows a device can multiply: the header, every step with its
    /// true <see cref="DeletionStep.RowCount"/>, and the rows of the steps that address one exact
    /// key (<see cref="KeepsRows"/>). Its size does not depend on the size of the session, so it is
    /// what the producer, the worker, the restore and the preview hold in memory. The other rows are
    /// read in bounded batches with <see cref="BlobStorageService.ReadDeletionManifestRowsAsync"/>.
    /// </summary>
    public sealed class DeletionManifestOutline
    {
        /// <summary>Row keys kept per table for the operator preview.</summary>
        public const int SampleKeysPerTable = 5;

        public DeletionManifestOutline(
            DeletionManifest manifest,
            Dictionary<string, List<DeletionRowKeySample>> sampleKeys,
            long jsonBytes,
            string jsonSha256Hex)
        {
            Manifest = manifest;
            SampleKeys = sampleKeys;
            JsonBytes = jsonBytes;
            JsonSha256Hex = jsonSha256Hex;
        }

        public DeletionManifest Manifest { get; }

        /// <summary>First row keys per table, or per step name for the tombstone.</summary>
        public Dictionary<string, List<DeletionRowKeySample>> SampleKeys { get; }

        /// <summary>Size of the uncompressed manifest JSON.</summary>
        public long JsonBytes { get; }

        /// <summary>SHA-256 (lowercase hex) of the uncompressed manifest JSON, the snapshot's integrity hash.</summary>
        public string JsonSha256Hex { get; }

        /// <summary>
        /// Whether an outline carries the rows of a step of this class. True only where the step
        /// addresses exact keys the backend chose, which is one row (two for the tombstone).
        /// </summary>
        public static bool KeepsRows(string? stepClass)
            => stepClass is DeletionStepClass.PkRkExact or DeletionStepClass.Aggregate or DeletionStepClass.Final;

        internal static string SampleKeyOf(DeletionStep step)
            => step.Table ?? step.Step ?? $"order_{step.Order}";
    }

    /// <summary>
    /// A stored snapshot whose integrity hash was verified over the whole blob. The ETag pins the
    /// verified version: a later read of its rows fails instead of reading anything else.
    /// </summary>
    public sealed class DeletionManifestSnapshot
    {
        public DeletionManifestSnapshot(DeletionManifestOutline outline, ETag eTag)
        {
            Outline = outline;
            ETag = eTag;
        }

        public DeletionManifestOutline Outline { get; }
        public DeletionManifest Manifest => Outline.Manifest;
        public string Sha256Hex => Outline.JsonSha256Hex;
        public ETag ETag { get; }
    }
}
