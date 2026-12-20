using System;
using System.Collections.Generic;

namespace AutopilotMonitor.Shared.Pagination
{
    /// <summary>
    /// Repository-layer page envelope. Carries the underlying store's opaque
    /// continuation token (e.g. an Azure-Tables continuation) for the function
    /// layer to wrap with tenant + filter binding via
    /// <see cref="ContinuationToken"/>.
    /// </summary>
    public sealed class RawPage<T>
    {
        public IReadOnlyList<T> Items { get; }
        public string? NextRawToken { get; }

        /// <summary>
        /// True when a scan budget ended the page before it held a full page of items. Nothing is
        /// missing up to the cursor: <see cref="NextRawToken"/> continues exactly where the scan stopped.
        /// </summary>
        public bool Partial { get; }

        /// <summary>What the scan behind the page read; null for a page that no scan filled.</summary>
        public ScanStats? Scan { get; }

        public RawPage(IReadOnlyList<T> items, string? nextRawToken)
            : this(items, nextRawToken, partial: false, scan: null)
        {
        }

        public RawPage(IReadOnlyList<T> items, string? nextRawToken, bool partial, ScanStats? scan)
        {
            Items = items ?? throw new ArgumentNullException(nameof(items));
            NextRawToken = nextRawToken;
            Partial = partial;
            Scan = scan;
        }

        /// <summary>The same page with other items (a filter applied after the read); cursor and scan facts stay.</summary>
        public RawPage<T> WithItems(IReadOnlyList<T> items) => new RawPage<T>(items, NextRawToken, Partial, Scan);

        public static RawPage<T> Empty { get; } = new RawPage<T>(Array.Empty<T>(), null);
    }

    /// <summary>Facts of one filled-page scan, for the operator signal of a page that a budget ended.</summary>
    public sealed class ScanStats
    {
        public ScanStats(int examinedRows, int storePages, long elapsedMs, string? stopReason)
        {
            ExaminedRows = examinedRows;
            StorePages = storePages;
            ElapsedMs = elapsedMs;
            StopReason = stopReason;
        }

        /// <summary>Rows the scan looked at (rows behind the resume point are not counted).</summary>
        public int ExaminedRows { get; }

        /// <summary>Store round trips of the scan.</summary>
        public int StorePages { get; }

        public long ElapsedMs { get; }

        /// <summary>"rows" or "time" when a budget ended the scan; null when the page filled or the store was drained.</summary>
        public string? StopReason { get; }
    }
}
