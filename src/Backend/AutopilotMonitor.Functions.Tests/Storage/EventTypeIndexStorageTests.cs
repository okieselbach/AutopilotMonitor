using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using static AutopilotMonitor.Functions.Tests.Storage.SessionFillFixture;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// One EventTypeIndex row per session and event type, against real Table Storage semantics: the key carries the
/// session's start, an earlier event moves the start back, and a row left under the old key would name the session
/// twice. Everything is written through the production writers, in the orders the ingest can produce.
/// </summary>
[Trait("Category", Azurite.Category)]
public class EventTypeIndexStorageTests
{
    private const string Tenant = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string OtherTenant = "7b7b46b3-41c3-4a3a-8b2c-7e0a2b3c4d5e";
    private const string Script = "script_completed";
    private const string App = "app_install_failed";

    private static readonly DateTime Start = new(2026, 12, 13, 8, 35, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Budget = TimeSpan.FromMinutes(1);

    private static readonly string[] Tables =
    {
        Constants.TableNames.SessionTenantLookup, Constants.TableNames.Sessions, Constants.TableNames.Events,
        Constants.TableNames.SessionsIndex, Constants.TableNames.EventTypeIndex, Constants.TableNames.EventSessionIndex,
    };

    private static EnrollmentEvent Event(string type, DateTime at, long sequence, EventSeverity severity = EventSeverity.Info, string source = "ImeLogTracker", string tenant = Tenant, int session = 1)
        => new() { TenantId = tenant, SessionId = Id(session), EventType = type, Timestamp = at, Sequence = sequence, Severity = severity, Source = source };

    /// <summary>One upload in the order of the ingest: events, then the session (which may move its start), then the index.</summary>
    private static async Task UploadAsync(TableStorageService storage, params EnrollmentEvent[] events)
    {
        await StoreAndMoveStartAsync(storage, events);
        await storage.UpsertEventTypeIndexBatchAsync(events[0].TenantId!, events[0].SessionId!, events);
    }

    private static async Task StoreAndMoveStartAsync(TableStorageService storage, params EnrollmentEvent[] events)
    {
        Assert.Equal(events.Length, (await storage.StoreEventsBatchAsync(events.ToList())).Count);
        Assert.NotNull(await storage.IncrementSessionEventCountAsync(
            events[0].TenantId!, events[0].SessionId!, events.Length, earliestEventTimestamp: events.Min(e => e.Timestamp)));
    }

    private static async Task<List<TableEntity>> RowsAsync(AzuriteTables tables, string? eventType = null)
    {
        var rows = new List<TableEntity>();
        await foreach (var row in tables[Constants.TableNames.EventTypeIndex].QueryAsync<TableEntity>())
            if (eventType == null || row.GetString("EventType") == eventType) rows.Add(row);
        return rows;
    }

    private static string Key(DateTime startedAt, int session = 1) => $"{DateTime.MaxValue.Ticks - startedAt.Ticks:D19}_{Id(session)}";

    [Theory, AzuriteStore]
    public async Task An_upload_that_moves_the_start_leaves_one_row_per_type_under_the_new_start(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = StorageService(tables, Tables);
        await RegisterAsync(storage, Tenant, Id(1), Start);

        await UploadAsync(storage, Event(Script, Start + Minute, 1, EventSeverity.Error, "Older"), Event("agent_started", Start + Minute, 2));
        // The log replay brings something from before the registration, twice in a row, together with a type seen before.
        await UploadAsync(storage, Event("ime_agent_version", Start - Minute, 3), Event(Script, Start + Minute, 4, EventSeverity.Info, "Newer"));
        await UploadAsync(storage, Event("ime_agent_version", Start - 3 * Minute, 5));
        await UploadAsync(storage, Event(Script, Start + 9 * Minute, 6, EventSeverity.Warning, "newer"));

        var rows = await RowsAsync(tables);
        Assert.Equal(new[] { "agent_started", "ime_agent_version", Script }, rows.Select(r => r.GetString("EventType")).Order(StringComparer.Ordinal));
        Assert.All(rows, r => Assert.Equal(Key(Start - 3 * Minute), r.RowKey));
        Assert.All(rows, r => Assert.Equal((Tenant, Id(1), $"{Tenant}_{r.GetString("EventType")}"), (r.GetString("TenantId"), r.GetString("SessionId"), r.PartitionKey)));
        // What the older rows knew came along.
        var script = rows.Single(r => r.GetString("EventType") == Script);
        Assert.Equal(((int)EventSeverity.Error, "Error", "Newer,Older"), (script.GetInt32("MaxSeverity"), script.GetString("MaxSeverityName"), script.GetString("Sources")));

        var session = await tables[Constants.TableNames.Sessions].GetEntityAsync<TableEntity>(Tenant, Id(1));
        Assert.Equal(Key(Start - 3 * Minute), session.Value.GetString("IndexRowKey"));
    }

    /// <summary>The mover finds no row yet, so the writer moves its own.</summary>
    [Theory, AzuriteStore]
    public Task A_start_that_moves_after_the_writer_read_it_leaves_one_row(string store) => RaceAsync(store, movesAtRead: 1);

    /// <summary>The mover takes the rows along, so the writer has nothing left to move.</summary>
    [Theory, AzuriteStore]
    public Task A_start_that_moves_after_the_writer_wrote_leaves_one_row(string store) => RaceAsync(store, movesAtRead: 2);

    private static async Task RaceAsync(string store, int movesAtRead)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = StorageService(tables, Tables);
        await RegisterAsync(storage, Tenant, Id(1), Start);
        var first = new[] { Event(Script, Start + Minute, 1, EventSeverity.Error), Event(App, Start + Minute, 2) };
        await StoreAndMoveStartAsync(storage, first);

        // The first upload's index write is still under way when the next upload moves the start.
        var reads = 0;
        var sessions = new Mock<TableClient>();
        sessions.Setup(c => c.GetEntityIfExistsAsync<TableEntity>(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .Returns(async (string pk, string rk, IEnumerable<string> select, CancellationToken ct) =>
            {
                reads++;
                if (movesAtRead == 2 && reads == 2) await StoreAndMoveStartAsync(storage, Event("ime_agent_version", Start - Minute, 3));
                var read = await tables[Constants.TableNames.Sessions].GetEntityIfExistsAsync<TableEntity>(pk, rk, select, ct);
                if (movesAtRead == 1 && reads == 1) await StoreAndMoveStartAsync(storage, Event("ime_agent_version", Start - Minute, 3));
                return read;
            });
        await StorageService(tables, Tables, sessions.Object).UpsertEventTypeIndexBatchAsync(Tenant, Id(1), first);

        Assert.True(reads >= 2, "the writer never looked at the start again");
        var rows = await RowsAsync(tables);
        Assert.Equal(new[] { App, Script }, rows.Select(r => r.GetString("EventType")).Order(StringComparer.Ordinal));
        Assert.All(rows, r => Assert.Equal(Key(Start - Minute), r.RowKey));
        Assert.Equal((int)EventSeverity.Error, rows.Single(r => r.GetString("EventType") == Script).GetInt32("MaxSeverity"));
    }

    /// <summary>Two rows of one session and type, as the writer left them before it cleaned up: the session is unknown, so the event time is the key.</summary>
    private static async Task DuplicateAsync(TableStorageService storage, int session, string type = Script, string tenant = Tenant)
    {
        await storage.UpsertEventTypeIndexBatchAsync(tenant, Id(session), new[] { Event(type, Start + Minute, 1, EventSeverity.Error, "Older", tenant, session) });
        await storage.UpsertEventTypeIndexBatchAsync(tenant, Id(session), new[] { Event(type, Start, 2, EventSeverity.Info, "Newer", tenant, session) });
    }

    [Theory, AzuriteStore]
    public async Task The_reconciliation_merges_every_duplicate_into_the_earliest_start_and_names_every_session(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = StorageService(tables, Tables);
        // More than one transaction takes in one partition, the same session under two types, and one in another tenant.
        for (var i = 1; i <= 60; i++) await DuplicateAsync(storage, i);
        await DuplicateAsync(storage, 1, App);
        await DuplicateAsync(storage, 1, Script, OtherTenant);
        await storage.UpsertEventTypeIndexBatchAsync(Tenant, Id(99), new[] { Event(App, Start, 1, session: 99) });
        Assert.Equal(125, (await RowsAsync(tables)).Count);

        var later = DateTime.UtcNow + Minute;
        var run = await storage.ReconcileEventTypeIndexAsync(writtenBefore: later, newSince: null, Budget);

        Assert.Equal((62, 0, 62, false), (run.DuplicateRows, run.NewDuplicateRows, run.MergedRows, run.BudgetExhausted));
        Assert.Equal(62, run.SessionKeys.Count);
        Assert.Contains((OtherTenant, Id(1)), run.SessionKeys);
        Assert.Contains((Tenant, Id(99)), run.SessionKeys);
        var rows = await RowsAsync(tables);
        Assert.Equal(63, rows.Count);
        Assert.All(rows, r => Assert.StartsWith(Key(Start)[..20], r.RowKey));
        Assert.All(rows.Where(r => r.GetString("SessionId") != Id(99)), r => Assert.Equal(
            ((int)EventSeverity.Error, "Error", "Newer,Older", r.PartitionKey), (r.GetInt32("MaxSeverity"), r.GetString("MaxSeverityName"), r.GetString("Sources"), $"{r.GetString("TenantId")}_{r.GetString("EventType")}")));

        var again = await storage.ReconcileEventTypeIndexAsync(writtenBefore: later, newSince: null, Budget);
        Assert.Equal((0, 0), (again.DuplicateRows, again.MergedRows));
    }

    [Theory, AzuriteStore]
    public async Task The_reconciliation_leaves_sessions_still_written_alone_and_counts_what_is_new(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = StorageService(tables, Tables);
        await DuplicateAsync(storage, 1);
        var written = (await RowsAsync(tables)).Max(r => r.Timestamp!.Value.UtcDateTime);

        // New is a session that started since; one from before can still meet a row the former writer left.
        var recent = await storage.ReconcileEventTypeIndexAsync(writtenBefore: written - Minute, newSince: Start, Budget);
        Assert.Equal((1, 1, 0, false), (recent.DuplicateRows, recent.NewDuplicateRows, recent.MergedRows, recent.BudgetExhausted));

        var noTime = await storage.ReconcileEventTypeIndexAsync(writtenBefore: written + Minute, newSince: Start.AddSeconds(1), TimeSpan.Zero);
        Assert.Equal((1, 0, 0, true), (noTime.DuplicateRows, noTime.NewDuplicateRows, noTime.MergedRows, noTime.BudgetExhausted));
        Assert.Equal(2, (await RowsAsync(tables)).Count);
    }

    /// <summary>The service over the emulator's index; <paramref name="before"/> runs ahead of each transaction with its number.</summary>
    private static TableStorageService WithTransactionsSeen(AzuriteTables tables, Func<int, Task> before)
    {
        var real = tables[Constants.TableNames.EventTypeIndex];
        var submitted = 0;
        var index = new Mock<TableClient>();
        index.Setup(c => c.QueryAsync<TableEntity>(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .Returns((string filter, int? perPage, IEnumerable<string> select, CancellationToken ct) => real.QueryAsync<TableEntity>(filter, perPage, select, ct));
        index.Setup(c => c.SubmitTransactionAsync(It.IsAny<IEnumerable<TableTransactionAction>>(), It.IsAny<CancellationToken>()))
            .Returns(async (IEnumerable<TableTransactionAction> actions, CancellationToken ct) =>
            {
                await before(++submitted);
                return await real.SubmitTransactionAsync(actions, ct);
            });
        var service = new Mock<TableServiceClient>();
        service.Setup(s => s.GetTableClient(Constants.TableNames.EventTypeIndex)).Returns(index.Object);
        return new TableStorageService(service.Object, NullLogger<TableStorageService>.Instance);
    }

    /// <summary>Every batch of a session the backend does not know is keyed by its own first event. The most severe one comes last.</summary>
    private static Task ManyRowsAsync(TableStorageService storage, int session, int rows)
        => Task.WhenAll(Enumerable.Range(0, rows).Select(i => storage.UpsertEventTypeIndexBatchAsync(Tenant, Id(session), new[]
        {
            Event(Script, Start.AddSeconds(i), i, i == rows - 1 ? EventSeverity.Critical : EventSeverity.Info, i == rows - 1 ? "Last" : "ImeLogTracker", session: session),
        })));

    [Theory, AzuriteStore]
    public async Task A_large_merge_deletes_nothing_when_its_first_part_fails(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = StorageService(tables, Tables);
        await ManyRowsAsync(storage, session: 1, rows: 230);
        // Whoever writes the row that stays invalidates the first part, which carries what the others say.
        var transactions = 0;
        var racing = WithTransactionsSeen(tables, async submitted =>
        {
            transactions = submitted;
            if (submitted == 1) await storage.UpsertEventTypeIndexBatchAsync(Tenant, Id(1), new[] { Event(Script, Start, 999) });
        });

        var run = await racing.ReconcileEventTypeIndexAsync(DateTime.UtcNow + Minute, null, Budget);

        Assert.Equal((1, 229, 0), (transactions, run.DuplicateRows, run.MergedRows));
        Assert.Equal(230, (await RowsAsync(tables)).Count);
    }

    [Theory, AzuriteStore]
    public async Task A_session_with_more_rows_than_a_transaction_takes_is_merged_whole(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = StorageService(tables, Tables);
        await ManyRowsAsync(storage, session: 1, rows: 230);
        await DuplicateAsync(storage, 2);
        Assert.Equal(232, (await RowsAsync(tables)).Count);

        var run = await storage.ReconcileEventTypeIndexAsync(DateTime.UtcNow + Minute, null, Budget);

        Assert.Equal((230, 230), (run.DuplicateRows, run.MergedRows));
        var rows = await RowsAsync(tables);
        Assert.Equal(new[] { Key(Start, 1), Key(Start, 2) }, rows.Select(r => r.RowKey).OrderBy(k => k[20..], StringComparer.Ordinal));
        var large = rows.Single(r => r.GetString("SessionId") == Id(1));
        Assert.Equal(((int)EventSeverity.Critical, "ImeLogTracker,Last"), (large.GetInt32("MaxSeverity"), large.GetString("Sources")));
    }

    [Theory, AzuriteStore]
    public async Task A_row_that_changes_during_the_reconciliation_costs_only_its_own_merge(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = StorageService(tables, Tables);
        for (var i = 1; i <= 3; i++) await DuplicateAsync(storage, i);

        // Session 2 is written again between the drain and the first transaction.
        var racing = WithTransactionsSeen(tables, async submitted =>
        {
            if (submitted == 1)
                await storage.UpsertEventTypeIndexBatchAsync(Tenant, Id(2), new[] { Event(Script, Start, 9, EventSeverity.Critical, "Late", session: 2) });
        });

        var run = await racing.ReconcileEventTypeIndexAsync(DateTime.UtcNow + Minute, null, Budget);

        Assert.Equal((3, 2), (run.DuplicateRows, run.MergedRows));
        var rows = (await RowsAsync(tables)).ToLookup(r => r.GetString("SessionId"));
        Assert.Equal(new[] { 1, 2, 1 }, new[] { 1, 2, 3 }.Select(i => rows[Id(i)].Count()));
        Assert.Contains(rows[Id(2)], r => r.GetInt32("MaxSeverity") == (int)EventSeverity.Critical);

        Assert.Equal(1, (await storage.ReconcileEventTypeIndexAsync(DateTime.UtcNow + Minute, null, Budget)).MergedRows);
        Assert.Contains("Late", Assert.Single(await RowsAsync(tables), r => r.GetString("SessionId") == Id(2)).GetString("Sources"));
    }
}
