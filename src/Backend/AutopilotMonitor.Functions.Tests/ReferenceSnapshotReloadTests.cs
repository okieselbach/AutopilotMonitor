using System.Text.Json;
using Azure;
using AutopilotMonitor.Functions.Services.Vulnerability;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// One process writes the KEV catalog and the MSRC index (the data sync); every other process
/// holds the copy it loaded from the blob. A process that stays up for days looks at the blob
/// once per <see cref="BlobBackedReferenceCache{TEntry}.NewerCheckInterval"/> and takes over a
/// snapshot written since: one properties read per look, a download only when the blob changed.
/// </summary>
public class ReferenceSnapshotReloadTests
{
    private static readonly DateTime Start = new(2026, 12, 1, 3, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Interval = BlobBackedReferenceCache<KevEntry>.NewerCheckInterval;

    private static string KevSnapshot(DateTime refreshedAt, params string[] cveIds) => JsonSerializer.Serialize(
        new BlobBackedReferenceCache<KevEntry>.Snapshot
        {
            LastRefresh = refreshedAt.ToString("o"),
            Entries = cveIds.ToDictionary(id => id, id => new KevEntry { CveID = id }),
        });

    private static string MsrcSnapshot(DateTime refreshedAt, string[] documents, params string[] cveIds) => JsonSerializer.Serialize(
        new BlobBackedReferenceCache<MsrcCveEntry>.Snapshot
        {
            LastRefresh = refreshedAt.ToString("o"),
            CoveredDocuments = documents.ToList(),
            Entries = cveIds.ToDictionary(id => id, id => new MsrcCveEntry { CveId = id, DocumentId = documents[^1] }),
        });

    /// <summary>A KEV service over a stored blob, with the clock of its snapshot store in the test's hand.</summary>
    private sealed class KevRig
    {
        public KevRig(string? stored, HttpMessageHandler? cisa = null)
        {
            Blob = new StoredBlob(stored);
            Kev = ReferenceDataFixture.Kev(cisa ?? new ReferenceDataFixture.FailingHandler(), Blob.Client);
            Kev.SnapshotStore.UtcNow = () => Now;
        }

        public StoredBlob Blob { get; }
        public KevDataService Kev { get; }
        public DateTime Now { get; set; } = Start;
    }

    [Fact]
    public async Task A_process_that_stays_up_takes_over_the_snapshot_another_process_wrote()
    {
        var rig = new KevRig(KevSnapshot(Start, "CVE-2023-4863"));
        await rig.Kev.EnsureHydratedAsync();
        Assert.Equal(1, rig.Blob.Downloads);

        // The nightly sync ran in another process.
        rig.Blob.Content = KevSnapshot(Start.AddDays(1), "CVE-2023-4863", "CVE-2026-0001");

        rig.Now = Start + Interval - TimeSpan.FromSeconds(1);
        await rig.Kev.EnsureHydratedAsync();
        Assert.Null(rig.Kev.Lookup("CVE-2026-0001"));
        // Not due yet: the call touches no storage at all.
        Assert.Equal(0, rig.Blob.PropertyReads);
        Assert.Equal(1, rig.Blob.Downloads);

        rig.Now = Start + Interval;
        await rig.Kev.EnsureHydratedAsync();

        Assert.NotNull(rig.Kev.Lookup("CVE-2026-0001"));
        Assert.Equal(2, rig.Kev.CatalogSize);
        Assert.Equal(Start.AddDays(1), rig.Kev.LastRefresh);
        Assert.Equal(1, rig.Blob.PropertyReads);
        Assert.Equal(2, rig.Blob.Downloads);

        // The copy just read is held for an interval of its own.
        await rig.Kev.EnsureHydratedAsync();
        Assert.Equal(1, rig.Blob.PropertyReads);
        Assert.Equal(2, rig.Blob.Downloads);
    }

    [Fact]
    public async Task An_unchanged_blob_costs_one_properties_read_per_interval_and_no_download()
    {
        var rig = new KevRig(KevSnapshot(Start, "CVE-2023-4863"));
        await rig.Kev.EnsureHydratedAsync();

        for (var look = 1; look <= 3; look++)
        {
            rig.Now += Interval;
            await rig.Kev.EnsureHydratedAsync();
            await rig.Kev.EnsureHydratedAsync();
            Assert.Equal(look, rig.Blob.PropertyReads);
        }

        Assert.Equal(1, rig.Blob.Downloads);
        Assert.Equal(1, rig.Kev.CatalogSize);
        Assert.Equal(Start, rig.Kev.LastRefresh);
    }

    [Fact]
    public async Task The_snapshot_this_process_wrote_itself_is_not_newer()
    {
        var rig = new KevRig(stored: null, new ReferenceDataFixture.FixedHandler(ReferenceDataFixture.KevCatalogJson("CVE-2023-4863")));
        Assert.True(await rig.Kev.RefreshAsync());
        Assert.Equal(1, rig.Blob.Uploads);
        var refreshedAt = rig.Kev.LastRefresh;

        rig.Now += Interval;
        await rig.Kev.EnsureHydratedAsync();

        // The look happens, finds its own write and reads nothing back.
        Assert.Equal(1, rig.Blob.PropertyReads);
        Assert.Equal(0, rig.Blob.Downloads);
        Assert.Equal(refreshedAt, rig.Kev.LastRefresh);
        Assert.NotNull(rig.Kev.Lookup("CVE-2023-4863"));
    }

    [Theory]
    [InlineData("older")]
    [InlineData("same age")]
    [InlineData("empty")]
    [InlineData("no refresh time")]
    [InlineData("not json")]
    [InlineData("gone")]
    public async Task A_blob_that_holds_nothing_newer_leaves_the_loaded_catalog_in_service(string blobNow)
    {
        var rig = new KevRig(KevSnapshot(Start, "CVE-2023-4863"));
        await rig.Kev.EnsureHydratedAsync();

        rig.Blob.Content = blobNow switch
        {
            "older" => KevSnapshot(Start.AddDays(-1), "CVE-2020-0001"),
            "same age" => KevSnapshot(Start, "CVE-2020-0001"),
            "empty" => KevSnapshot(Start.AddDays(1)),
            "no refresh time" => KevSnapshot(Start.AddDays(1), "CVE-2020-0001").Replace(Start.AddDays(1).ToString("o"), ""),
            "not json" => "<html>maintenance</html>",
            "gone" => null,
            _ => throw new ArgumentOutOfRangeException(nameof(blobNow)),
        };
        rig.Now += Interval;
        await rig.Kev.EnsureHydratedAsync();

        Assert.Equal(1, rig.Blob.PropertyReads); // the look did happen
        Assert.NotNull(rig.Kev.Lookup("CVE-2023-4863"));
        Assert.Null(rig.Kev.Lookup("CVE-2020-0001"));
        Assert.Equal(1, rig.Kev.CatalogSize);
        Assert.Equal(Start, rig.Kev.LastRefresh);
    }

    [Fact]
    public async Task A_look_that_fails_keeps_the_loaded_catalog_and_the_next_one_is_due_an_interval_later()
    {
        var rig = new KevRig(KevSnapshot(Start, "CVE-2023-4863"));
        await rig.Kev.EnsureHydratedAsync();
        rig.Blob.Content = KevSnapshot(Start.AddDays(1), "CVE-2023-4863", "CVE-2026-0001");
        rig.Blob.PropertiesFailure = new RequestFailedException(503, "The server is busy.");

        rig.Now += Interval;
        await rig.Kev.EnsureHydratedAsync();

        Assert.NotNull(rig.Kev.Lookup("CVE-2023-4863"));
        Assert.Null(rig.Kev.Lookup("CVE-2026-0001"));
        Assert.Equal(1, rig.Blob.PropertyReads);

        // The failed look was this interval's look: the calls that follow do not retry it.
        await rig.Kev.EnsureHydratedAsync();
        Assert.Equal(1, rig.Blob.PropertyReads);

        rig.Blob.PropertiesFailure = null;
        rig.Now += Interval;
        await rig.Kev.EnsureHydratedAsync();

        Assert.NotNull(rig.Kev.Lookup("CVE-2026-0001"));
        Assert.Equal(2, rig.Blob.PropertyReads);
    }

    /// <summary>Answers when the test lets it.</summary>
    private sealed class HeldHandler : HttpMessageHandler
    {
        public TaskCompletionSource<HttpResponseMessage> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Answer.Task;
    }

    [Fact]
    public async Task While_this_process_refreshes_a_call_neither_waits_for_it_nor_looks_at_the_blob()
    {
        var cisa = new HeldHandler();
        var rig = new KevRig(KevSnapshot(Start, "CVE-2023-4863"), cisa);
        await rig.Kev.EnsureHydratedAsync();
        rig.Blob.Content = KevSnapshot(Start.AddDays(1), "CVE-2026-0001");
        rig.Now += Interval;

        var refresh = rig.Kev.RefreshAsync(); // holds the catalog until CISA answers
        await rig.Kev.EnsureHydratedAsync();

        Assert.False(refresh.IsCompleted);
        Assert.Equal(0, rig.Blob.PropertyReads);
        Assert.NotNull(rig.Kev.Lookup("CVE-2023-4863"));

        cisa.Answer.SetResult(NvdFixture.Json(ReferenceDataFixture.KevCatalogJson("CVE-2026-0002")));
        Assert.True(await refresh);

        // The refresh replaced the catalog and wrote the blob; nothing reads it back.
        await rig.Kev.EnsureHydratedAsync();
        Assert.NotNull(rig.Kev.Lookup("CVE-2026-0002"));
        Assert.Equal(1, rig.Kev.CatalogSize);
        Assert.Equal(1, rig.Blob.Downloads);
    }

    [Fact]
    public async Task The_MSRC_index_follows_its_blob_the_same_way()
    {
        var blob = new StoredBlob(MsrcSnapshot(Start, new[] { "2026-Nov" }, "CVE-2026-1111"));
        var msrc = ReferenceDataFixture.Msrc(blob.Client);
        var now = Start;
        msrc.SnapshotStore.UtcNow = () => now;
        await msrc.EnsureHydratedAsync();
        Assert.Equal(new[] { "2026-Nov" }, msrc.CoveredDocuments);

        blob.Content = MsrcSnapshot(Start.AddDays(1), new[] { "2026-Nov", "2026-Dec" }, "CVE-2026-1111", "CVE-2026-2222");

        now = Start + Interval - TimeSpan.FromSeconds(1);
        await msrc.EnsureHydratedAsync();
        Assert.Null(msrc.Lookup("CVE-2026-2222"));
        Assert.Equal(0, blob.PropertyReads);

        now = Start + Interval;
        await msrc.EnsureHydratedAsync();

        Assert.Equal("2026-Dec", msrc.Lookup("CVE-2026-2222")!.DocumentId);
        Assert.Equal(2, msrc.IndexSize);
        Assert.Equal(new[] { "2026-Nov", "2026-Dec" }, msrc.CoveredDocuments);
        Assert.Equal(Start.AddDays(1), msrc.LastRefresh);
        Assert.Equal(1, blob.PropertyReads);
        Assert.Equal(2, blob.Downloads);

        // Unchanged from here on: a look per interval, no download.
        now += Interval;
        await msrc.EnsureHydratedAsync();
        Assert.Equal(2, blob.PropertyReads);
        Assert.Equal(2, blob.Downloads);
    }
}
