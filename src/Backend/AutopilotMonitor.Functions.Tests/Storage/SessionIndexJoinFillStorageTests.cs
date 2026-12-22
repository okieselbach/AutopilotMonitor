using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using Azure.Data.Tables;
using static AutopilotMonitor.Functions.Tests.Storage.SessionFillFixture;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// The searches that join an index row to its session (by event type, by CVE, by device property) fill their pages
/// against real Table Storage semantics: rows of a deleted session, of an opted-out tenant and rows a filter drops are
/// passed over while the page fills, every page but the last is full and the last is never empty, a session the index
/// names twice comes once per call, and the session reads stop where the page is full. The index rows come from the
/// production writers.
/// </summary>
[Trait("Category", Azurite.Category)]
public class SessionIndexJoinFillStorageTests
{
    private const string Tenant = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";

    /// <summary>Sorts before <see cref="Tenant"/>: in a platform scan its rows come first.</summary>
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

    private static Task WithEventAsync(TableStorageService storage, string tenantId, string sessionId, DateTime at)
        => storage.UpsertEventTypeIndexBatchAsync(tenantId, sessionId, new[]
        {
            new EnrollmentEvent
            {
                TenantId = tenantId, SessionId = sessionId, EventType = EventType, Timestamp = at,
                Severity = EventSeverity.Error, Source = "IME",
            },
        });

    /// <summary>One program of a vulnerability report with <see cref="Cve"/> at the given score.</summary>
    private static Dictionary<string, object> Finding(string software, double cvss) => new()
    {
        ["softwareName"] = software,
        ["riskLevel"] = cvss >= 9 ? "critical" : "medium",
        ["vulnerabilities"] = new List<Dictionary<string, object>>
        {
            new()
            {
                ["cveId"] = Cve, ["cvssScore"] = cvss, ["cvssSeverity"] = cvss >= 9 ? "CRITICAL" : "MEDIUM", ["isKev"] = false,
            },
        },
    };

    private static Task WithCveAsync(TableStorageService storage, string tenantId, string sessionId, params Dictionary<string, object>[] findings)
        => storage.ReplaceCveIndexEntriesAsync(tenantId, sessionId, findings.ToList(), previousFindings: null);

    private static EnrollmentEvent Tpm(string specVersion) => new()
    {
        EventType = "tpm_status",
        Timestamp = DateTime.UtcNow,
        Data = new Dictionary<string, object> { ["specVersion"] = specVersion },
    };

    /// <summary>A session deleted after its index rows were written: the index row stays, the session row is gone.</summary>
    private static Task DeleteSessionRowAsync(AzuriteTables tables, string tenantId, string sessionId)
        => tables[Constants.TableNames.Sessions].DeleteEntityAsync(tenantId, sessionId);

    [Theory, AzuriteStore]
    public async Task The_event_search_fills_every_page_past_deleted_sessions_and_the_opted_out_tenant(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = StorageService(tables, Tables);
        await ConfigureTenantsAsync(tables, OptedOut, Tenant);
        for (var i = 0; i < 5; i++)
        {
            await RegisterAsync(storage, OptedOut, Id(i, '5'), Start.AddHours(i));
            await WithEventAsync(storage, OptedOut, Id(i, '5'), Start.AddHours(i).AddMinutes(5));
        }
        for (var i = 0; i < 12; i++)
        {
            await RegisterAsync(storage, Tenant, Id(i), Start.AddHours(i));
            await WithEventAsync(storage, Tenant, Id(i), Start.AddHours(i).AddMinutes(5));
        }
        foreach (var i in new[] { 1, 5, 9 })
            await DeleteSessionRowAsync(tables, Tenant, Id(i));
        // Newest first: the index key is the inverted start time.
        var visible = new[] { 11, 10, 8, 7, 6, 4, 3, 2, 0 }.Select(i => Id(i)).ToList();

        var pages = await WalkAsync(cursor => storage.SearchSessionsByEventPageAsync(
            tenantId: null, EventType, null, null, pageSize: 3, cursor, hiddenTenantIds: [OptedOut.ToUpperInvariant()]), mergesTenants: true);

        Assert.Equal(new[] { 3, 3, 3 }, pages.Select(p => p.Items.Count));
        Assert.Equal(visible, pages.SelectMany(p => p.Items).Select(s => s.SessionId));
        Assert.All(pages, p => Assert.False(p.Partial));

        // In the tenant the same sessions come; with nothing hidden the opted-out tenant's sort in by their start.
        var tenant = await WalkAsync(cursor => storage.SearchSessionsByEventPageAsync(
            Tenant, EventType, null, null, pageSize: 4, cursor, hiddenTenantIds: []));
        Assert.Equal(visible, tenant.SelectMany(p => p.Items).Select(s => s.SessionId));
        var all = await storage.SearchSessionsByEventPageAsync(tenantId: null, EventType, null, null, pageSize: 50, continuation: null, hiddenTenantIds: []);
        Assert.Equal(14, all.Items.Count);
        Assert.Equal(all.Items.Select(s => s.StartedAt).OrderDescending(), all.Items.Select(s => s.StartedAt));
    }

    [Theory, AzuriteStore]
    public async Task A_session_the_index_names_twice_comes_once_per_call(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = StorageService(tables, Tables);
        // An event that lands before the registration is keyed by its own time, one after it by the start time:
        // two index rows for one session, with another session's row between them.
        await WithEventAsync(storage, Tenant, Id(1), Start.AddHours(2));
        await RegisterAsync(storage, Tenant, Id(1), Start);
        await WithEventAsync(storage, Tenant, Id(1), Start.AddHours(2));
        await RegisterAsync(storage, Tenant, Id(2), Start.AddHours(1));
        await WithEventAsync(storage, Tenant, Id(2), Start.AddHours(1));
        var rows = new List<string>();
        await foreach (var row in tables[Constants.TableNames.EventTypeIndex].QueryAsync<TableEntity>())
            rows.Add(row.GetString("SessionId")!);
        Assert.Equal(new[] { Id(1), Id(2), Id(1) }, rows);

        var page = await storage.SearchSessionsByEventPageAsync(Tenant, EventType, null, null, pageSize: 2, continuation: null, hiddenTenantIds: []);

        Assert.Equal(new[] { Id(1), Id(2) }, page.Items.Select(s => s.SessionId));
        Assert.Null(page.NextRawToken);
    }

    [Theory, AzuriteStore]
    public async Task The_session_reads_stop_where_the_page_is_full(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var writer = StorageService(tables, Tables);
        await ConfigureTenantsAsync(tables, OptedOut, Tenant);
        for (var i = 0; i < 3; i++)
        {
            await RegisterAsync(writer, OptedOut, Id(i, '5'), Start.AddHours(i));
            await WithEventAsync(writer, OptedOut, Id(i, '5'), Start.AddHours(i));
        }
        for (var i = 0; i < 40; i++)
        {
            await RegisterAsync(writer, Tenant, Id(i), Start.AddHours(i));
            await WithEventAsync(writer, Tenant, Id(i), Start.AddHours(i));
        }
        var reads = 0;
        var reader = StorageService(tables, Tables, CountingPointReads(tables[Constants.TableNames.Sessions], () => Interlocked.Increment(ref reads)));

        var page = await reader.SearchSessionsByEventPageAsync(tenantId: null, EventType, null, null, pageSize: 3, continuation: null, hiddenTenantIds: [OptedOut]);

        Assert.Equal(new[] { Id(39), Id(38), Id(37) }, page.Items.Select(s => s.SessionId));
        Assert.NotNull(page.NextRawToken);
        // Four sessions make the page and its look-ahead; one batch of reads covers them, not the forty rows.
        Assert.InRange(reads, 4, 10);
    }

    [Theory, AzuriteStore]
    public async Task The_cve_search_fills_every_page_and_each_row_brings_the_exposure_on_its_own_device(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = StorageService(tables, Tables);
        for (var i = 0; i < 3; i++)
        {
            await RegisterAsync(storage, OptedOut, Id(i, '5'), Start.AddHours(i));
            await WithCveAsync(storage, OptedOut, Id(i, '5'), Finding("Hidden", 9.8));
        }
        for (var i = 0; i < 10; i++)
        {
            await RegisterAsync(storage, Tenant, Id(i), Start.AddHours(i));
            // Even sessions carry the CVE at 9.8, odd ones at 5.0; session 4 carries it under two programs.
            if (i == 4)
                await WithCveAsync(storage, Tenant, Id(i), Finding("App-4", 9.8), Finding("Other-4", 7.5));
            else
                await WithCveAsync(storage, Tenant, Id(i), Finding($"App-{i}", i % 2 == 0 ? 9.8 : 5.0));
        }
        await DeleteSessionRowAsync(tables, Tenant, Id(6));
        // The index key is the session id: ascending.
        var expected = new[] { 0, 2, 4, 8 };

        var pages = await WalkAsync(cursor => storage.SearchSessionsByCvePageAsync(
            tenantId: null, Cve, minCvssScore: 9.0, overallRisk: null, null, null, pageSize: 2, cursor, hiddenTenantIds: [OptedOut]));

        Assert.Equal(new[] { 2, 2 }, pages.Select(p => p.Items.Count));
        var hits = pages.SelectMany(p => p.Items).ToList();
        Assert.Equal(expected.Select(i => Id(i)), hits.Select(h => h.Session.SessionId));
        Assert.Equal(expected.Select(i => $"App-{i}"), hits.Select(h => h.Exposure.SoftwareName));
        Assert.All(hits, h => Assert.Equal(9.8, h.Exposure.CvssScore));

        // Without the score floor every remaining session comes once, the opted-out ones only when nothing is hidden.
        var any = await storage.SearchSessionsByCvePageAsync(Tenant, Cve, null, null, null, null, pageSize: 50, continuation: null, hiddenTenantIds: []);
        Assert.Equal(9, any.Items.Count);
        var all = await storage.SearchSessionsByCvePageAsync(null, Cve, null, null, null, null, pageSize: 50, continuation: null, hiddenTenantIds: []);
        Assert.Equal(12, all.Items.Count);
    }

    [Theory, AzuriteStore]
    public async Task The_device_property_search_fills_every_page_past_rows_the_session_filters_drop(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = StorageService(tables, Tables);
        for (var i = 0; i < 20; i++)
        {
            await RegisterAsync(storage, Tenant, Id(i), Start.AddHours(i), isCloudPc: i % 2 == 0);
            await storage.UpsertDeviceSnapshotAsync(Tenant, Id(i), new[] { Tpm(i % 3 == 0 ? "1.2" : "2.0") });
        }
        await DeleteSessionRowAsync(tables, Tenant, Id(2));
        var filter = new SessionSearchFilter
        {
            IsCloudPc = true,
            DeviceProperties = new Dictionary<string, string> { ["tpm_status.specVersion"] = "2.0" },
        };

        var pages = await WalkAsync(cursor => storage.SearchSessionsPageAsync(Tenant, filter, pageSize: 2, cursor, hiddenTenantIds: []));

        // TPM 2.0 (not a multiple of three), a Cloud PC (even), still there (not 2); the snapshot key is the session id.
        Assert.Equal(new[] { 2, 2, 1 }, pages.Select(p => p.Items.Count));
        Assert.Equal(new[] { 4, 8, 10, 14, 16 }.Select(i => Id(i)), pages.SelectMany(p => p.Items).Select(s => s.SessionId));
    }
}
