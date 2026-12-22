using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Shared.Pagination;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.Pagination
{
    /// <summary>Reads one store page: at most <paramref name="maxRows"/> rows from <paramref name="token"/> (null = the start).</summary>
    public delegate Task<(IReadOnlyList<TableEntity> Rows, string? NextToken)> StorePageReader(string? token, int maxRows);

    /// <summary>
    /// Picks the rows of one chunk that belong on the result page, in ascending row order. Rows of a chunk
    /// are in store order; a selector may read further storage for a whole chunk at once.
    /// <paramref name="want"/> is how many hits the page still takes, the look-ahead included. The scan never
    /// looks past that hit, so a selector that pays per candidate (a point read) may stop once it holds
    /// <paramref name="want"/> hits; it never skips a row before its last hit.
    /// </summary>
    public delegate ValueTask<IReadOnlyList<ScanHit<T>>> ChunkSelector<T>(IReadOnlyList<TableEntity> rows, int want);

    /// <summary>One accepted row: its index in the chunk handed to the selector, and the item it became.</summary>
    public readonly record struct ScanHit<T>(int RowIndex, T Item);

    public sealed class FilledPageScanOptions
    {
        /// <summary>Items per page — the wire <c>pageSize</c>.</summary>
        public int PageSize { get; init; }

        /// <summary>Rows one call may look at before it returns what it has (checked between store pages).</summary>
        public int MaxExaminedRows { get; init; }

        /// <summary>Wall-clock budget of one call (checked between store pages).</summary>
        public TimeSpan Budget { get; init; }

        /// <summary>Rows one call of a list route looks at, at most, before it returns what it holds (no free text).</summary>
        public const int ListMaxExaminedRows = 5000;

        /// <summary>
        /// A free-text call looks at up to this many rows per requested item: the portal's search box asks for
        /// 100 items and follows the nextLink itself, so its depth per call stays the ten store pages it had
        /// before the page was filled.
        /// </summary>
        public const int FreeTextExaminedRowsPerItem = 10;

        /// <summary>Wall clock of one call of a list route, checked between store pages.</summary>
        public static readonly TimeSpan ListBudget = TimeSpan.FromSeconds(8);

        /// <summary>The budget of one call of a list route whose page is filled by a scan.</summary>
        public static FilledPageScanOptions ForList(int pageSize, bool freeText) => new()
        {
            PageSize = pageSize,
            MaxExaminedRows = freeText ? FreeTextExaminedRowsPerItem * pageSize : ListMaxExaminedRows,
            Budget = ListBudget,
        };
    }

    public sealed class FilledPageScanResult<T>
    {
        public required IReadOnlyList<T> Items { get; init; }

        /// <summary>Encoded <see cref="ScanCursor"/> for the next call; null when the store is drained.</summary>
        public string? Cursor { get; init; }

        /// <summary>True when a budget ended the call before the page was full; <see cref="Cursor"/> is then set.</summary>
        public bool Partial { get; init; }

        public required ScanStats Stats { get; init; }

        public RawPage<T> ToRawPage() => new(Items, Cursor, Partial, Stats);
    }

    /// <summary>
    /// Fills a result page from a table scan whose rows are filtered after they are read (a client-side
    /// predicate, a free-text match, the opt-out of a tenant). A store page is not a result page: the scan
    /// reads store pages of its own size, keeps the rows the selector accepts, and stops when it holds
    /// <see cref="FilledPageScanOptions.PageSize"/> items plus one more.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The one extra hit is the look-ahead: a cursor is returned only when another item exists, so a
    /// caller never pays for an empty last page. The cursor names the store page the look-ahead hit sits
    /// in and the key of that hit; the next call reads that store page again and skips every row before
    /// the key. The page may stop in the middle of a store page that way, and no row is delivered twice
    /// or skipped, also when the store page comes back with other boundaries on the second read.
    /// </para>
    /// <para>
    /// A budget (rows looked at, wall clock) ends a call between store pages. The page then returns what
    /// it holds, marked <see cref="FilledPageScanResult{T}.Partial"/> when it is not full, with a cursor
    /// behind the last row looked at. Every call reads at least one store page, so a walk always ends.
    /// </para>
    /// <para>
    /// Keys are compared ordinally, which is the store's order for the ASCII keys of the tables scanned
    /// here (tenant GUIDs, digits, underscores).
    /// </para>
    /// <para>
    /// A reader that can continue after any row hands in <c>resumeAfter</c>, the token behind a row. Its look-ahead
    /// row is read along with the page instead of by a read of its own (a merge over the tenants pays one query per
    /// tenant for each read), and the cursor is the token behind the row before the look-ahead hit, without a key.
    /// </para>
    /// </remarks>
    public static class FilledPageScan
    {
        /// <summary>The <see cref="StorePageReader"/> of an OData query on one table (null filter: every row).</summary>
        public static StorePageReader TableReader(TableClient table, string? filter)
            => (token, maxRows) => AzureTablesPaginator.FetchPageAsync<TableEntity>(
                client: table, filter: filter, pageSize: maxRows, continuation: token);

        /// <summary>The <see cref="ChunkSelector{T}"/> for a selection that needs nothing but the row: null drops it.</summary>
        public static ChunkSelector<T> PerRow<T>(Func<TableEntity, T?> pick) where T : class
            => (rows, want) =>
            {
                var hits = new List<ScanHit<T>>();
                for (var i = 0; i < rows.Count && hits.Count < want; i++)
                {
                    var item = pick(rows[i]);
                    if (item != null) hits.Add(new ScanHit<T>(i, item));
                }
                return new ValueTask<IReadOnlyList<ScanHit<T>>>(hits);
            };

        public static async Task<FilledPageScanResult<T>> RunAsync<T>(
            StorePageReader read,
            ChunkSelector<T> select,
            string? cursor,
            FilledPageScanOptions options,
            Func<DateTime>? utcNow = null,
            Func<TableEntity, string>? resumeAfter = null)
        {
            ArgumentNullException.ThrowIfNull(read);
            ArgumentNullException.ThrowIfNull(select);
            ArgumentNullException.ThrowIfNull(options);
            if (options.PageSize < 1) throw new ArgumentOutOfRangeException(nameof(options), "PageSize must be >= 1");
            if (options.MaxExaminedRows < 1) throw new ArgumentOutOfRangeException(nameof(options), "MaxExaminedRows must be >= 1");
            if (options.Budget <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), "Budget must be positive");

            ScanCursor? start = null;
            if (cursor != null && !ScanCursor.TryDecode(cursor, out start))
                throw new ArgumentException("Not a scan cursor; the caller accepts only scan cursors for this scan.", nameof(cursor));

            var now = utcNow ?? (() => DateTime.UtcNow);
            var startedAt = now();
            var deadline = startedAt + options.Budget;

            var token = start?.StoreToken;
            var fromPk = start?.FromPartitionKey;
            var fromRk = start?.FromRowKey;
            var rowsBeforeFrom = start?.RowsBefore ?? 0;

            var items = new List<T>(Math.Min(options.PageSize, AzureTablesPaginator.MaxServerPageSize));
            var examined = 0;
            var hitCount = 0;
            var storePages = 0;

            while (true)
            {
                // A read sized for the items still missing ends where the page fills, so the look-ahead
                // starts a store page of its own and the next call resumes at a fresh store token instead
                // of reading the rows of this page again.
                // A reader that resumes after any row has no such second read to avoid: it takes the look-ahead along.
                var want = items.Count < options.PageSize
                    ? options.PageSize - items.Count + (resumeAfter == null ? 0 : 1)
                    : 1;
                var size = StorePageSize(want, hitCount, examined, rowsBeforeFrom, options.MaxExaminedRows - examined,
                    resumeAfter == null ? AzureTablesPaginator.MaxServerPageSize : AzureTablesPaginator.MaxServerPageSize + 1);
                rowsBeforeFrom = 0;

                var pageToken = token;
                var (rows, nextToken) = await read(pageToken, size).ConfigureAwait(false);
                storePages++;

                // Rows before the resume key were looked at by the call that made the cursor.
                var skip = 0;
                if (fromPk != null)
                {
                    while (skip < rows.Count && CompareKey(rows[skip], fromPk, fromRk!) < 0) skip++;
                    if (skip < rows.Count) fromPk = fromRk = null;
                }

                var chunk = skip == 0 ? rows : Slice(rows, skip);
                examined += chunk.Count;
                if (chunk.Count > 0)
                {
                    var hits = await select(chunk, options.PageSize - items.Count + 1).ConfigureAwait(false);
                    var previous = -1;
                    foreach (var hit in hits)
                    {
                        if (hit.RowIndex <= previous || hit.RowIndex >= chunk.Count)
                            throw new InvalidOperationException("A chunk selector returned hits out of row order.");
                        previous = hit.RowIndex;
                        hitCount++;

                        if (items.Count < options.PageSize)
                        {
                            items.Add(hit.Item);
                            continue;
                        }

                        // Look-ahead hit: the page is full and one more item exists. The next call starts at it.
                        var row = chunk[hit.RowIndex];
                        var next = resumeAfter == null
                            ? new ScanCursor(pageToken, row.PartitionKey, row.RowKey, skip + hit.RowIndex)
                            : new ScanCursor(hit.RowIndex == 0 ? pageToken : resumeAfter(chunk[hit.RowIndex - 1]), null, null, RowsBefore: 0);
                        return Result(items, next.Encode(), partial: false, stopReason: null);
                    }
                }

                token = string.IsNullOrEmpty(nextToken) ? null : nextToken;
                if (token == null)
                    return Result(items, nextCursor: null, partial: false, stopReason: null);

                string? stop = examined >= options.MaxExaminedRows ? "rows"
                    : now() >= deadline ? "time"
                    : null;
                if (stop != null)
                {
                    // A resume key not reached yet stays in the cursor: the rows up to it were looked at before.
                    var next = new ScanCursor(token, fromPk, fromRk, RowsBefore: 0);
                    return Result(items, next.Encode(), partial: items.Count < options.PageSize, stopReason: stop);
                }
            }

            FilledPageScanResult<T> Result(List<T> pageItems, string? nextCursor, bool partial, string? stopReason)
                => new()
                {
                    Items = pageItems,
                    Cursor = nextCursor,
                    Partial = partial,
                    Stats = new ScanStats(examined, storePages, (long)(now() - startedAt).TotalMilliseconds, stopReason),
                };
        }

        /// <summary>
        /// Rows to ask the store for: enough for the <paramref name="want"/> hits still missing at the hit
        /// rate seen so far, plus the rows in front of a resume key, within the rows budget and
        /// <paramref name="maxRows"/>: the store's page limit, one more where the look-ahead is read along, so that
        /// the largest page still takes one read. The first read assumes every row is a hit; a scan without any hit
        /// yet asks for the most rows per round trip.
        /// </summary>
        internal static int StorePageSize(
            int want, int hits, int examined, int rowsBeforeFrom, int rowsLeft, int maxRows = AzureTablesPaginator.MaxServerPageSize)
        {
            long rows = examined == 0 ? want
                : hits == 0 ? maxRows
                : (long)Math.Ceiling(want * (double)examined / hits);
            rows = Math.Min(rows, Math.Max(1, rowsLeft)) + rowsBeforeFrom;
            return (int)Math.Clamp(rows, 1, maxRows);
        }

        private static int CompareKey(TableEntity row, string partitionKey, string rowKey)
        {
            var byPartition = string.CompareOrdinal(row.PartitionKey, partitionKey);
            return byPartition != 0 ? byPartition : string.CompareOrdinal(row.RowKey, rowKey);
        }

        private static IReadOnlyList<TableEntity> Slice(IReadOnlyList<TableEntity> rows, int from)
        {
            var slice = new TableEntity[rows.Count - from];
            for (var i = from; i < rows.Count; i++) slice[i - from] = rows[i];
            return slice;
        }
    }

    /// <summary>
    /// Position of a <see cref="FilledPageScan"/> between calls: the store token of the page to read
    /// first, the key of the first row to look at in it (null: every row), and how many rows of that
    /// page came before the key (so the second read asks for enough rows to reach it in one trip).
    /// Travels as the inner token of a signed <see cref="ContinuationToken"/>.
    /// </summary>
    public sealed record ScanCursor(string? StoreToken, string? FromPartitionKey, string? FromRowKey, int RowsBefore)
    {
        private const string Prefix = "scan1:";

        public string Encode() => Prefix + JsonSerializer.Serialize(
            new Wire { T = StoreToken, Pk = FromPartitionKey, Rk = FromRowKey, N = RowsBefore == 0 ? null : RowsBefore },
            WireOptions);

        /// <summary>
        /// Verifies a signed wire continuation of a scan and hands back its cursor. A token whose inner value is
        /// not a scan cursor comes from the pagination before the pages were filled and is refused as
        /// <c>legacy_cursor</c>: the caller starts again at the first page. So is, for a scan that
        /// <paramref name="mergesTenants"/>, a cursor whose store token is not a watermark: it was minted when that
        /// scan still read tenant after tenant, and the merge would take it for the end of the list.
        /// </summary>
        public static bool TryAcceptContinuation(
            string raw, string callerTenantId, string fingerprint, out string cursor, out string? rejectReason, bool mergesTenants = false)
        {
            if (!ContinuationToken.TryDecode(raw, callerTenantId, fingerprint, out cursor, out rejectReason))
                return false;
            if (TryDecode(cursor, out var scan)
                && (!mergesTenants || (scan!.FromPartitionKey == null && PerPartitionFanOutMerge.DecodeWatermark(scan.StoreToken) != null)))
                return true;
            cursor = string.Empty;
            rejectReason = "legacy_cursor";
            return false;
        }

        /// <summary>False for anything this class did not encode, a store token of the former pagination among it.</summary>
        public static bool TryDecode(string? raw, out ScanCursor? cursor)
        {
            cursor = null;
            if (raw == null || !raw.StartsWith(Prefix, StringComparison.Ordinal)) return false;

            Wire? wire;
            try
            {
                wire = JsonSerializer.Deserialize<Wire>(raw.AsSpan(Prefix.Length), WireOptions);
            }
            catch (JsonException)
            {
                return false;
            }

            if (wire == null) return false;
            if ((wire.Pk == null) != (wire.Rk == null)) return false;
            if (wire.T != null && wire.T.Length == 0) return false;
            var rowsBefore = wire.N ?? 0;
            if (rowsBefore < 0 || rowsBefore >= AzureTablesPaginator.MaxServerPageSize) return false;

            cursor = new ScanCursor(wire.T, wire.Pk, wire.Rk, rowsBefore);
            return true;
        }

        private static readonly JsonSerializerOptions WireOptions = new()
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        private sealed class Wire
        {
            [JsonPropertyName("t")] public string? T { get; set; }
            [JsonPropertyName("pk")] public string? Pk { get; set; }
            [JsonPropertyName("rk")] public string? Rk { get; set; }
            [JsonPropertyName("n")] public int? N { get; set; }
        }
    }
}
