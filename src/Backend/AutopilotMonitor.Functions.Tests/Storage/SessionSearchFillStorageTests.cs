using AutopilotMonitor.Functions.Pagination;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Pagination;
using Azure.Data.Tables;
using static AutopilotMonitor.Functions.Tests.Storage.SessionFillFixture;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// The session search fills its pages against real Table Storage semantics: the time window reaches the store
/// as a range of the index key, a filter the store cannot apply no longer shortens a page, the opted-out tenant
/// is left out while the page fills, and free text keeps the depth per call it had. The rows come from the
/// production writer, so the index key is the one the registration computes from the start time.
/// </summary>
[Trait("Category", Azurite.Category)]
public class SessionSearchFillStorageTests
{
    private const string Tenant = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";

    /// <summary>Sorts before <see cref="Tenant"/>: in a platform scan its rows come first.</summary>
    private const string OptedOut = "5a5a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";

    private static readonly DateTime WindowStart = new(2026, 12, 13, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime WindowEnd = new(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);

    private static readonly string[] Tables =
    {
        Constants.TableNames.SessionTenantLookup, Constants.TableNames.Sessions, Constants.TableNames.Events,
        Constants.TableNames.SessionsIndex, Constants.TableNames.DeviceSnapshot, Constants.TableNames.TenantConfiguration,
    };

    private static TableStorageService Storage(AzuriteTables tables) => SessionFillFixture.StorageService(tables, Tables);

    private static async Task<List<string>> IndexRowsAsync(AzuriteTables tables, string? filter)
    {
        var sessionIds = new List<string>();
        await foreach (var row in tables[Constants.TableNames.SessionsIndex].QueryAsync<TableEntity>(filter))
            sessionIds.Add(row.GetString("SessionId") ?? "(no SessionId)");
        return sessionIds;
    }

    [Theory, AzuriteStore]
    public async Task The_window_reaches_the_store_as_a_key_range_one_second_wider_than_the_exact_check(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = Storage(tables);
        var startedAt = new[]
        {
            WindowStart.AddSeconds(-2), WindowStart.AddMilliseconds(-500), WindowStart, WindowStart.AddHours(30),
            WindowEnd, WindowEnd.AddMilliseconds(500), WindowEnd.AddSeconds(2),
        };
        await ConfigureTenantsAsync(tables, Tenant);
        for (var i = 0; i < startedAt.Length; i++)
            await RegisterAsync(storage, Tenant, Id(i), startedAt[i]);
        var window = new SessionSearchFilter { StartedAfter = WindowStart, StartedBefore = WindowEnd };

        // The store alone keeps everything within a second of the window, newest first.
        Assert.Equal(
            new[] { Id(5), Id(4), Id(3), Id(2), Id(1) },
            await IndexRowsAsync(tables, TableStorageService.BuildSearchScanFilter(Tenant, window)));
        Assert.Equal(
            new[] { Id(5), Id(4), Id(3), Id(2), Id(1) },
            await IndexRowsAsync(tables, TableStorageService.BuildSearchScanFilter(tenantId: null, window)));

        // The search keeps the exact bounds, both inclusive, in the tenant and on the platform.
        foreach (var tenantId in new[] { Tenant, null })
        {
            var page = await storage.SearchSessionsPageAsync(tenantId, window, pageSize: 50, continuation: null, hiddenTenantIds: []);
            Assert.Equal(new[] { Id(4), Id(3), Id(2) }, page.Items.Select(s => s.SessionId));
            Assert.Null(page.NextRawToken);
        }

        // One bound alone.
        var since = await storage.SearchSessionsPageAsync(
            Tenant, new SessionSearchFilter { StartedAfter = WindowEnd }, pageSize: 50, continuation: null, hiddenTenantIds: []);
        Assert.Equal(new[] { Id(6), Id(5), Id(4) }, since.Items.Select(s => s.SessionId));
        var until = await storage.SearchSessionsPageAsync(
            Tenant, new SessionSearchFilter { StartedBefore = WindowStart }, pageSize: 50, continuation: null, hiddenTenantIds: []);
        Assert.Equal(new[] { Id(2), Id(1), Id(0) }, until.Items.Select(s => s.SessionId));
    }

    [Theory, AzuriteStore]
    public async Task A_filter_the_store_cannot_apply_fills_every_page_and_the_walk_brings_each_match_once(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = Storage(tables);
        // Thirty sessions an hour apart; every third is a Cloud PC, a flag only the client check reads.
        for (var i = 0; i < 30; i++)
            await RegisterAsync(storage, Tenant, Id(i), WindowStart.AddHours(i), isCloudPc: i % 3 == 0);
        var cloudPcs = new SessionSearchFilter { IsCloudPc = true };
        var expected = Enumerable.Range(0, 30).Where(i => i % 3 == 0).Reverse().Select(i => Id(i)).ToList();

        var pages = await WalkAsync(cursor =>
            storage.SearchSessionsPageAsync(Tenant, cloudPcs, pageSize: 3, cursor, hiddenTenantIds: []));

        Assert.Equal(expected, pages.SelectMany(p => p.Items).Select(s => s.SessionId));
        Assert.Equal(new[] { 3, 3, 3, 1 }, pages.Select(p => p.Items.Count));
        Assert.All(pages, p => Assert.False(p.Partial));

        // The raw rows come the same way.
        var raw = await WalkAsync(cursor =>
            storage.SearchSessionsRawPageAsync(Tenant, cloudPcs, pageSize: 3, cursor, hiddenTenantIds: []));
        Assert.Equal(expected, raw.SelectMany(p => p.Items).Select(r => r["SessionId"] as string));
        Assert.Equal(new[] { 3, 3, 3, 1 }, raw.Select(p => p.Items.Count));
    }

    [Theory, AzuriteStore]
    public async Task The_opted_out_tenant_is_left_out_while_the_page_fills(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = Storage(tables);
        await ConfigureTenantsAsync(tables, OptedOut, Tenant);
        for (var i = 0; i < 10; i++)
            await RegisterAsync(storage, OptedOut, Id(i, '5'), WindowStart.AddHours(i));
        for (var i = 0; i < 6; i++)
            await RegisterAsync(storage, Tenant, Id(i), WindowStart.AddHours(i));
        var visible = Enumerable.Range(0, 6).Reverse().Select(i => Id(i)).ToList();
        var hidden = new[] { OptedOut.ToUpperInvariant() };

        var pages = await WalkAsync(cursor =>
            storage.SearchSessionsPageAsync(tenantId: null, new SessionSearchFilter(), pageSize: 4, cursor, hidden), mergesTenants: true);

        Assert.Equal(new[] { 4, 2 }, pages.Select(p => p.Items.Count));
        Assert.Equal(visible, pages.SelectMany(p => p.Items).Select(s => s.SessionId));

        var raw = await WalkAsync(cursor =>
            storage.SearchSessionsRawPageAsync(tenantId: null, new SessionSearchFilter(), pageSize: 4, cursor, hidden), mergesTenants: true);
        Assert.Equal(visible, raw.SelectMany(p => p.Items).Select(r => r["SessionId"] as string));

        // Nothing hidden: both tenants, newest first.
        var all = await storage.SearchSessionsPageAsync(tenantId: null, new SessionSearchFilter(), pageSize: 50, continuation: null, hiddenTenantIds: []);
        Assert.Equal(16, all.Items.Count);
        Assert.Equal(all.Items.Select(s => s.StartedAt).OrderDescending(), all.Items.Select(s => s.StartedAt));
    }

    [Theory, AzuriteStore]
    public async Task A_platform_search_brings_the_newest_sessions_of_all_tenants_first(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = Storage(tables);
        await ConfigureTenantsAsync(tables, OptedOut, Tenant);
        // The tenant that sorts first has the many old sessions, the other the few new ones.
        for (var i = 0; i < 20; i++)
            await RegisterAsync(storage, OptedOut, Id(i), WindowStart.AddHours(i), isCloudPc: i % 4 == 0);
        for (var i = 20; i < 24; i++)
            await RegisterAsync(storage, Tenant, Id(i), WindowStart.AddHours(i), isCloudPc: i % 4 == 0);

        var first = await storage.SearchSessionsPageAsync(tenantId: null, new SessionSearchFilter(), pageSize: 6, continuation: null, hiddenTenantIds: []);
        Assert.Equal(new[] { 23, 22, 21, 20, 19, 18 }.Select(i => Id(i)), first.Items.Select(s => s.SessionId));
        // The look-ahead row comes with the page: one read, seven rows.
        Assert.Equal((7, 1), (first.Scan!.ExaminedRows, first.Scan.StorePages));

        // A filter the store cannot apply, inside a window: every page but the last is full, each match comes once.
        var cloudPcs = new SessionSearchFilter { IsCloudPc = true, StartedAfter = WindowStart.AddHours(1) };
        var expected = new[] { 20, 16, 12, 8, 4 }.Select(i => Id(i)).ToList();
        foreach (var pageSize in new[] { 1, 2, 3, 50 })
        {
            var pages = await WalkAsync(cursor =>
                storage.SearchSessionsPageAsync(tenantId: null, cloudPcs, pageSize, cursor, hiddenTenantIds: []), mergesTenants: true);
            Assert.Equal(expected, pages.SelectMany(p => p.Items).Select(s => s.SessionId));
            Assert.All(pages.SkipLast(1), p => Assert.Equal(pageSize, p.Items.Count));
            var raw = await WalkAsync(cursor =>
                storage.SearchSessionsRawPageAsync(tenantId: null, cloudPcs, pageSize, cursor, hiddenTenantIds: []), mergesTenants: true);
            Assert.Equal(expected, raw.SelectMany(p => p.Items).Select(r => r["SessionId"] as string));
        }

        // Free text keeps the store's order: tenant after tenant, its cursor a store page.
        var text = await WalkAsync(cursor =>
            storage.SearchSessionsPageAsync(tenantId: null, new SessionSearchFilter { Q = "desk" }, pageSize: 10, cursor, hiddenTenantIds: []));
        Assert.Equal(24, text.Sum(p => p.Items.Count));
        Assert.Equal(Id(19), text[0].Items[0].SessionId);
    }

    [Theory, AzuriteStore]
    public async Task The_device_property_search_leaves_the_opted_out_tenant_out_as_well(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = Storage(tables);
        var tpm = new EnrollmentEvent
        {
            EventType = "tpm_status",
            Timestamp = DateTime.UtcNow,
            Data = new Dictionary<string, object> { ["specVersion"] = "2.0" },
        };
        foreach (var (tenantId, sessionId) in new[] { (OptedOut, Id(1, '5')), (Tenant, Id(1)), (Tenant, Id(2)) })
        {
            await RegisterAsync(storage, tenantId, sessionId, WindowStart);
            await storage.UpsertDeviceSnapshotAsync(tenantId, sessionId, new[] { tpm });
        }
        var withTpm = new SessionSearchFilter { DeviceProperties = new Dictionary<string, string> { ["tpm_status.specVersion"] = "2.0" } };

        var hidden = await storage.SearchSessionsPageAsync(tenantId: null, withTpm, pageSize: 50, continuation: null, hiddenTenantIds: [OptedOut]);
        var all = await storage.SearchSessionsPageAsync(tenantId: null, withTpm, pageSize: 50, continuation: null, hiddenTenantIds: []);

        Assert.Equal(new[] { Id(1), Id(2) }, hidden.Items.Select(s => s.SessionId).Order(StringComparer.Ordinal));
        Assert.Equal(3, all.Items.Count);
    }

    [Theory, AzuriteStore]
    public async Task A_free_text_call_looks_at_ten_rows_per_requested_item_and_says_when_it_stopped_early(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = Storage(tables);
        // Forty sessions an hour apart; the name matches on every fifteenth.
        for (var i = 0; i < 40; i++)
            await RegisterAsync(storage, Tenant, Id(i), WindowStart.AddHours(i), deviceName: i % 15 == 0 ? $"KIOSK-{i}" : $"DESK-{i}");
        var kiosk = new SessionSearchFilter { Q = "kiosk" };

        var first = await storage.SearchSessionsPageAsync(Tenant, kiosk, pageSize: 3, continuation: null, hiddenTenantIds: []);

        // Thirty rows (newest 39 down to 10) hold two of the three matches: the page says it ended early.
        Assert.Equal(new[] { Id(30), Id(15) }, first.Items.Select(s => s.SessionId));
        Assert.True(first.Partial);
        Assert.Equal("rows", first.Scan!.StopReason);
        Assert.Equal(30, first.Scan.ExaminedRows);
        Assert.NotNull(first.NextRawToken);

        var second = await storage.SearchSessionsPageAsync(Tenant, kiosk, pageSize: 3, first.NextRawToken, hiddenTenantIds: []);
        Assert.Equal(new[] { Id(0) }, second.Items.Select(s => s.SessionId));
        Assert.False(second.Partial);
        Assert.Null(second.NextRawToken);
    }
}
