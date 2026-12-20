using AutopilotMonitor.Functions.Functions.Sessions;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// The network of a session's location (GeoAsn, GeoAsOrg) against real Table Storage semantics: the geo merge writes it
/// to the session row and its index row, an agent restart (the Replace of a re-registration) keeps it, the session
/// search finds it, and the geographic window read carries the Cloud PC flag it splits on. The rows come from the
/// production writers; a table double would accept any select list.
/// </summary>
[Trait("Category", Azurite.Category)]
public class SessionGeoNetworkStorageTests
{
    private const string Tenant = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string Laptop = "11111111-1111-4111-8111-111111111111";
    private const string CloudPc = "22222222-2222-4222-8222-222222222222";
    private const string OldAgent = "33333333-3333-4333-8333-333333333333";

    private static readonly DateTime StartedAt = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    private static readonly string[] Tables =
    {
        Constants.TableNames.SessionTenantLookup, Constants.TableNames.Sessions, Constants.TableNames.Events,
        Constants.TableNames.SessionsIndex, Constants.TableNames.DeviceSnapshot,
    };

    private static TableStorageService Storage(AzuriteTables tables)
    {
        var service = new Mock<TableServiceClient>();
        foreach (var table in Tables)
            service.Setup(s => s.GetTableClient(table)).Returns(tables[table]);
        return new TableStorageService(service.Object, NullLogger<TableStorageService>.Instance);
    }

    private static async Task RegisterAsync(TableStorageService storage, string sessionId, bool isCloudPc = false)
    {
        var facts = RegisterSessionFunction.BuildServerFacts(
            RegisterSessionServerFactsTests.Request(new Uri("https://devices.example.net/api/agent/register-session")),
            new SecurityValidationResult());
        var stored = await storage.StoreSessionAsync(
            new SessionRegistration
            {
                TenantId = Tenant,
                SessionId = sessionId,
                SerialNumber = "SN-" + sessionId[..4],
                StartedAt = StartedAt,
                IsCloudPc = isCloudPc,
            },
            facts);
        Assert.True(stored, $"session {sessionId} was not stored");
    }

    private static async Task<TableEntity> IndexRowAsync(AzuriteTables tables, string sessionId)
    {
        await foreach (var row in tables[Constants.TableNames.SessionsIndex].QueryAsync<TableEntity>(
                           $"PartitionKey eq '{Tenant}' and SessionId eq '{sessionId}'"))
            return row;
        throw new Xunit.Sdk.XunitException($"no index row for {sessionId}");
    }

    [Theory, AzuriteStore]
    public async Task The_geo_merge_writes_the_network_to_the_session_and_its_index_row(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = Storage(tables);
        await RegisterAsync(storage, Laptop);

        await storage.UpdateSessionGeoAsync(Tenant, Laptop, "DE", "Hesse", "Frankfurt am Main", "50.1155,8.6842",
            "AS64496", "Example Networks GmbH");

        var session = await storage.GetSessionAsync(Tenant, Laptop);
        Assert.NotNull(session);
        Assert.Equal("AS64496", session!.GeoAsn);
        Assert.Equal("Example Networks GmbH", session.GeoAsOrg);
        var index = await IndexRowAsync(tables, Laptop);
        Assert.Equal("AS64496", index.GetString("GeoAsn"));
        Assert.Equal("Example Networks GmbH", index.GetString("GeoAsOrg"));
    }

    [Theory, AzuriteStore]
    public async Task An_agent_restart_keeps_the_network(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = Storage(tables);
        await RegisterAsync(storage, Laptop);
        await storage.UpdateSessionGeoAsync(Tenant, Laptop, "DE", "Hesse", "Frankfurt am Main", "50.1155,8.6842",
            "AS64496", "Example Networks GmbH");

        // The restarted agent registers again: StoreSessionAsync replaces the whole row.
        await RegisterAsync(storage, Laptop);

        var session = await storage.GetSessionAsync(Tenant, Laptop);
        Assert.Equal("AS64496", session!.GeoAsn);
        Assert.Equal("Example Networks GmbH", session.GeoAsOrg);
        Assert.Equal("Frankfurt am Main", session.GeoCity);
        var index = await IndexRowAsync(tables, Laptop);
        Assert.Equal("AS64496", index.GetString("GeoAsn"));
    }

    [Theory, AzuriteStore]
    public async Task A_location_without_a_network_leaves_the_columns_absent(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = Storage(tables);
        await RegisterAsync(storage, OldAgent);

        await storage.UpdateSessionGeoAsync(Tenant, OldAgent, "DE", "Hesse", "Frankfurt am Main", "50.1155,8.6842", null, null);

        var row = (await tables[Constants.TableNames.Sessions].GetEntityAsync<TableEntity>(Tenant, OldAgent)).Value;
        Assert.False(row.ContainsKey("GeoAsn"));
        Assert.False(row.ContainsKey("GeoAsOrg"));
        Assert.Equal(string.Empty, (await storage.GetSessionAsync(Tenant, OldAgent))!.GeoAsn);
    }

    [Theory, AzuriteStore]
    public async Task The_session_search_finds_sessions_by_network_and_by_AS_number(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = Storage(tables);
        await RegisterAsync(storage, Laptop);
        await RegisterAsync(storage, OldAgent);
        await storage.UpdateSessionGeoAsync(Tenant, Laptop, "DE", "Hesse", "Frankfurt am Main", "50.1155,8.6842",
            "AS64496", "Example Networks GmbH");
        await storage.UpdateSessionGeoAsync(Tenant, OldAgent, "DE", "Hesse", "Frankfurt am Main", "50.1155,8.6842", null, null);

        var byName = await storage.SearchSessionsPageAsync(Tenant, new SessionSearchFilter { Q = "network:example" }, pageSize: 50, continuation: null, hiddenTenantIds: []);
        var byNumber = await storage.SearchSessionsPageAsync(Tenant, new SessionSearchFilter { Q = "asn:64496" }, pageSize: 50, continuation: null, hiddenTenantIds: []);

        Assert.Equal(Laptop, Assert.Single(byName.Items).SessionId);
        Assert.Equal(Laptop, Assert.Single(byNumber.Items).SessionId);
    }

    [Theory, AzuriteStore]
    public async Task The_geographic_window_read_carries_the_cloud_pc_flag(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = Storage(tables);
        await RegisterAsync(storage, Laptop);
        await RegisterAsync(storage, CloudPc, isCloudPc: true);
        await storage.UpdateSessionGeoAsync(Tenant, Laptop, "DE", "Hesse", "Frankfurt am Main", "50.1155,8.6842", null, null);
        await storage.UpdateSessionGeoAsync(Tenant, CloudPc, "DE", "Hesse", "Frankfurt am Main", "50.1155,8.6842",
            "AS64497", "Example Cloud Networks");

        var window = await storage.GetGeoWindowSessionsAsync(StartedAt.AddDays(-1), StartedAt.AddDays(1), Tenant);

        Assert.False(Assert.Single(window, s => s.SessionId == Laptop).IsCloudPc);
        Assert.True(Assert.Single(window, s => s.SessionId == CloudPc).IsCloudPc);
    }
}
