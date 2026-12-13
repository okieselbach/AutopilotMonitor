using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// The endpoint rows of a tenant against real Table Storage semantics: what a merge without a read keeps, what the
/// range of the read holds, and that the rows share a table with the counter rows without either reader seeing the
/// rows of the other. A table double accepts any filter text and any key.
/// </summary>
[Trait("Category", Azurite.Category)]
public class TenantDeviceEndpointStorageTests
{
    private const string Tenant = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string OtherTenant = "7b7b46b3-41c3-4a3a-8b2c-7e0a2b3c4d5e";

    private const string Preferred = "devices.example.net";
    private const string Fallback = "fallback.example.net";

    private static readonly DateTime First = new(2026, 12, 13, 5, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Second = First.AddHours(1);
    private static readonly DateTime Third = First.AddHours(2);

    private static readonly string[] Tables = { Constants.TableNames.PlatformStats };

    private static TableStorageService Storage(AzuriteTables tables)
    {
        var service = new Mock<TableServiceClient>();
        foreach (var table in Tables)
            service.Setup(s => s.GetTableClient(table)).Returns(tables[table]);
        return new TableStorageService(service.Object, NullLogger<TableStorageService>.Instance);
    }

    private static async Task<List<TableEntity>> RowsAsync(AzuriteTables tables)
    {
        var rows = new List<TableEntity>();
        await foreach (var row in tables[Constants.TableNames.PlatformStats].QueryAsync<TableEntity>())
            rows.Add(row);
        return rows;
    }

    /// <summary>The endpoint rows in a fixed order; the read itself promises none.</summary>
    private static async Task<List<TenantDeviceEndpointItem>> ReadAsync(TableStorageService storage)
        => (await storage.GetAllTenantDeviceEndpointsAsync())
            .OrderBy(item => item.TenantId, StringComparer.Ordinal)
            .ThenBy(item => item.Host, StringComparer.Ordinal)
            .ToList();

    [Theory, AzuriteStore]
    public async Task A_sighting_becomes_one_row_in_the_partition_of_the_tenant(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = Storage(tables);

        await storage.RecordTenantDeviceEndpointAsync(Tenant, Fallback, First, "2.0.1600", "dns");

        // The key is what the offboarding wipe (the partition of the tenant) and the range of the read rely on.
        var row = Assert.Single(await RowsAsync(tables));
        Assert.Equal(Tenant, row.PartitionKey);
        Assert.Equal("endpoint|fallback.example.net", row.RowKey);

        var item = Assert.Single(await storage.GetAllTenantDeviceEndpointsAsync());
        Assert.Equal(Tenant, item.TenantId);
        Assert.Equal(Fallback, item.Host);
        Assert.Equal(First, item.LastSeenAt);
        Assert.Equal(DateTimeKind.Utc, item.LastSeenAt.Kind);
        Assert.Equal("2.0.1600", item.LastAgentVersion);
        Assert.Equal(First, item.LastFallbackAt);
        Assert.Equal(DateTimeKind.Utc, item.LastFallbackAt!.Value.Kind);
        Assert.Equal("dns", item.LastFallbackReason);
    }

    [Theory, AzuriteStore]
    public async Task A_sighting_without_version_and_finding_carries_neither(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = Storage(tables);

        await storage.RecordTenantDeviceEndpointAsync(Tenant, Preferred, First, agentVersion: null, fallbackReason: null);

        var item = Assert.Single(await storage.GetAllTenantDeviceEndpointsAsync());
        Assert.Equal(Preferred, item.Host);
        Assert.Equal(First, item.LastSeenAt);
        Assert.Null(item.LastAgentVersion);
        Assert.Null(item.LastFallbackAt);
        Assert.Null(item.LastFallbackReason);
    }

    [Theory, AzuriteStore]
    public async Task A_later_sighting_moves_the_time_and_keeps_what_it_does_not_name(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = Storage(tables);

        await storage.RecordTenantDeviceEndpointAsync(Tenant, Fallback, First, "2.0.1600", "dns");
        await storage.RecordTenantDeviceEndpointAsync(Tenant, Fallback, Second, agentVersion: null, fallbackReason: null);

        var item = Assert.Single(await storage.GetAllTenantDeviceEndpointsAsync());
        Assert.Equal(Second, item.LastSeenAt);
        Assert.Equal("2.0.1600", item.LastAgentVersion);
        Assert.Equal(First, item.LastFallbackAt);
        Assert.Equal("dns", item.LastFallbackReason);

        await storage.RecordTenantDeviceEndpointAsync(Tenant, Fallback, Third, "2.0.1601", "timeout");

        item = Assert.Single(await storage.GetAllTenantDeviceEndpointsAsync());
        Assert.Equal(Third, item.LastSeenAt);
        Assert.Equal("2.0.1601", item.LastAgentVersion);
        Assert.Equal(Third, item.LastFallbackAt);
        Assert.Equal("timeout", item.LastFallbackReason);
    }

    [Theory, AzuriteStore]
    public async Task Each_tenant_and_each_address_has_a_row_of_its_own(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = Storage(tables);

        await storage.RecordTenantDeviceEndpointAsync(Tenant, Preferred, First, "2.0.1600", null);
        await storage.RecordTenantDeviceEndpointAsync(Tenant, Fallback, Second, "2.0.1513", "tls");
        await storage.RecordTenantDeviceEndpointAsync(OtherTenant, Preferred, Third, "2.0.1601", null);

        var items = await ReadAsync(storage);
        Assert.Equal(
            new[] { (Tenant, Preferred, First, "2.0.1600"), (Tenant, Fallback, Second, "2.0.1513"), (OtherTenant, Preferred, Third, "2.0.1601") },
            items.Select(item => (item.TenantId, item.Host, item.LastSeenAt, item.LastAgentVersion!)));
        Assert.Equal(new[] { null, "tls", null }, items.Select(item => item.LastFallbackReason));
    }

    [Theory, AzuriteStore]
    public async Task The_read_holds_the_endpoint_rows_and_nothing_else_of_the_table(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = Storage(tables);

        // Hosts at both ends of what a host name can begin with.
        await storage.RecordTenantDeviceEndpointAsync(Tenant, "0.example.net", First, null, null);
        await storage.RecordTenantDeviceEndpointAsync(Tenant, Preferred, First, null, null);
        await storage.RecordTenantDeviceEndpointAsync(Tenant, "zz.example.net", First, null, null);
        // What the table holds beside them: the counter row of the tenant, the seen models and the two platform rows.
        await storage.IncrementTenantStatAsync(Tenant, nameof(TenantStats.TotalEnrollments));
        await storage.RecordSeenDeviceModelsAsync(new[] { "endpoint|model" });
        var table = tables[Constants.TableNames.PlatformStats];
        await table.AddEntityAsync(new TableEntity("global", "current"));
        await table.AddEntityAsync(new TableEntity("global", "rollup-baseline"));
        // Keys next to the range on both sides.
        var besideTheRange = new[] { "endpoin", "endpoint", "endpoint{x", "endpoint}", "endpoint}x", "endpoinu", "Endpoint|x" };
        foreach (var rowKey in besideTheRange)
            await table.AddEntityAsync(new TableEntity(Tenant, rowKey));

        // 3 endpoint rows, the counter row, one model, the two platform rows, the keys beside the range.
        Assert.Equal(3 + 1 + 1 + 2 + besideTheRange.Length, (await RowsAsync(tables)).Count);
        Assert.Equal(
            new[] { "0.example.net", Preferred, "zz.example.net" },
            (await ReadAsync(storage)).Select(item => item.Host));
    }

    [Theory, AzuriteStore]
    public async Task The_readers_of_the_counter_rows_see_no_endpoint_row(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = Storage(tables);

        await storage.IncrementTenantStatAsync(Tenant, nameof(TenantStats.TotalEnrollments));
        await storage.RecordTenantDeviceEndpointAsync(Tenant, Preferred, First, "2.0.1600", null);
        await storage.RecordTenantDeviceEndpointAsync(Tenant, Fallback, First, "2.0.1600", "dns");
        // A tenant whose devices were seen while it has no counter row.
        await storage.RecordTenantDeviceEndpointAsync(OtherTenant, Preferred, First, null, null);

        var counters = Assert.Single(await storage.GetAllTenantStatsAsync());
        Assert.Equal(Tenant, counters.TenantId);
        Assert.Equal(1, counters.TotalEnrollments);
        Assert.Equal(1, (await storage.GetTenantStatsAsync(Tenant))!.TotalEnrollments);
        Assert.True(await storage.TenantHasEnrollmentsAsync(Tenant));
        Assert.Null(await storage.GetTenantStatsAsync(OtherTenant));
        Assert.False(await storage.TenantHasEnrollmentsAsync(OtherTenant));

        // And the counter writer leaves the endpoint rows as they are.
        await storage.IncrementTenantStatAsync(Tenant, nameof(TenantStats.TotalEnrollments));
        Assert.Equal(
            new[] { (Tenant, Preferred), (Tenant, Fallback), (OtherTenant, Preferred) },
            (await ReadAsync(storage)).Select(item => (item.TenantId, item.Host)));
    }

    [Theory, AzuriteStore]
    public async Task What_is_no_host_name_is_refused_before_it_becomes_a_key(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = Storage(tables);

        foreach (var host in new[] { "", "Devices.Example.NET", "x' or '1' eq '1", "devices.example.net/x", "endpoint|x" })
            await Assert.ThrowsAsync<ArgumentException>(
                () => storage.RecordTenantDeviceEndpointAsync(Tenant, host, First, "2.0.1600", "dns"));

        Assert.Empty(await RowsAsync(tables));
    }
}
