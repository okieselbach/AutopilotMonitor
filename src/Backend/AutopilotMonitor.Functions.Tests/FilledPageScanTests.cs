using AutopilotMonitor.Functions.Pagination;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Page and cursor semantics of the filled-page scan, against a store double that pages the way Azure Tables
/// does: in key order, never more rows than asked, sometimes fewer or none with a token, and a token that is
/// a position (rows written after it was handed out show up when they sort behind it). The invariants: a walk
/// delivers every hit exactly once in store order, every page but the last is full, the last page is never
/// empty, a budget ends a page early only with a cursor that continues it, and a resumed call does not read
/// the rows of the previous page again.
/// </summary>
public class FilledPageScanTests
{
    private const string Pk = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";

    /// <summary>Azure-Tables-like store: rows sorted by key; the token names the key of the next row.</summary>
    private sealed class Store
    {
        private readonly List<TableEntity> _rows = new();

        public List<(string? Token, int MaxRows, int Returned)> Reads { get; } = new();

        /// <summary>Most rows the "server" returns on read number N (null: as many as asked).</summary>
        public Func<int, int?> Cap { get; set; } = _ => null;

        /// <summary>Read numbers that return no rows but a token to the same position (a partition boundary).</summary>
        public HashSet<int> EmptyReads { get; } = new();

        public Store Add(string pk, string rk, bool hit)
        {
            var row = new TableEntity(pk, rk) { ["Hit"] = hit };
            var at = _rows.FindIndex(r => Compare(r, pk, rk) > 0);
            _rows.Insert(at < 0 ? _rows.Count : at, row);
            return this;
        }

        public Store Remove(string pk, string rk)
        {
            Assert.Equal(1, _rows.RemoveAll(r => r.PartitionKey == pk && r.RowKey == rk));
            return this;
        }

        public IEnumerable<string> Hits => _rows.Where(r => r.GetBoolean("Hit") == true).Select(Id);

        /// <summary>Most rows a caller may ask for: the server's own limit, one more where a merge reads the look-ahead along.</summary>
        public int MaxRows { get; init; } = AzureTablesPaginator.MaxServerPageSize;

        public Task<(IReadOnlyList<TableEntity> Rows, string? NextToken)> Read(string? token, int maxRows)
        {
            Assert.InRange(maxRows, 1, MaxRows);
            var call = Reads.Count;
            var start = token == null ? 0 : FirstAtOrAfter(token);
            if (EmptyReads.Contains(call))
            {
                Reads.Add((token, maxRows, 0));
                return Task.FromResult<(IReadOnlyList<TableEntity>, string?)>(
                    (Array.Empty<TableEntity>(), start < _rows.Count ? TokenOf(_rows[start]) : null));
            }

            var take = Math.Min(maxRows, Cap(call) ?? int.MaxValue);
            var rows = _rows.Skip(start).Take(take).ToList();
            var end = start + rows.Count;
            Reads.Add((token, maxRows, rows.Count));
            return Task.FromResult<(IReadOnlyList<TableEntity>, string?)>((rows, end < _rows.Count ? TokenOf(_rows[end]) : null));
        }

        private int FirstAtOrAfter(string token)
        {
            var parts = token.Split('|');
            var at = _rows.FindIndex(r => Compare(r, parts[0], parts[1]) >= 0);
            return at < 0 ? _rows.Count : at;
        }

        private static string TokenOf(TableEntity row) => row.PartitionKey + "|" + row.RowKey;

        private static int Compare(TableEntity row, string pk, string rk)
        {
            var byPartition = string.CompareOrdinal(row.PartitionKey, pk);
            return byPartition != 0 ? byPartition : string.CompareOrdinal(row.RowKey, rk);
        }
    }

    private static string Id(TableEntity row) => row.PartitionKey[..2] + "/" + row.RowKey;

    private static readonly ChunkSelector<string> Hits = FilledPageScan.PerRow<string>(r => r.GetBoolean("Hit") == true ? Id(r) : null);

    private static FilledPageScanOptions Options(int pageSize, int maxRows = 5000, int budgetSeconds = 600)
        => new() { PageSize = pageSize, MaxExaminedRows = maxRows, Budget = TimeSpan.FromSeconds(budgetSeconds) };

    /// <summary>Clock that returns the scripted seconds in order and holds the last one afterwards.</summary>
    private static Func<DateTime> Clock(params int[] seconds)
    {
        var queue = new Queue<int>(seconds);
        var last = seconds[^1];
        var epoch = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        return () => epoch.AddSeconds(queue.Count > 0 ? queue.Dequeue() : last);
    }

    private static string Rk(int i) => i.ToString("D4");

    private static async Task<List<FilledPageScanResult<string>>> WalkAsync(
        Store store, FilledPageScanOptions options, string? cursor = null, Func<DateTime>? clock = null)
    {
        var pages = new List<FilledPageScanResult<string>>();
        do
        {
            var page = await FilledPageScan.RunAsync(store.Read, Hits, cursor, options, clock);
            pages.Add(page);
            cursor = page.Cursor;
            Assert.True(pages.Count < 10_000, "the walk does not end");
        }
        while (cursor != null);
        return pages;
    }

    // ── the walk ─────────────────────────────────────────────────────────────

    public static TheoryData<int, int> Walks()
    {
        var data = new TheoryData<int, int>();
        foreach (var pageSize in new[] { 1, 2, 3, 7, 16, 50 })
            foreach (var seed in new[] { 1, 2, 3 })
                data.Add(pageSize, seed);
        return data;
    }

    [Theory]
    [MemberData(nameof(Walks))]
    public async Task Every_hit_arrives_once_in_store_order_on_full_pages(int pageSize, int seed)
    {
        // Three partitions, hits scattered, the server cutting its pages short at random.
        var random = new Random(seed);
        var store = new Store { Cap = _ => random.Next(1, 9) };
        foreach (var partition in new[] { "a1", "b2", "c3" })
            for (var i = 0; i < 40; i++)
                store.Add(partition + Pk[2..], Rk(i), hit: random.NextDouble() < 0.3);
        var expected = store.Hits.ToList();
        Assert.NotEmpty(expected);

        var pages = await WalkAsync(store, Options(pageSize));

        Assert.Equal(expected, pages.SelectMany(p => p.Items));
        Assert.All(pages.SkipLast(1), p => Assert.Equal(pageSize, p.Items.Count));
        Assert.NotEmpty(pages[^1].Items);
        Assert.All(pages, p => Assert.False(p.Partial));
    }

    [Fact]
    public async Task A_store_without_hits_gives_one_empty_page_and_no_cursor()
    {
        var store = new Store();
        for (var i = 0; i < 30; i++) store.Add(Pk, Rk(i), hit: false);

        var page = Assert.Single(await WalkAsync(store, Options(5)));

        Assert.Empty(page.Items);
        Assert.Null(page.Cursor);
        Assert.False(page.Partial);
    }

    /// <summary>The last hit fills the page and only misses follow: the look-ahead finds none, so no cursor.</summary>
    [Fact]
    public async Task A_last_hit_on_the_page_boundary_gives_no_cursor()
    {
        var store = new Store();
        for (var i = 0; i < 15; i++) store.Add(Pk, Rk(i), hit: i < 10);

        var pages = await WalkAsync(store, Options(5));

        Assert.Equal(2, pages.Count);
        Assert.NotNull(pages[0].Cursor);
        Assert.Null(pages[1].Cursor);
        Assert.Equal(5, pages[1].Items.Count);
    }

    [Fact]
    public async Task Empty_store_pages_with_a_token_are_followed()
    {
        var store = new Store { Cap = _ => 3 };
        store.EmptyReads.UnionWith(new[] { 0, 2, 3 });
        for (var i = 0; i < 12; i++) store.Add(Pk, Rk(i), hit: i % 2 == 0);

        var pages = await WalkAsync(store, Options(4));

        Assert.Equal(store.Hits, pages.SelectMany(p => p.Items));
    }

    // ── the cursor ───────────────────────────────────────────────────────────

    /// <summary>
    /// A read sized for the missing items ends where the page fills, so with dense hits every call reads the
    /// page plus the one look-ahead row and nothing of the page before it.
    /// </summary>
    [Fact]
    public async Task A_resumed_call_does_not_read_the_previous_page_again()
    {
        var store = new Store();
        for (var i = 0; i < 200; i++) store.Add(Pk, Rk(i), hit: true);

        string? cursor = null;
        var calls = 0;
        do
        {
            var before = store.Reads.Count;
            var page = await FilledPageScan.RunAsync(store.Read, Hits, cursor, Options(50));
            calls++;
            var rowsRead = store.Reads.Skip(before).Sum(r => r.Returned);
            Assert.Equal(50, page.Items.Count);
            Assert.InRange(rowsRead, 50, 51);
            cursor = page.Cursor;
        }
        while (cursor != null);

        Assert.Equal(4, calls);
    }

    /// <summary>
    /// A sparse start makes the second read large; it holds more hits than the page needs, so the page ends
    /// inside that store page: rows 0000..0003 bring one hit, the read of 0004..0015 fills the page at 0006
    /// and finds the look-ahead at 0007, three rows into the store page.
    /// </summary>
    private static async Task<(Store Store, FilledPageScanResult<string> First, ScanCursor Resume)> EndedInsideAStorePageAsync()
    {
        var store = new Store();
        for (var i = 0; i < 40; i++) store.Add(Pk, Rk(i), hit: i == 0 || i >= 4);

        var first = await FilledPageScan.RunAsync(store.Read, Hits, null, Options(4));

        Assert.Equal(new[] { "6a/0000", "6a/0004", "6a/0005", "6a/0006" }, first.Items);
        Assert.True(ScanCursor.TryDecode(first.Cursor, out var resume));
        Assert.Equal(Rk(7), resume!.FromRowKey);
        Assert.Equal(3, resume.RowsBefore);
        return (store, first, resume);
    }

    [Fact]
    public async Task A_page_that_ends_inside_a_store_page_resumes_behind_its_last_item_in_one_read()
    {
        var (store, first, resume) = await EndedInsideAStorePageAsync();
        var readsBefore = store.Reads.Count;

        var second = await FilledPageScan.RunAsync(store.Read, Hits, first.Cursor, Options(4));

        Assert.Equal(new[] { "6a/0007", "6a/0008", "6a/0009", "6a/0010" }, second.Items);
        // One read from the store page's token reaches past the three rows in front of the resume key.
        Assert.Equal(resume.StoreToken, store.Reads[readsBefore].Token);
        Assert.Equal(resume.RowsBefore + 4, store.Reads[readsBefore].Returned);
    }

    /// <summary>
    /// Rows written between the store page's token and the resume key sort behind the cursor: the scan had
    /// passed that position, so they are not delivered. The skip goes by key, not by the three rows counted
    /// when the cursor was made, so the new row does not push an old one onto the page a second time.
    /// </summary>
    [Fact]
    public async Task A_row_written_behind_the_cursor_is_not_delivered_and_one_ahead_of_it_is()
    {
        var (store, first, _) = await EndedInsideAStorePageAsync();
        store.Add(Pk, Rk(6) + "x", hit: true);
        store.Add(Pk, Rk(7) + "x", hit: true);

        var rest = await WalkAsync(store, Options(4), first.Cursor);
        var all = first.Items.Concat(rest.SelectMany(p => p.Items)).ToList();

        Assert.DoesNotContain("6a/0006x", all);
        Assert.Equal(new[] { "6a/0007", "6a/0007x", "6a/0008" }, rest[0].Items.Take(3));
        Assert.Equal(all.Distinct().Count(), all.Count);
        Assert.Equal(all.Order(StringComparer.Ordinal), all);
    }

    [Fact]
    public async Task The_row_the_cursor_names_may_be_gone()
    {
        var (store, first, _) = await EndedInsideAStorePageAsync();
        store.Remove(Pk, Rk(7));

        var rest = await WalkAsync(store, Options(4), first.Cursor);

        Assert.Equal(
            Enumerable.Range(0, 40).Where(i => i == 0 || (i >= 4 && i != 7)).Select(i => "6a/" + Rk(i)),
            first.Items.Concat(rest.SelectMany(p => p.Items)));
    }

    /// <summary>
    /// The resume key is compared by partition first: when the row it names is gone and was the last of its
    /// tenant, the rows of the next tenant sort after it even where their row keys are smaller.
    /// </summary>
    [Fact]
    public async Task A_cursor_at_the_end_of_a_partition_resumes_in_the_next_one()
    {
        var store = new Store();
        foreach (var partition in new[] { "a1" + Pk[2..], "b2" + Pk[2..] })
            for (var i = 0; i < 6; i++) store.Add(partition, Rk(i), hit: true);
        var first = "a1" + Pk[2..];
        var cursor = new ScanCursor(first + "|" + Rk(3), first, Rk(5), RowsBefore: 2).Encode();
        store.Remove(first, Rk(5));

        var rest = await WalkAsync(store, Options(4), cursor);

        Assert.Equal(Enumerable.Range(0, 6).Select(i => "b2/" + Rk(i)), rest.SelectMany(p => p.Items));
    }

    // ── the budget ───────────────────────────────────────────────────────────

    [Fact]
    public async Task The_rows_budget_ends_a_sparse_page_as_partial_and_the_cursor_continues_it()
    {
        var store = new Store();
        for (var i = 0; i < 100; i++) store.Add(Pk, Rk(i), hit: i is 10 or 50 or 90);

        var pages = await WalkAsync(store, Options(pageSize: 2, maxRows: 30));

        Assert.Equal(new[] { "6a/0010", "6a/0050", "6a/0090" }, pages.SelectMany(p => p.Items));
        var first = pages[0];
        Assert.True(first.Partial);
        Assert.Equal("rows", first.Stats.StopReason);
        Assert.Equal(new[] { "6a/0010" }, first.Items);
        Assert.NotNull(first.Cursor);
        Assert.All(pages, p => Assert.True(p.Partial == (p.Items.Count < 2 && p.Cursor != null)));
    }

    /// <summary>
    /// The page is full and only the look-ahead runs out of rows: the page did not end early, so it is not
    /// partial, and the cursor still continues the walk behind the last row looked at.
    /// </summary>
    [Fact]
    public async Task A_full_page_whose_look_ahead_runs_out_of_budget_is_not_partial()
    {
        var store = new Store();
        for (var i = 0; i < 100; i++) store.Add(Pk, Rk(i), hit: i is 0 or 1 or 90);

        var first = await FilledPageScan.RunAsync(store.Read, Hits, null, Options(pageSize: 2, maxRows: 30));

        Assert.Equal(new[] { "6a/0000", "6a/0001" }, first.Items);
        Assert.False(first.Partial);
        Assert.Equal("rows", first.Stats.StopReason);
        Assert.NotNull(first.Cursor);

        var rest = await WalkAsync(store, Options(pageSize: 2, maxRows: 30), first.Cursor);
        Assert.Equal(new[] { "6a/0090" }, rest.SelectMany(p => p.Items));
    }

    [Fact]
    public async Task The_time_budget_ends_a_page_as_partial_between_store_pages()
    {
        var store = new Store { Cap = _ => 4 };
        for (var i = 0; i < 20; i++) store.Add(Pk, Rk(i), hit: i == 1 || i == 18);

        // Start at 0 s, then past the 8 s budget after the first read.
        var page = await FilledPageScan.RunAsync(store.Read, Hits, null, Options(5, budgetSeconds: 8), Clock(0, 9));

        Assert.Equal(new[] { "6a/0001" }, page.Items);
        Assert.True(page.Partial);
        Assert.Equal("time", page.Stats.StopReason);
        Assert.Equal(1, page.Stats.StorePages);

        var rest = await WalkAsync(store, Options(5), page.Cursor);
        Assert.Equal(new[] { "6a/0018" }, rest.SelectMany(p => p.Items));
    }

    /// <summary>
    /// A budget can end a call before it reached the key it resumes at (the store pages came back smaller
    /// than the first read asked for). The rows up to that key were looked at by an earlier call, so the key
    /// has to stay in the cursor; dropping it would deliver those rows a second time.
    /// </summary>
    [Fact]
    public async Task A_resume_key_not_reached_before_a_budget_stop_stays_in_the_cursor()
    {
        var store = new Store { Cap = _ => 10 };
        for (var i = 0; i < 100; i++) store.Add(Pk, Rk(i), hit: true);
        var cursor = new ScanCursor(StoreToken: null, Pk, Rk(80), RowsBefore: 0).Encode();

        var stopped = await FilledPageScan.RunAsync(store.Read, Hits, cursor, Options(5, budgetSeconds: 8), Clock(0, 9));

        Assert.Empty(stopped.Items);
        Assert.True(stopped.Partial);
        Assert.True(ScanCursor.TryDecode(stopped.Cursor, out var kept));
        Assert.Equal(Rk(80), kept!.FromRowKey);

        var rest = await WalkAsync(store, Options(5), stopped.Cursor);
        Assert.Equal(Enumerable.Range(80, 20).Select(i => "6a/" + Rk(i)), rest.SelectMany(p => p.Items));
    }

    // ── store page sizes ─────────────────────────────────────────────────────

    [Theory]
    [InlineData(51, 0, 0, 0, 5000, 51)]       // first read: every row a hit
    [InlineData(1001, 0, 0, 0, 5000, 1000)]   // never above the store's page limit
    [InlineData(40, 0, 60, 0, 4940, 1000)]    // no hit yet: the most rows per round trip
    [InlineData(40, 10, 100, 0, 4900, 400)]   // the rate seen so far
    [InlineData(40, 10, 100, 0, 30, 30)]      // within the rows budget
    [InlineData(5, 0, 0, 120, 5000, 125)]     // plus the rows in front of the resume key
    [InlineData(5, 0, 0, 998, 5000, 1000)]
    public void A_read_asks_for_the_rows_the_missing_hits_need(int want, int hits, int examined, int rowsBefore, int rowsLeft, int expected)
        => Assert.Equal(expected, FilledPageScan.StorePageSize(want, hits, examined, rowsBefore, rowsLeft));

    // ── a reader that resumes after any row ──────────────────────────────────

    [Theory]
    [MemberData(nameof(Walks))]
    public async Task A_reader_that_resumes_after_any_row_walks_the_same_hits_without_a_read_for_the_look_ahead(int pageSize, int seed)
    {
        var random = new Random(seed);
        var store = new Store { MaxRows = AzureTablesPaginator.MaxServerPageSize + 1 };
        for (var i = 0; i < 120; i++) store.Add(Pk, Rk(i), hit: random.Next(3) > 0);
        // The token is "behind this row": the store double starts at the first key at or after it.
        static string After(TableEntity row) => row.PartitionKey + "|" + row.RowKey + "~";

        var pages = new List<FilledPageScanResult<string>>();
        string? cursor = null;
        do
        {
            var page = await FilledPageScan.RunAsync(store.Read, Hits, cursor, Options(pageSize), resumeAfter: After);
            pages.Add(page);
            cursor = page.Cursor;
            if (cursor != null)
            {
                Assert.True(ScanCursor.TryDecode(cursor, out var scan));
                Assert.Equal((null, null, 0), (scan!.FromPartitionKey, scan.FromRowKey, scan.RowsBefore));
            }
            Assert.True(pages.Count < 1000, "the walk does not end");
        }
        while (cursor != null);

        Assert.Equal(store.Hits, pages.SelectMany(p => p.Items));
        Assert.All(pages.SkipLast(1), p => Assert.Equal(pageSize, p.Items.Count));
        Assert.NotEmpty(pages[^1].Items);
    }

    [Fact]
    public async Task A_page_of_hits_takes_one_read_where_the_reader_resumes_after_any_row()
    {
        var store = new Store();
        for (var i = 0; i < 20; i++) store.Add(Pk, Rk(i), hit: true);

        var page = await FilledPageScan.RunAsync(store.Read, Hits, null, Options(5), resumeAfter: r => r.PartitionKey + "|" + r.RowKey + "~");

        Assert.Equal(5, page.Items.Count);
        Assert.NotNull(page.Cursor);
        Assert.Equal(new[] { ((string?)null, 6, 6) }, store.Reads);
    }

    [Fact]
    public async Task The_largest_page_takes_one_read_too_its_look_ahead_included()
    {
        var store = new Store { MaxRows = AzureTablesPaginator.MaxServerPageSize + 1 };
        for (var i = 0; i < 1010; i++) store.Add(Pk, Rk(i), hit: true);

        var page = await FilledPageScan.RunAsync(store.Read, Hits, null, Options(1000), resumeAfter: r => r.PartitionKey + "|" + r.RowKey + "~");

        Assert.Equal(1000, page.Items.Count);
        Assert.NotNull(page.Cursor);
        Assert.Equal(new[] { ((string?)null, 1001, 1001) }, store.Reads);
    }

    // ── refusals ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("rawAzureToken")]
    [InlineData("scan1:")]
    [InlineData("scan1:{")]
    [InlineData("scan1:[]")]
    [InlineData("scan1:{\"pk\":\"a\"}")]
    [InlineData("scan1:{\"rk\":\"a\"}")]
    [InlineData("scan1:{\"t\":\"\"}")]
    [InlineData("scan1:{\"n\":-1}")]
    [InlineData("scan1:{\"n\":1000}")]
    [InlineData("scan2:{}")]
    public async Task A_cursor_the_scan_did_not_write_is_refused(string raw)
    {
        Assert.False(ScanCursor.TryDecode(raw, out _));
        await Assert.ThrowsAsync<ArgumentException>(() => FilledPageScan.RunAsync(new Store().Read, Hits, raw, Options(5)));
    }

    [Fact]
    public void A_cursor_survives_its_encoding()
    {
        foreach (var cursor in new[]
                 {
                     new ScanCursor(null, null, null, 0),
                     new ScanCursor("1!12!dG9rZW4-|1!8!cms-", Pk, "2516045759999999999_x\"y", 999),
                 })
        {
            Assert.True(ScanCursor.TryDecode(cursor.Encode(), out var decoded));
            Assert.Equal(cursor, decoded);
        }
    }

    [Fact]
    public async Task PerRow_looks_at_no_row_past_the_hits_the_page_still_takes()
    {
        var rows = Enumerable.Range(0, 10).Select(i => new TableEntity(Pk, Rk(i)) { ["Hit"] = i % 2 == 0 }).ToList();
        var looked = new List<string>();
        var select = FilledPageScan.PerRow<string>(r =>
        {
            looked.Add(r.RowKey);
            return r.GetBoolean("Hit") == true ? r.RowKey : null;
        });

        var hits = await select(rows, 2);

        Assert.Equal(new[] { 0, 2 }, hits.Select(h => h.RowIndex));
        Assert.Equal(new[] { Rk(0), Rk(1), Rk(2) }, looked);
    }

    [Fact]
    public async Task The_scan_tells_the_selector_how_many_hits_the_page_still_takes_with_its_look_ahead()
    {
        var store = new Store();
        for (var i = 0; i < 12; i++) store.Add(Pk, Rk(i), hit: i % 3 == 0);
        var wants = new List<int>();
        ChunkSelector<string> recording = (rows, want) =>
        {
            wants.Add(want);
            return Hits(rows, want);
        };

        var page = await FilledPageScan.RunAsync(store.Read, recording, null, Options(3));

        // Reads of 3, 6 and 3 rows: one hit, two hits, then the look-ahead.
        Assert.Equal(3, page.Items.Count);
        Assert.NotNull(page.Cursor);
        Assert.Equal(new[] { 4, 3, 1 }, wants);
    }

    [Fact]
    public async Task Hits_out_of_row_order_are_refused()
    {
        var store = new Store();
        for (var i = 0; i < 5; i++) store.Add(Pk, Rk(i), hit: true);
        ChunkSelector<string> backwards = (rows, _) => new ValueTask<IReadOnlyList<ScanHit<string>>>(
            Enumerable.Range(0, rows.Count).Reverse().Select(i => new ScanHit<string>(i, Id(rows[i]))).ToList());

        await Assert.ThrowsAsync<InvalidOperationException>(() => FilledPageScan.RunAsync(store.Read, backwards, null, Options(3)));
    }
}
