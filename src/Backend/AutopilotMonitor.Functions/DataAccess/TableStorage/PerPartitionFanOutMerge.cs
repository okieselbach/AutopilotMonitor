using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Pagination;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Shared.Pagination;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.DataAccess.TableStorage
{
    /// <summary>
    /// Newest-first paging across the partitions of one table: global ops events (categories as
    /// partitions) and the global audit log (tenants as partitions). Azure Tables pages a
    /// cross-partition query in (PK asc, RK asc) order, which would surface one partition at a time,
    /// so every page runs one PartitionKey query per partition and merges the results.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Invariant: every partition uses the same reverse-tick RowKey scheme, so the global order is
    /// (RowKey asc, Partition asc) and that order is the display order. The merge sorts by exactly
    /// that key and never by a resolved timestamp column — a merge key that disagrees with the
    /// RowKey inside one partition would let the watermark skip rows.
    /// </para>
    /// <para>
    /// The continuation is the (RowKey, Partition) of the last returned row, so its size does not
    /// depend on the number of partitions. The earlier per-partition continuation map kept one entry
    /// for every partition with rows and outgrew the host's URL limit (HTTP 414) on the tenant
    /// fan-out.
    /// </para>
    /// <para>
    /// A page needs the first <c>pageSize + 1</c> rows after the watermark, the last one only to know that
    /// more exist. Any single partition may hold all of them, but with hundreds of partitions few hold more
    /// than a handful, so every partition is asked for a small first read and only those whose unread rows
    /// can still belong on the page are read on (<see cref="FirstReadLimit"/>).
    /// </para>
    /// <para>
    /// That limit is a row count, not an Azure page size: Azure Tables refuses <c>$top</c> above
    /// 1000, so a reader passes <c>AzureTablesPaginator.ServerPageSize(limit)</c> as
    /// <c>maxPerPage</c> and keeps reading across server pages until it has its limit.
    /// </para>
    /// </remarks>
    internal static class PerPartitionFanOutMerge
    {
        /// <summary>The (RowKey, Partition) of the last row a page returned.</summary>
        internal sealed record Watermark(string RowKey, string Partition);

        /// <summary>Lower RowKey bound of one partition's read.</summary>
        internal sealed record RowKeyBound(string RowKey, bool Inclusive)
        {
            public string ToODataClause() => $"RowKey {(Inclusive ? "ge" : "gt")} '{RowKey.Replace("'", "''")}'";
        }

        /// <summary>
        /// Delegate that reads up to <c>limit</c> rows of one partition, newest first (RowKey
        /// ascending), restricted by <c>bound</c> when it is set. It must return every matching row
        /// up to the limit — a short read is taken as "partition exhausted".
        /// </summary>
        internal delegate Task<List<(string RowKey, T Item)>> PartitionReader<T>(
            string partition, RowKeyBound? bound, int limit, CancellationToken cancellationToken);

        /// <summary>
        /// The rows of <paramref name="partition"/> that come strictly after the watermark in
        /// (RowKey, Partition) order. A partition that sorts after the watermark's partition may still
        /// hold rows with the watermark's own RowKey; one that sorts before (or is the same) may not.
        /// </summary>
        internal static RowKeyBound? BoundAfter(Watermark? watermark, string partition)
        {
            if (watermark == null) return null;
            var inclusive = string.CompareOrdinal(partition, watermark.Partition) > 0;
            return new RowKeyBound(watermark.RowKey, inclusive);
        }

        public static async Task<RawPage<T>> FetchPageAsync<T>(
            IEnumerable<string> partitions,
            int pageSize,
            string? continuation,
            PartitionReader<T> readPartition,
            CancellationToken cancellationToken = default)
        {
            if (pageSize < 1) throw new ArgumentOutOfRangeException(nameof(pageSize));

            Watermark? watermark = null;
            if (!string.IsNullOrEmpty(continuation))
            {
                watermark = DecodeWatermark(continuation);
                // The HMAC wrapper already rejected foreign tokens; one that passes it and still does
                // not decode was minted by an older deploy. End the list rather than restart it.
                if (watermark == null) return RawPage<T>.Empty;
            }

            var limit = pageSize + 1;
            var all = partitions as IReadOnlyCollection<string> ?? partitions.ToList();
            var firstRead = FirstReadLimit(limit, all.Count);
            var rows = await ReadAsync(all, partition => BoundAfter(watermark, partition), firstRead).ConfigureAwait(false);
            if (firstRead < limit)
            {
                var readOn = PartitionsToReadOn(rows.Select(r => (r.Partition, r.RowKey)), firstRead, limit);
                rows.AddRange(await ReadAsync(
                    readOn.Keys, partition => new RowKeyBound(readOn[partition], Inclusive: false), limit - firstRead).ConfigureAwait(false));
            }

            return Merge(rows, pageSize);

            Task<List<(string Partition, string RowKey, T Item)>> ReadAsync(
                IEnumerable<string> from, Func<string, RowKeyBound?> boundOf, int rowLimit)
                => BoundedFanOut.RunAsync(from, BoundedFanOut.CrossTenantConcurrency, async (partition, ct) =>
                {
                    var read = await readPartition(partition, boundOf(partition), rowLimit, ct).ConfigureAwait(false);
                    return read.Select(r => (Partition: partition, r.RowKey, r.Item)).ToList();
                }, cancellationToken);
        }

        /// <summary>Smallest first read: below it a second round trip costs more than the rows it saves.</summary>
        private const int MinFirstRead = 10;

        /// <summary>
        /// Rows the first read asks each partition for: four times its even share of the page, so that only a
        /// partition with far more than its share is read twice.
        /// </summary>
        internal static int FirstReadLimit(int limit, int partitionCount)
            => (int)Math.Min(limit, Math.Max(MinFirstRead, Math.Ceiling(4d * limit / Math.Max(1, partitionCount))));

        /// <summary>
        /// The partitions whose unread rows can still be among the first <paramref name="limit"/>, each with the
        /// RowKey it was read up to. A partition that returned fewer than <paramref name="firstRead"/> rows has no
        /// unread ones. The others are done when their last read row comes at or after the <paramref name="limit"/>th
        /// of all rows read: more rows can only move that place forward, never back.
        /// </summary>
        internal static IReadOnlyDictionary<string, string> PartitionsToReadOn(
            IEnumerable<(string Partition, string RowKey)> read, int firstRead, int limit)
        {
            var ordered = read
                .OrderBy(r => r.RowKey, StringComparer.Ordinal)
                .ThenBy(r => r.Partition, StringComparer.Ordinal)
                .ToList();
            var lastPlace = new Dictionary<string, (int Place, int Count, string RowKey)>(StringComparer.Ordinal);
            for (var i = 0; i < ordered.Count; i++)
            {
                var (partition, rowKey) = ordered[i];
                lastPlace[partition] = (i, lastPlace.TryGetValue(partition, out var seen) ? seen.Count + 1 : 1, rowKey);
            }
            return lastPlace
                .Where(p => p.Value.Count >= firstRead && p.Value.Place < limit - 1)
                .ToDictionary(p => p.Key, p => p.Value.RowKey, StringComparer.Ordinal);
        }

        /// <summary>
        /// The rows of <paramref name="partitions"/> as the store pages of a <see cref="FilledPageScan"/>, newest
        /// first across them. The token is the watermark, so the scan can continue after any row
        /// (<see cref="WatermarkOf"/>). <paramref name="filter"/> is the OData filter besides the partition and the
        /// position; <paramref name="select"/> names the columns to read (null: all).
        /// </summary>
        internal static StorePageReader TableReader(
            TableClient table, IReadOnlyCollection<string> partitions, string? filter, string[]? select = null)
            => async (token, maxRows) =>
            {
                var page = await FetchPageAsync<TableEntity>(partitions, maxRows, token, async (partition, bound, limit, ct) =>
                {
                    var clauses = new List<string> { $"PartitionKey eq '{ODataSanitizer.EscapeValue(partition)}'" };
                    if (!string.IsNullOrEmpty(filter)) clauses.Add(filter);
                    if (bound != null) clauses.Add(bound.ToODataClause());

                    var rows = new List<(string RowKey, TableEntity Item)>();
                    await foreach (var entity in table.QueryAsync<TableEntity>(
                        string.Join(" and ", clauses), AzureTablesPaginator.ServerPageSize(limit), select, ct).ConfigureAwait(false))
                    {
                        rows.Add((entity.RowKey, entity));
                        if (rows.Count >= limit) break;
                    }
                    return rows;
                }).ConfigureAwait(false);
                return (page.Items, page.NextRawToken);
            };

        /// <summary>The token that continues a <see cref="TableReader"/> after <paramref name="row"/>.</summary>
        internal static string WatermarkOf(TableEntity row) => EncodeWatermark(new Watermark(row.RowKey, row.PartitionKey));

        /// <summary>
        /// Pure merge step: orders the rows read from all partitions by (RowKey, Partition), returns
        /// the first <paramref name="pageSize"/> and a continuation when rows are left over.
        /// </summary>
        internal static RawPage<T> Merge<T>(IEnumerable<(string Partition, string RowKey, T Item)> rows, int pageSize)
        {
            var ordered = rows
                .OrderBy(r => r.RowKey, StringComparer.Ordinal)
                .ThenBy(r => r.Partition, StringComparer.Ordinal)
                .ToList();
            var page = ordered.Take(pageSize).ToList();

            string? next = null;
            if (ordered.Count > pageSize)
            {
                var last = page[page.Count - 1];
                next = EncodeWatermark(new Watermark(last.RowKey, last.Partition));
            }
            return new RawPage<T>(page.Select(r => r.Item).ToList(), next);
        }

        private const int WireFormatVersion = 3;

        public static string EncodeWatermark(Watermark watermark)
        {
            var json = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["v"] = WireFormatVersion,
                ["rk"] = watermark.RowKey,
                ["p"] = watermark.Partition,
            });
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
        }

        /// <summary>Decodes a watermark; null for anything that is not a v3 watermark.</summary>
        public static Watermark? DecodeWatermark(string? raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            try
            {
                using var doc = JsonDocument.Parse(Convert.FromBase64String(raw));
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;
                if (!root.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number
                    || !v.TryGetInt32(out var version) || version != WireFormatVersion)
                    return null;
                if (!root.TryGetProperty("rk", out var rk) || rk.ValueKind != JsonValueKind.String) return null;
                if (!root.TryGetProperty("p", out var p) || p.ValueKind != JsonValueKind.String) return null;

                var rowKey = rk.GetString();
                var partition = p.GetString();
                return string.IsNullOrEmpty(rowKey) || partition == null ? null : new Watermark(rowKey, partition);
            }
            catch (FormatException)
            {
                return null;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
