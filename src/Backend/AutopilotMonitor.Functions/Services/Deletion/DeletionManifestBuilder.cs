using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Azure.Data.Tables;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services.Tables;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Deletion;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services.Deletion
{
    /// <summary>
    /// Read-only enumerator that produces a <see cref="DeletionManifest"/> snapshot of every
    /// row a cascade-delete would target for a given (tenant, session).
    /// <para>
    /// Per plan §1 P1 / §3: the manifest IS the backup. A row not captured here will not be
    /// deleted; a row captured here can be restored byte-faithful from the JSON dump. The
    /// builder never deletes, never CAS-locks, never uploads — it only reads.
    /// </para>
    /// </summary>
    public class DeletionManifestBuilder
    {
        /// <summary>
        /// Memory a caller that needs every row at once may use, rows and their managed overhead
        /// included. The largest sessions seen in production need about half of it.
        /// </summary>
        internal const long MaxInMemoryManifestBytes = 256L * 1024 * 1024;

        private readonly ISessionDeletionInventoryReader _reader;

        public DeletionManifestBuilder(ISessionDeletionInventoryReader reader)
        {
            _reader = reader;
        }

        /// <summary>In-memory budget of <see cref="BuildAsync"/>; tests lower it.</summary>
        protected internal virtual long InMemoryBudgetBytes => MaxInMemoryManifestBytes;

        /// <summary>
        /// Builds the complete snapshot of the given session in memory, for the callers that need
        /// every row at once (export, copy, full preview). Read-only.
        /// Throws <see cref="DeletionManifestTooLargeException"/> once the rows would use more than a
        /// fixed budget, so the size of a session never decides how much memory is used. The cascade
        /// itself uses <see cref="WriteAsync"/>, which has no such limit.
        /// </summary>
        public virtual async Task<DeletionManifest> BuildAsync(
            string tenantId,
            string sessionId,
            string reason,
            DeletionActor actor,
            DeletionRetentionContext retentionContext,
            CancellationToken cancellationToken = default,
            string? preAllocatedManifestId = null)
        {
            var outline = await WriteCoreAsync(
                Stream.Null, tenantId, sessionId, reason, actor, retentionContext,
                preAllocatedManifestId, InMemoryBudgetBytes, cancellationToken);
            return outline.Manifest;
        }

        /// <summary>
        /// Writes the complete snapshot of the given session as JSON to <paramref name="utf8Json"/>
        /// and returns its outline. Read-only on the tables. Rows go from the table to the stream one
        /// by one, so the memory used does not depend on the size of the session.
        /// Pass <see cref="Stream.Null"/> to learn counts, size and hashes only.
        /// <para>
        /// Pass <paramref name="preAllocatedManifestId"/> when the caller has already CAS-stamped
        /// a ManifestId on the Sessions row (producer's <c>None → Preparing</c> step), so that the
        /// document and its <c>SchemaHash</c> carry that id. The preview endpoint passes null
        /// (transient ID, never persisted to a Sessions row).
        /// </para>
        /// </summary>
        public virtual Task<DeletionManifestOutline> WriteAsync(
            Stream utf8Json,
            string tenantId,
            string sessionId,
            string reason,
            DeletionActor actor,
            DeletionRetentionContext retentionContext,
            CancellationToken cancellationToken = default,
            string? preAllocatedManifestId = null)
            => WriteCoreAsync(
                utf8Json, tenantId, sessionId, reason, actor, retentionContext,
                preAllocatedManifestId, keepAllRowsBudget: null, cancellationToken);

        private async Task<DeletionManifestOutline> WriteCoreAsync(
            Stream utf8Json, string tenantId, string sessionId, string reason, DeletionActor actor,
            DeletionRetentionContext retentionContext, string? preAllocatedManifestId,
            long? keepAllRowsBudget, CancellationToken cancellationToken)
        {
            var manifest = new DeletionManifest
            {
                ManifestId = preAllocatedManifestId ?? NewManifestId(),
                ManifestVersion = 1,
                TenantId = tenantId,
                SessionId = sessionId,
                CreatedAt = DateTime.UtcNow,
                CreatedBy = actor,
                Reason = reason,
                RetentionContext = retentionContext,
            };

            // Step A — load the Sessions + SessionsIndex rows up front. Both are needed for the
            // FINAL tombstone step; the Sessions row also gives us IndexRowKey + DiagnosticsBlobName
            // + DiagnosticsBlobDestination (the destination travels with the manifest so the
            // cascade can route deletion to the right store even if the tenant later switches modes).
            var sessionRow = await _reader.GetSessionRowAsync(tenantId, sessionId, cancellationToken);
            TableEntity? sessionsIndexRow = null;
            if (sessionRow != null)
            {
                manifest.DiagnosticsBlobName = sessionRow.GetString("DiagnosticsBlobName");
                manifest.DiagnosticsBlobDestination = sessionRow.GetString("DiagnosticsBlobDestination");
                sessionsIndexRow = await ResolveSessionsIndexRowAsync(tenantId, sessionId, sessionRow, cancellationToken);
            }

            var safeTenantId = ODataSanitizer.EscapeValue(tenantId);
            var safeSessionId = ODataSanitizer.EscapeValue(sessionId);
            var compositeSessionPk = $"{tenantId}_{sessionId}";
            var sessionPartition = $"PartitionKey eq '{safeTenantId}_{safeSessionId}'";
            var sessionRowsOfTenant = $"PartitionKey eq '{safeTenantId}' and SessionId eq '{safeSessionId}'";
            // Server-side: PK prefix scan. The row key is then matched client-side.
            var tenantDiscriminators = $"PartitionKey ge '{safeTenantId}_' and PartitionKey lt '{safeTenantId}_~'";
            var sessionSuffix = $"_{sessionId}";

            using var writer = new DeletionManifestJsonWriter(utf8Json, manifest, keepAllRowsBudget);

            Task AddQueryStepAsync(int order, string table, string stepClass, string filter, Func<TableEntity, bool>? isSessionRow = null)
                => WriteStepAsync(
                    writer, new DeletionStep { Order = order, Table = table, Class = stepClass },
                    _reader.QueryAsync(table, filter, cancellationToken), isSessionRow, cancellationToken);

            async Task AddPkRkExactStepAsync(int order, string table, string partitionKey, string rowKey)
                => await WriteStepAsync(
                    writer, new DeletionStep { Order = order, Table = table, Class = DeletionStepClass.PkRkExact },
                    await _reader.GetEntityOrNullAsync(table, partitionKey, rowKey, cancellationToken), cancellationToken);

            // ---- Steps 1-10: cascade tables, in the §3 order. ----
            await AddQueryStepAsync(1, Constants.TableNames.Events, DeletionStepClass.PkBySession, sessionPartition);
            await AddQueryStepAsync(2, Constants.TableNames.RuleResults, DeletionStepClass.PkBySession, sessionPartition);
            await AddQueryStepAsync(3, Constants.TableNames.AppInstallSummaries, DeletionStepClass.PropTenantPk, sessionRowsOfTenant);
            await AddPkRkExactStepAsync(4, Constants.TableNames.VulnerabilityReports, partitionKey: compositeSessionPk, rowKey: "report");
            await AddPkRkExactStepAsync(5, Constants.TableNames.DeviceSnapshot, partitionKey: tenantId, rowKey: sessionId);
            await AddPkRkExactStepAsync(6, Constants.TableNames.EventSessionIndex, partitionKey: tenantId, rowKey: sessionId);
            await AddQueryStepAsync(7, Constants.TableNames.Signals, DeletionStepClass.PkBySession, sessionPartition);
            await AddQueryStepAsync(8, Constants.TableNames.DecisionTransitions, DeletionStepClass.PkBySession, sessionPartition);
            await AddQueryStepAsync(9, Constants.TableNames.EventTypeIndex, DeletionStepClass.DiscriminatorPkRkSuffix, tenantDiscriminators,
                entity => entity.RowKey != null && entity.RowKey.EndsWith(sessionSuffix, StringComparison.Ordinal));
            await AddQueryStepAsync(10, Constants.TableNames.CveIndex, DeletionStepClass.DiscriminatorPkRkExact, tenantDiscriminators,
                entity => string.Equals(entity.RowKey, sessionId, StringComparison.Ordinal));

            // ---- Step 11: F1 time-attribution breakdown (PK=tenant, RK=sessionId; PR2). ----
            await AddPkRkExactStepAsync(11, Constants.TableNames.SessionTimeBreakdowns, partitionKey: tenantId, rowKey: sessionId);

            // ---- Steps 12-14: session annotations (PK=tenant, RK="{sessionId}_{lane}"). ----
            // Lanes are a closed set of 3, so exact-RK steps cover every possible row.
            var annotationOrder = 12;
            foreach (var lane in AnnotationLanes.All)
            {
                await AddPkRkExactStepAsync(annotationOrder++, Constants.TableNames.SessionAnnotations, partitionKey: tenantId, rowKey: $"{sessionId}_{lane}");
            }

            // ---- Steps 15 + 16: SoftwareInventory side-row (omit both for pre-side-row sessions). ----
            var contributionsRow = await _reader.GetEntityOrNullAsync(
                Constants.TableNames.SessionInventoryContributions, tenantId, sessionId, cancellationToken);
            if (contributionsRow != null)
            {
                var decrements = DecodeDecrementKeys(contributionsRow);
                await WriteStepAsync(writer, new DeletionStep
                {
                    Order = 15,
                    Step = DeletionStepNames.SoftwareInventoryDecrement,
                    Class = DeletionStepClass.Aggregate,
                    RowCount = decrements.Count,
                    Decrements = decrements,
                }, entity: null, cancellationToken);
                await WriteStepAsync(
                    writer, new DeletionStep { Order = 16, Table = Constants.TableNames.SessionInventoryContributions, Class = DeletionStepClass.PkRkExact },
                    contributionsRow, cancellationToken);
            }

            // ---- Step 17: sessionId → tenantId lookup row (PK=sessionId, RK="tenant"). ----
            // Deleted just before the tombstone so cross-tenant resolution keeps working for
            // as long as the session itself exists; absent for legacy sessions (0-row step).
            await AddPkRkExactStepAsync(17, Constants.TableNames.SessionTenantLookup, partitionKey: sessionId, rowKey: "tenant");

            // ---- Step 18: Tombstone (SessionsIndex first, then Sessions). ----
            await WriteTombstoneStepAsync(writer, order: 18, sessionsIndexRow, sessionRow, cancellationToken);

            // PreflightCounts derive from each step's RowCount, plus the AGGREGATE decrements length.
            return await writer.CompleteAsync(ComputePreflightCounts(manifest), cancellationToken);
        }

        // ============================================================ Step writers ============

        private static async Task WriteStepAsync(
            DeletionManifestJsonWriter writer, DeletionStep step, IAsyncEnumerable<TableEntity> entities,
            Func<TableEntity, bool>? isSessionRow, CancellationToken cancellationToken)
        {
            writer.BeginStep(step);
            await foreach (var entity in entities)
            {
                if (isSessionRow != null && !isSessionRow(entity)) continue;
                await writer.WriteRowAsync(TableEntityDumpConverter.MapEntityToDump(entity), cancellationToken);
            }
            await writer.EndStepAsync(cancellationToken);
        }

        private static async Task WriteStepAsync(
            DeletionManifestJsonWriter writer, DeletionStep step, TableEntity? entity, CancellationToken cancellationToken)
        {
            writer.BeginStep(step);
            if (entity != null) await writer.WriteRowAsync(TableEntityDumpConverter.MapEntityToDump(entity), cancellationToken);
            await writer.EndStepAsync(cancellationToken);
        }

        private static async Task WriteTombstoneStepAsync(
            DeletionManifestJsonWriter writer, int order, TableEntity? sessionsIndexRow, TableEntity? sessionRow,
            CancellationToken cancellationToken)
        {
            writer.BeginStep(new DeletionStep { Order = order, Step = DeletionStepNames.Tombstone, Class = DeletionStepClass.Final });
            // §5 PR4 mandates SessionsIndex deleted FIRST so UI listings drop the session before the canonical row goes.
            // The FINAL step mixes two tables while DeletionStep.Table stays null, so each row
            // carries its source table explicitly (DeletionTombstoneTables.Resolve falls back to
            // the RowKey-shape heuristic only for manifests written before the field existed).
            if (sessionsIndexRow != null)
            {
                var dump = TableEntityDumpConverter.MapEntityToDump(sessionsIndexRow);
                dump.Table = Constants.TableNames.SessionsIndex;
                await writer.WriteRowAsync(dump, cancellationToken);
            }
            if (sessionRow != null)
            {
                var dump = TableEntityDumpConverter.MapEntityToDump(sessionRow);
                dump.Table = Constants.TableNames.Sessions;
                await writer.WriteRowAsync(dump, cancellationToken);
            }
            await writer.EndStepAsync(cancellationToken);
        }

        // ============================================================ Mapping + helpers ========

        /// <summary>
        /// Locates the SessionsIndex row corresponding to the given Sessions row. Tries the
        /// direct (PartitionKey, RowKey) lookup first using <c>Sessions.IndexRowKey</c>; falls
        /// back to a partition-targeted scan on <c>PartitionKey eq {tenantId} and SessionId eq
        /// {sessionId}</c> when the IndexRowKey is missing or stale, so a partially-corrupted
        /// Sessions row can't strand a SessionsIndex orphan after cascade.
        /// </summary>
        private async Task<TableEntity?> ResolveSessionsIndexRowAsync(
            string tenantId, string sessionId, TableEntity sessionRow, CancellationToken cancellationToken)
        {
            var indexRowKey = sessionRow.GetString("IndexRowKey");
            if (!string.IsNullOrEmpty(indexRowKey))
            {
                var byKey = await _reader.GetSessionsIndexRowAsync(tenantId, indexRowKey!, cancellationToken);
                if (byKey != null) return byKey;
            }

            // Fallback: partition-targeted property scan. SessionsIndex stores SessionId as a
            // typed column on every row; a single match is expected.
            var safeTenantId = ODataSanitizer.EscapeValue(tenantId);
            var safeSessionId = ODataSanitizer.EscapeValue(sessionId);
            var filter = $"PartitionKey eq '{safeTenantId}' and SessionId eq '{safeSessionId}'";
            await foreach (var match in _reader.QueryAsync(Constants.TableNames.SessionsIndex, filter, cancellationToken))
            {
                return match;
            }
            return null;
        }

        // MapEntityToDump / ConvertToPropValue / ParseJson lifted to TableEntityDumpConverter
        // (Services/Tables) so the critical-table backup pipeline can share the exact same
        // EDM-typed row-dump representation. No behavior change.

        /// <summary>
        /// Decodes the side-row's <c>SoftwareKeysJson</c> (raw JSON or gzip+Base64 per §17.7) into
        /// the canonical <see cref="DeletionDecrementKey"/> list. Sorted deterministically by
        /// (Vendor, Name, Version) so the manifest is byte-stable across builds with identical input.
        /// </summary>
        private List<DeletionDecrementKey> DecodeDecrementKeys(TableEntity contributionsRow)
        {
            var rawJson = contributionsRow.GetString("SoftwareKeysJson") ?? string.Empty;
            var isCompressed = contributionsRow.GetBoolean("IsCompressed") ?? false;
            if (string.IsNullOrEmpty(rawJson))
            {
                return new List<DeletionDecrementKey>();
            }

            string decoded;
            if (isCompressed)
            {
                try
                {
                    var gz = Convert.FromBase64String(rawJson);
                    using var input = new MemoryStream(gz);
                    using var gunzip = new GZipStream(input, CompressionMode.Decompress);
                    using var output = new MemoryStream();
                    gunzip.CopyTo(output);
                    decoded = Encoding.UTF8.GetString(output.ToArray());
                }
                catch (Exception ex)
                {
                    throw new InvalidDataException(
                        $"SessionInventoryContributions row for tenant {contributionsRow.PartitionKey} session {contributionsRow.RowKey} " +
                        "is marked IsCompressed=true but SoftwareKeysJson does not decode as Base64+gzip", ex);
                }
            }
            else
            {
                decoded = rawJson;
            }

            List<DeletionDecrementKey> keys;
            try
            {
                keys = JsonSerializer.Deserialize<List<DeletionDecrementKey>>(decoded, DeletionManifestJson.SerializerOptions)
                       ?? new List<DeletionDecrementKey>();
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException(
                    $"SessionInventoryContributions.SoftwareKeysJson for tenant {contributionsRow.PartitionKey} session {contributionsRow.RowKey} " +
                    "is not valid JSON for List<DeletionDecrementKey>", ex);
            }

            return keys
                .OrderBy(k => k.Vendor, StringComparer.Ordinal)
                .ThenBy(k => k.Name, StringComparer.Ordinal)
                .ThenBy(k => k.Version, StringComparer.Ordinal)
                .ToList();
        }

        private static Dictionary<string, int> ComputePreflightCounts(DeletionManifest manifest)
        {
            // Convention: well-known camelCase keys per the §3 "preflightCounts" example.
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var step in manifest.Steps)
            {
                if (step.Class == DeletionStepClass.Final) continue; // Tombstone is not a "count" entry
                if (step.Class == DeletionStepClass.Aggregate)
                {
                    counts["softwareInventoryDecrement"] = step.Decrements?.Count ?? 0;
                    continue;
                }
                if (string.IsNullOrEmpty(step.Table)) continue;
                // Sum, don't overwrite: SessionAnnotations emits one step per lane on the same table.
                var key = CamelCase(step.Table!);
                counts[key] = counts.TryGetValue(key, out var existing) ? existing + step.RowCount : step.RowCount;
            }
            return counts;
        }

        private static string CamelCase(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            return char.ToLowerInvariant(s[0]) + s.Substring(1);
        }

        private static string NewManifestId()
        {
            // ULID-shaped string: lex-sortable timestamp prefix + random tail. PR1 doesn't need a
            // strict ULID library; the producer (PR3) will revisit if downstream consumers require
            // monotonic ordering across producers.
            var ticks = DateTime.UtcNow.Ticks;
            var prefix = ticks.ToString("X16");
            var tail = Guid.NewGuid().ToString("N").Substring(0, 16).ToUpperInvariant();
            return prefix + "_" + tail;
        }
    }
}
