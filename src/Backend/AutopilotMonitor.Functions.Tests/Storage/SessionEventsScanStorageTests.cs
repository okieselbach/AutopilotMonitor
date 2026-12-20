using AutopilotMonitor.Functions.Functions.Sessions;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using static AutopilotMonitor.Functions.Tests.Storage.SessionFillFixture;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// A filtered timeline fills its pages from the session's event partition against real Table Storage semantics:
/// every page but the last holds the page size, the last is never empty, each page comes in sequence order, and
/// the events of another session never take a place. The events come from the production writer.
/// </summary>
[Trait("Category", Azurite.Category)]
public class SessionEventsScanStorageTests
{
    private const string Tenant = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string Failed = "app_install_failed";

    private static readonly DateTime Start = new(2026, 12, 13, 8, 0, 0, DateTimeKind.Utc);

    private static readonly string[] Tables = { Constants.TableNames.Events, Constants.TableNames.EventSessionIndex };

    private static EnrollmentEvent Event(string sessionId, int sequence, DateTime at, string eventType) => new()
    {
        EventId = Guid.NewGuid().ToString(),
        TenantId = Tenant,
        SessionId = sessionId,
        Sequence = sequence,
        Timestamp = at,
        EventType = eventType,
        Severity = eventType == Failed ? EventSeverity.Error : EventSeverity.Info,
        Source = "IME",
        Message = $"event {sequence}",
    };

    [Theory, AzuriteStore]
    public async Task A_filtered_timeline_fills_every_page_in_sequence_order_and_ends_without_an_empty_page(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = StorageService(tables, Tables);
        // Thirty events a second apart, every fourth a failure; sequences 4 and 8 trade their times, so the
        // store order of the first page is not its sequence order.
        var events = Enumerable.Range(1, 30).Select(i => Event(
            Id(1), i, Start.AddSeconds(i == 4 ? 8 : i == 8 ? 4 : i), i % 4 == 0 ? Failed : "app_download_progress")).ToList();
        await storage.StoreEventsBatchAsync(events);
        await storage.StoreEventsBatchAsync(new List<EnrollmentEvent> { Event(Id(2), 1, Start, Failed), Event(Id(2), 2, Start.AddSeconds(1), Failed) });
        var keep = GetSessionEventsFunction.EventFilter(Failed, severity: null, source: null);

        var pages = await WalkAsync(cursor => storage.GetSessionEventsScanPageAsync(Tenant, Id(1), keep, pageSize: 3, cursor));

        Assert.Equal(new[] { 3, 3, 1 }, pages.Select(p => p.Items.Count));
        Assert.Equal(new[] { 4, 8, 12, 16, 20, 24, 28 }, pages.SelectMany(p => p.Items).Select(e => (int)e.Sequence));
        Assert.All(pages.SelectMany(p => p.Items), e => Assert.Equal(Id(1), e.SessionId));
        Assert.All(pages, p => Assert.False(p.Partial));
    }

    [Theory, AzuriteStore]
    public async Task Severity_and_source_filter_the_same_walk(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = StorageService(tables, Tables);
        var events = Enumerable.Range(1, 12).Select(i =>
        {
            var e = Event(Id(1), i, Start.AddSeconds(i), i % 3 == 0 ? Failed : "app_download_progress");
            e.Source = i % 2 == 0 ? "IME" : "Agent";
            return e;
        }).ToList();
        await storage.StoreEventsBatchAsync(events);

        var errorsFromIme = await WalkAsync(cursor => storage.GetSessionEventsScanPageAsync(
            Tenant, Id(1), GetSessionEventsFunction.EventFilter(eventType: null, severity: "error", source: "im"), pageSize: 1, cursor));

        // Failures are the errors (3, 6, 9, 12); the even ones come from IME.
        Assert.Equal(new[] { 6, 12 }, errorsFromIme.SelectMany(p => p.Items).Select(e => (int)e.Sequence));
        Assert.Equal(new[] { 1, 1 }, errorsFromIme.Select(p => p.Items.Count));
    }
}
