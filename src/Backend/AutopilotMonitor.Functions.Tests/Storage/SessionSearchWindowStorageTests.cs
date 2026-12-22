using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using Azure.Data.Tables;
using static AutopilotMonitor.Functions.Tests.Storage.SessionFillFixture;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// The start window of the event and the CVE search against real Table Storage semantics, with index rows from the
/// production writers: which sessions a window holds, in which order the platform-wide search brings them, and that
/// a walk over its pages delivers each session once.
/// </summary>
[Trait("Category", Azurite.Category)]
public class SessionSearchWindowStorageTests
{
    private const string TenantA = "1a1a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string TenantB = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string OptedOut = "5a5a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";

    private const string EventType = "app_install_failed";
    private const string Cve = "CVE-2026-21001";

    private static readonly DateTime Start = new(2026, 12, 13, 0, 0, 0, DateTimeKind.Utc);

    private static readonly string[] Tables =
    {
        Constants.TableNames.SessionTenantLookup, Constants.TableNames.Sessions, Constants.TableNames.Events,
        Constants.TableNames.SessionsIndex, Constants.TableNames.EventTypeIndex, Constants.TableNames.CveIndex,
        Constants.TableNames.DeviceSnapshot, Constants.TableNames.TenantConfiguration,
    };

    private static async Task<TableStorageService> StorageAsync(AzuriteTables tables)
    {
        await ConfigureTenantsAsync(tables, TenantA, TenantB, OptedOut);
        return StorageService(tables, Tables);
    }

    private static async Task SessionWithEventAsync(TableStorageService storage, string tenantId, string sessionId, DateTime startedAt, string eventType = EventType)
    {
        await RegisterAsync(storage, tenantId, sessionId, startedAt);
        await storage.UpsertEventTypeIndexBatchAsync(tenantId, sessionId, new[]
        {
            // Days after the start: the window is about the session, not the event.
            new EnrollmentEvent { TenantId = tenantId, SessionId = sessionId, EventType = eventType, Timestamp = startedAt.AddDays(3), Source = "ImeLogTracker" },
        });
    }

    [Theory, AzuriteStore]
    public async Task The_event_search_keeps_the_sessions_that_started_in_the_window_newest_first_across_tenants(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = await StorageAsync(tables);
        // One session an hour, alternating between the tenants; the opted-out one starts along with each.
        for (var i = 0; i < 12; i++)
        {
            await SessionWithEventAsync(storage, i % 2 == 0 ? TenantA : TenantB, Id(i), Start.AddHours(i));
            await SessionWithEventAsync(storage, OptedOut, Id(i, '5'), Start.AddHours(i));
        }
        // In the window, but of another type.
        await SessionWithEventAsync(storage, TenantA, Id(50), Start.AddHours(5), "enrollment_failed");
        // In the window, deleted since.
        await tables[Constants.TableNames.Sessions].DeleteEntityAsync(TenantA, Id(6));

        var (after, before) = (Start.AddHours(2), Start.AddHours(9));
        var inWindow = new[] { 9, 8, 7, 5, 4, 3, 2 }.Select(i => Id(i)).ToList();

        foreach (var pageSize in new[] { 1, 3, 50 })
        {
            var pages = await WalkAsync(cursor => storage.SearchSessionsByEventPageAsync(
                tenantId: null, EventType, after, before, pageSize, cursor, hiddenTenantIds: [OptedOut.ToUpperInvariant()]), mergesTenants: true);
            Assert.Equal(inWindow, pages.SelectMany(p => p.Items).Select(s => s.SessionId));
            Assert.All(pages.SkipLast(1), p => Assert.Equal(pageSize, p.Items.Count));
            Assert.All(pages, p => Assert.False(p.Partial));
        }

        // Without a window the order is the same.
        var unbounded = await WalkAsync(cursor => storage.SearchSessionsByEventPageAsync(
            tenantId: null, EventType, null, null, pageSize: 4, cursor, hiddenTenantIds: [OptedOut]), mergesTenants: true);
        Assert.Equal(new[] { 11, 10, 9, 8, 7, 5, 4, 3, 2, 1, 0 }.Select(i => Id(i)), unbounded.SelectMany(p => p.Items).Select(s => s.SessionId));

        // In one tenant the index partition itself is newest first; its cursor names a store page, not a watermark.
        var tenant = await WalkAsync(cursor => storage.SearchSessionsByEventPageAsync(
            TenantB, EventType, after, before, pageSize: 2, cursor, hiddenTenantIds: []));
        Assert.Equal(new[] { 9, 7, 5, 3 }.Select(i => Id(i)), tenant.SelectMany(p => p.Items).Select(s => s.SessionId));

        // One bound alone, and nothing hidden.
        var since = await storage.SearchSessionsByEventPageAsync(null, EventType, Start.AddHours(10), null, 50, null, []);
        Assert.Equal(new[] { Id(11), Id(11, '5'), Id(10), Id(10, '5') }, since.Items.Select(s => s.SessionId).ToArray());
        var until = await storage.SearchSessionsByEventPageAsync(TenantA, EventType, null, Start.AddHours(2), 50, null, []);
        Assert.Equal(new[] { Id(2), Id(0) }, until.Items.Select(s => s.SessionId));
    }

    [Theory, AzuriteStore]
    public async Task The_raw_events_walk_names_the_newest_sessions_of_all_tenants_first(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = await StorageAsync(tables);
        async Task Indexed(string tenantId, int i, EventSeverity severity, string source)
        {
            await RegisterAsync(storage, tenantId, Id(i), Start.AddHours(i));
            await storage.UpsertEventTypeIndexBatchAsync(tenantId, Id(i), new[]
            {
                new EnrollmentEvent { TenantId = tenantId, SessionId = Id(i), EventType = EventType, Timestamp = Start.AddHours(i), Severity = severity, Source = source },
            });
        }
        // The tenant that sorts last holds the newest session; every third is an error, every other from the tracker.
        for (var i = 0; i < 12; i++)
            await Indexed(i % 2 == 1 ? TenantB : TenantA, i, i % 3 == 0 ? EventSeverity.Error : EventSeverity.Info, i % 2 == 0 ? "ImeLogTracker" : "Other");

        async Task<List<EventTypeIndexEntry>> Walk(string? source, string? severity, DateTime? writtenAfter)
        {
            var entries = new List<EventTypeIndexEntry>();
            string? token = null;
            do
            {
                var page = await storage.GetEventTypeIndexPageAsync(null, EventType, source, severity, writtenAfter, pageSize: 5, token);
                entries.AddRange(page.Items);
                token = page.NextRawToken;
            }
            while (token != null);
            return entries;
        }

        var all = await Walk(null, null, null);
        Assert.Equal(Enumerable.Range(0, 12).Reverse().Select(i => Id(i)), all.Select(e => e.SessionId));
        Assert.Equal(new[] { TenantB, TenantA }, all.Take(2).Select(e => e.TenantId));
        // The filters still work on the columns the merge reads.
        Assert.Equal(new[] { 9, 6, 3, 0 }.Select(i => Id(i)), (await Walk(null, "Error", null)).Select(e => e.SessionId));
        Assert.Equal(new[] { 10, 8, 6, 4, 2, 0 }.Select(i => Id(i)), (await Walk("imelogtracker", null, null)).Select(e => e.SessionId));
        Assert.Equal(12, (await Walk(null, null, DateTime.UtcNow.AddHours(-1))).Count);
        Assert.Empty(await Walk(null, null, DateTime.UtcNow.AddHours(1)));
    }

    [Theory, AzuriteStore]
    public async Task The_window_is_exact_to_the_second_although_the_store_is_asked_for_a_little_more(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = await StorageAsync(tables);
        var (after, before) = (Start, Start.AddHours(1));
        await SessionWithEventAsync(storage, TenantA, Id(1), after.AddMilliseconds(-500));
        await SessionWithEventAsync(storage, TenantA, Id(2), after);
        await SessionWithEventAsync(storage, TenantB, Id(3), before);
        await SessionWithEventAsync(storage, TenantB, Id(4), before.AddMilliseconds(500));

        // The row just outside is read and dropped; the page still fills, with nothing left behind it.
        var page = await storage.SearchSessionsByEventPageAsync(null, EventType, after, before, pageSize: 2, continuation: null, hiddenTenantIds: []);
        Assert.Equal(new[] { Id(3), Id(2) }, page.Items.Select(s => s.SessionId));

        var tenant = await storage.SearchSessionsByEventPageAsync(TenantA, EventType, after, before, pageSize: 50, continuation: null, hiddenTenantIds: []);
        Assert.Equal(new[] { Id(2) }, tenant.Items.Select(s => s.SessionId));
    }

    [Theory, AzuriteStore]
    public async Task A_session_whose_start_moved_back_into_the_window_is_found_by_its_older_index_key(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = await StorageAsync(tables);
        var (after, before) = (Start, Start.AddHours(12));
        // Registered three hours after the window; two uploads then bring events from before the start.
        await SessionWithEventAsync(storage, TenantA, Id(1), before.AddHours(3));
        foreach (var earlier in new[] { before.AddHours(1.5), before.AddMinutes(-5) })
            Assert.NotNull(await storage.IncrementSessionEventCountAsync(TenantA, Id(1), increment: 1, earliestEventTimestamp: earlier));
        var moved = await tables[Constants.TableNames.Sessions].GetEntityAsync<TableEntity>(TenantA, Id(1));
        Assert.Equal(before.AddMinutes(-5), moved.Value.GetDateTimeOffset("StartedAt")!.Value.UtcDateTime);
        // Started after the window and stays there; its key is read along and dropped.
        await SessionWithEventAsync(storage, TenantB, Id(2), before.AddHours(2));
        await SessionWithEventAsync(storage, TenantB, Id(3), after.AddHours(1));

        foreach (var (tenantId, expected) in new[] { ((string?)null, new[] { 1, 3 }), (TenantA, new[] { 1 }), (TenantB, new[] { 3 }) })
        {
            var page = await storage.SearchSessionsByEventPageAsync(tenantId, EventType, after, before, pageSize: 2, continuation: null, hiddenTenantIds: []);
            Assert.Equal(expected.Select(i => Id(i)), page.Items.Select(s => s.SessionId));
            Assert.All(page.Items, s => Assert.InRange(s.StartedAt, after, before));
        }
    }

    [Theory, AzuriteStore]
    public async Task A_session_the_index_names_twice_comes_once_across_tenants(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = await StorageAsync(tables);
        // An event that lands before the registration is keyed by its own time, one after it by the start time.
        var early = new EnrollmentEvent { TenantId = TenantA, SessionId = Id(1), EventType = EventType, Timestamp = Start.AddHours(2), Source = "ImeLogTracker" };
        await storage.UpsertEventTypeIndexBatchAsync(TenantA, Id(1), new[] { early });
        await SessionWithEventAsync(storage, TenantA, Id(1), Start);
        await SessionWithEventAsync(storage, TenantB, Id(2), Start.AddHours(1));

        var page = await storage.SearchSessionsByEventPageAsync(null, EventType, Start, Start.AddHours(3), pageSize: 3, continuation: null, hiddenTenantIds: []);

        Assert.Equal(new[] { Id(1), Id(2) }, page.Items.Select(s => s.SessionId));
        Assert.Null(page.NextRawToken);
    }

    [Theory, AzuriteStore]
    public async Task The_cve_search_keeps_the_sessions_that_started_in_the_window(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = await StorageAsync(tables);
        var now = DateTime.UtcNow;
        async Task WithCve(string tenantId, string sessionId, DateTime startedAt)
        {
            await RegisterAsync(storage, tenantId, sessionId, startedAt);
            await storage.ReplaceCveIndexEntriesAsync(tenantId, sessionId, new List<Dictionary<string, object>>
            {
                new()
                {
                    ["softwareName"] = "App", ["riskLevel"] = "critical",
                    ["vulnerabilities"] = new List<Dictionary<string, object>>
                    {
                        new() { ["cveId"] = Cve, ["cvssScore"] = 9.8, ["cvssSeverity"] = "CRITICAL", ["isKev"] = false },
                    },
                },
            }, previousFindings: null);
        }
        await WithCve(TenantA, Id(1), now.AddDays(-10));
        await WithCve(TenantA, Id(2), now.AddDays(-2));
        await WithCve(TenantB, Id(3), now.AddHours(-1));
        // A device clock ahead of the server: the session "started" after its CVE was found.
        await WithCve(TenantB, Id(4), now.AddHours(9));

        foreach (var (tenantId, expected) in new[] { ((string?)null, new[] { 2, 3, 4 }), (TenantA, new[] { 2 }), (TenantB, new[] { 3, 4 }) })
        {
            var page = await storage.SearchSessionsByCvePageAsync(tenantId, Cve, null, null, now.AddDays(-3), null, 50, null, []);
            Assert.Equal(expected.Select(i => Id(i)), page.Items.Select(h => h.Session.SessionId));
        }
        var ahead = await storage.SearchSessionsByCvePageAsync(null, Cve, null, null, now.AddHours(8), null, 50, null, []);
        Assert.Equal(new[] { Id(4) }, ahead.Items.Select(h => h.Session.SessionId));
        var bounded = await storage.SearchSessionsByCvePageAsync(null, Cve, null, null, now.AddDays(-11), now.AddDays(-1), 50, null, []);
        Assert.Equal(new[] { Id(1), Id(2) }, bounded.Items.Select(h => h.Session.SessionId));

        // The floor on the detection time is the store's work: a row found long before the window is not read at all.
        var index = tables[Constants.TableNames.CveIndex];
        await index.UpdateEntityAsync(
            new TableEntity($"{TenantA}_{Cve}", Id(1)) { ["DetectedAt"] = now.AddDays(-10) }, Azure.ETag.All, TableUpdateMode.Merge);
        var read = new List<string>();
        await foreach (var row in index.QueryAsync<TableEntity>(TableStorageService.BuildCveIndexSearchFilter(null, Cve, now.AddDays(-3))))
            read.Add(row.RowKey);
        Assert.Equal(new[] { Id(2), Id(3), Id(4) }, read);
    }

    [Theory, AzuriteStore]
    public async Task A_serial_number_is_the_stores_to_find_so_one_call_reaches_a_device_behind_the_whole_fleet(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = await StorageAsync(tables);
        for (var i = 0; i < 40; i++)
            await RegisterAsync(storage, TenantA, Id(i), Start.AddMinutes(i));
        // The last tenant of the index holds the device.
        await RegisterAsync(storage, TenantB, Id(77), Start);

        var page = await storage.SearchSessionsPageAsync(tenantId: null, new SessionSearchFilter { SerialNumber = "sn-00000077" }, pageSize: 1, continuation: null, hiddenTenantIds: []);

        Assert.Equal(new[] { Id(77) }, page.Items.Select(s => s.SessionId));
        Assert.Null(page.NextRawToken);
        Assert.Equal(1, page.Scan!.ExaminedRows);
    }

    [Theory, AzuriteStore]
    public async Task A_name_matches_from_its_start_in_the_usual_spellings_and_a_version_without_its_commit(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = await StorageAsync(tables);
        const string commit = "4dfc34bc4ede4e7e84f1a3e436d06e0a3575406e";
        var devices = new (string Name, string Manufacturer, string Model, string AgentVersion)[]
        {
            ("DESKTOP-TEST01", "Dell Inc.", "Latitude 7440", $"2.0.1520+{commit}"),
            ("WW-TEST02", "Dell Inc.", "Dell Pro 14 Plus PB14250", $"2.0.152+{commit}"),
            ("Kiosk-1", "LENOVO", "ThinkPad T14 Gen 6", "2.0.1520"),
            ("LAPTOP-7", "HP", "HP EliteBook 840 G8 Notebook PC", $"2.0.1521+{commit}"),
            ("SURFACE-2", "Microsoft Corporation", "Surface Laptop 5", $"2.0.15200+{commit}"),
        };
        for (var i = 0; i < devices.Length; i++)
        {
            var d = devices[i];
            await RegisterAsync(storage, TenantA, Id(i), Start.AddMinutes(-i), deviceName: d.Name,
                manufacturer: d.Manufacturer, model: d.Model, agentVersion: d.AgentVersion);
            await storage.UpsertDeviceSnapshotAsync(TenantA, Id(i), new[]
            {
                new EnrollmentEvent { EventType = "tpm_status", Timestamp = Start, Data = new Dictionary<string, object> { ["specVersion"] = "2.0" } },
            });
        }

        var cases = new (SessionSearchFilter Filter, int[] Expected)[]
        {
            (new() { Manufacturer = "Dell" }, [0, 1]),
            (new() { Manufacturer = "dell" }, [0, 1]),
            (new() { Manufacturer = "Dell Inc." }, [0, 1]),
            (new() { Manufacturer = "Lenovo" }, [2]),
            (new() { Manufacturer = "Microsoft" }, [4]),
            (new() { Manufacturer = "Inc." }, []),
            (new() { Model = "Latitude" }, [0]),
            (new() { Model = "Surface Laptop" }, [4]),
            (new() { Manufacturer = "Dell", Model = "Latitude" }, [0]),
            (new() { DeviceName = "desktop-" }, [0]),
            (new() { DeviceName = "kiosk" }, [2]),
            (new() { DeviceName = "DESKTOP-TEST01" }, [0]),
            (new() { AgentVersion = "2.0.1520" }, [0, 2]),
            (new() { AgentVersion = $"2.0.1520+{commit}" }, [0]),
            (new() { AgentVersion = "2.0.152" }, [1]),
            (new() { AgentVersion = "2.0" }, []),
            // The fixture's serial is "SN-" and the first eight characters of the session id.
            (new() { SerialNumber = "SN-00000003" }, [3]),
            (new() { SerialNumber = " sn-00000003 " }, [3]),
            (new() { SerialNumber = "SN-0000000" }, []),
            (new() { SerialNumber = "SN-00000000", Manufacturer = "Dell" }, [0]),
            (new() { AgentVersionPrefix = "2.0.152" }, [0, 1, 2, 3, 4]),
        };
        foreach (var (filter, expected) in cases)
        {
            var asked = $"{filter.SerialNumber}|{filter.Manufacturer}|{filter.Model}|{filter.DeviceName}|{filter.AgentVersion}|{filter.AgentVersionPrefix}";
            var ids = expected.Select(i => Id(i)).ToList();

            var scan = await storage.SearchSessionsPageAsync(TenantA, filter, 50, null, []);
            Assert.True(ids.SequenceEqual(scan.Items.Select(s => s.SessionId)), $"search {asked}: {string.Join(", ", scan.Items.Select(s => s.DeviceName))}");

            var raw = await storage.SearchSessionsRawPageAsync(TenantA, filter, 50, null, []);
            Assert.True(ids.SequenceEqual(raw.Items.Select(r => r["SessionId"] as string)), $"raw rows {asked}");

            // The device-property search reads the sessions by key and checks the same filters itself.
            filter.DeviceProperties = new Dictionary<string, string> { ["tpm_status.specVersion"] = "2.0" };
            var snapshot = await storage.SearchSessionsPageAsync(TenantA, filter, 50, null, []);
            Assert.True(ids.SequenceEqual(snapshot.Items.Select(s => s.SessionId).Order(StringComparer.Ordinal)), $"device properties {asked}");
        }
    }
}
