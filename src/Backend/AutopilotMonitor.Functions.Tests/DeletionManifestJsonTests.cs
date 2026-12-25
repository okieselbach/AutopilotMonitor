using System.Text;
using System.Text.Json;
using Azure.Data.Tables;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Functions.Services.Tables;
using AutopilotMonitor.Functions.Tests.Helpers;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models.Deletion;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The streamed form of a deletion snapshot: what the writer emits is the document the serializer
/// reads, the reader returns the same rows however the stream cuts them, and a document that is
/// damaged or does not hold what it states is refused instead of deleting by half of it.
/// </summary>
public class DeletionManifestJsonTests
{
    private const string Partition = "11111111-1111-1111-1111-111111111111_22222222-2222-2222-2222-222222222222";

    [Fact]
    public async Task The_written_document_is_what_the_serializer_reads()
    {
        var manifest = Manifest(eventRows: 3);

        var (json, outline) = await WriteAsync(manifest);
        var read = JsonSerializer.Deserialize<DeletionManifest>(json, DeletionManifestJson.SerializerOptions)!;

        // The writer states the counts and the hash itself; everything else has to come back.
        manifest.SchemaHash = outline.Manifest.SchemaHash;
        Assert.Equal(
            JsonSerializer.Serialize(manifest, DeletionManifestJson.SerializerOptions),
            JsonSerializer.Serialize(read, DeletionManifestJson.SerializerOptions));
        Assert.StartsWith("sha256:", read.SchemaHash);
        Assert.Equal(json.LongLength, outline.JsonBytes);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(4096)]
    [InlineData(int.MaxValue)]
    public async Task Rows_come_back_whole_however_the_stream_cuts_them(int bytesPerRead)
    {
        // One row is several times the reader's first buffer, its neighbours are small.
        var manifest = Manifest(eventRows: 5);
        manifest.Steps[0].Rows[2] = Row(2, new string('ü', 100_000) + "\"\\\n");
        var (json, written) = await WriteAsync(manifest);

        var outline = await DeletionManifestJsonReader.ReadOutlineAsync(new ChunkedStream(json, bytesPerRead), default);
        var batches = await ReadRowsAsync(new ChunkedStream(json, bytesPerRead), order: 1, maxRows: 2);

        Assert.Equal(written.JsonSha256Hex, outline.JsonSha256Hex);
        Assert.Equal(json.LongLength, outline.JsonBytes);
        Assert.Equal(new[] { 2, 2, 1 }, batches.Select(b => b.Count));
        Assert.Equal(
            manifest.Steps[0].Rows.Select(r => (r.Rk, r.Props["DataJson"].Value.GetString())),
            batches.SelectMany(b => b).Select(r => (r.Rk, r.Props["DataJson"].Value.GetString())));
    }

    [Fact]
    public async Task The_outline_carries_every_count_but_only_the_rows_with_an_exact_key()
    {
        var (json, _) = await WriteAsync(Manifest(eventRows: 12));

        var outline = await DeletionManifestJsonReader.ReadOutlineAsync(new MemoryStream(json), default);

        Assert.Equal(new[] { 12, 1 }, outline.Manifest.Steps.Select(s => s.RowCount));
        Assert.Empty(outline.Manifest.Steps[0].Rows);
        Assert.Single(outline.Manifest.Steps[1].Rows);
        Assert.Equal(
            Enumerable.Range(0, DeletionManifestOutline.SampleKeysPerTable).Select(RowKey),
            outline.SampleKeys[Constants.TableNames.Events].Select(k => k.Rk));
    }

    [Fact]
    public async Task A_batch_ends_at_its_byte_limit()
    {
        var manifest = Manifest(eventRows: 6);
        for (var i = 0; i < 6; i++) manifest.Steps[0].Rows[i] = Row(i, new string('x', 1000));
        var (json, _) = await WriteAsync(manifest);

        var batches = await ReadRowsAsync(new MemoryStream(json), order: 1, maxRows: 100, maxBytes: 2000);

        Assert.Equal(new[] { 2, 2, 2 }, batches.Select(b => b.Count));
    }

    [Fact]
    public async Task A_step_the_document_does_not_have_yields_no_rows()
    {
        var (json, _) = await WriteAsync(Manifest(eventRows: 2));

        Assert.Empty(await ReadRowsAsync(new MemoryStream(json), order: 99, maxRows: 10));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(200)]
    public async Task A_truncated_document_is_refused(int missingBytes)
    {
        var (json, _) = await WriteAsync(Manifest(eventRows: 3));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            DeletionManifestJsonReader.ReadOutlineAsync(new MemoryStream(json[..^missingBytes]), default));
    }

    public static TheoryData<string, string> DamagedDocuments => new()
    {
        { "no JSON", "not json at all" },
        { "another shape", "[]" },
        { "nothing", "" },
        { "a second document", Document(Step(1, "PK_BY_SESSION", rowCount: 0, rows: "")) + "{}" },
        { "a row count above the rows", Document(Step(1, "PK_BY_SESSION", rowCount: 2, rows: KeyRow(1))) },
        { "a row count below the rows", Document(Step(1, "PK_BY_SESSION", rowCount: 1, rows: KeyRow(1) + "," + KeyRow(2))) },
        { "an exact-key step with many rows", Document(Step(4, "PK_RK_EXACT", rowCount: 17, rows: string.Join(",", Enumerable.Range(0, 17).Select(KeyRow)))) },
        { "null for a row", Document(Step(4, "PK_RK_EXACT", rowCount: 1, rows: "null")) },
        { "rows ahead of the class", Document("{\"order\":1,\"rows\":[" + KeyRow(1) + "],\"rowCount\":1,\"class\":\"PK_BY_SESSION\"}") },
    };

    [Theory]
    [MemberData(nameof(DamagedDocuments))]
    public async Task A_document_that_does_not_hold_what_it_states_is_refused(string what, string json)
    {
        _ = what;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            DeletionManifestJsonReader.ReadOutlineAsync(new MemoryStream(Encoding.UTF8.GetBytes(json)), default));
    }

    [Fact]
    public async Task The_hand_written_document_of_the_damage_cases_is_valid_without_the_damage()
    {
        var json = Document(Step(1, "PK_BY_SESSION", rowCount: 2, rows: KeyRow(1) + "," + KeyRow(2)));

        var outline = await DeletionManifestJsonReader.ReadOutlineAsync(new MemoryStream(Encoding.UTF8.GetBytes(json)), default);

        Assert.Equal(2, Assert.Single(outline.Manifest.Steps).RowCount);
    }

    private static string Document(string step) => "{\"manifestId\":\"M\",\"steps\":[" + step + "],\"schemaHash\":\"sha256:0\"}";

    private static string Step(int order, string stepClass, int rowCount, string rows)
        => $"{{\"order\":{order},\"class\":\"{stepClass}\",\"rowCount\":{rowCount},\"rows\":[{rows}]}}";

    private static string KeyRow(int i) => $"{{\"pk\":\"{Partition}\",\"rk\":\"{i}\",\"props\":{{}}}}";

    private static DeletionManifest Manifest(int eventRows) => new()
    {
        ManifestId = "MANIFEST-1",
        ManifestVersion = 1,
        TenantId = "11111111-1111-1111-1111-111111111111",
        SessionId = "22222222-2222-2222-2222-222222222222",
        CreatedAt = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
        CreatedBy = new DeletionActor { Type = "admin", Actor = "admin@contoso.com" },
        Reason = "test",
        PreflightCounts = new Dictionary<string, int> { ["events"] = eventRows },
        Steps =
        {
            new DeletionStep
            {
                Order = 1, Table = Constants.TableNames.Events, Class = DeletionStepClass.PkBySession, RowCount = eventRows,
                Rows = Enumerable.Range(0, eventRows).Select(i => Row(i, "{\"n\":" + i + "}")).ToList(),
            },
            new DeletionStep
            {
                Order = 4, Table = Constants.TableNames.VulnerabilityReports, Class = DeletionStepClass.PkRkExact, RowCount = 1,
                Rows = { Row(0, "report") },
            },
        },
    };

    private static string RowKey(int i) => $"2026120108000{i:D4}";

    private static DeletionRowDump Row(int i, string data) => TableEntityDumpConverter.MapEntityToDump(
        new TableEntity(Partition, RowKey(i))
        {
            ["DataJson"] = data,
            ["Sequence"] = (long)i,
            ["Timestamp2"] = new DateTimeOffset(2026, 12, 1, 8, 0, i % 60, TimeSpan.Zero),
        });

    private static async Task<(byte[] Json, DeletionManifestOutline Outline)> WriteAsync(DeletionManifest manifest)
    {
        using var json = new MemoryStream();
        var outline = await DeletionManifestFakes.WriteAsync(manifest, json);
        return (json.ToArray(), outline);
    }

    private static async Task<List<IReadOnlyList<DeletionRowDump>>> ReadRowsAsync(
        Stream json, int order, int maxRows, int maxBytes = int.MaxValue)
    {
        var batches = new List<IReadOnlyList<DeletionRowDump>>();
        await foreach (var batch in DeletionManifestJsonReader.ReadStepRowsAsync<DeletionRowDump>(json, order, maxRows, maxBytes, default))
            batches.Add(batch);
        return batches;
    }

    /// <summary>Hands out at most a fixed number of bytes per read, as a network stream may.</summary>
    private sealed class ChunkedStream(byte[] content, int bytesPerRead) : MemoryStream(content, writable: false)
    {
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, bytesPerRead)]);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(buffer.Length, bytesPerRead)], cancellationToken);
    }
}
