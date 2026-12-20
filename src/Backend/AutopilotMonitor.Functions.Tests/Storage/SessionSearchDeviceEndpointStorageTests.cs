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
/// The address filter of the session search against real Table Storage semantics. The rows come from the production
/// writers (the registration's server facts, the session store, the device snapshot), so the column the filter names,
/// the form of the stored host and what <c>eq</c> does with a row that lacks the column are the real ones: a table
/// double accepts any filter text.
/// </summary>
[Trait("Category", Azurite.Category)]
public class SessionSearchDeviceEndpointStorageTests
{
    private const string Tenant = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string OtherTenant = "7b7b46b3-41c3-4a3a-8b2c-7e0a2b3c4d5e";

    private const string Preferred = "devices.example.net";
    private const string Fallback = "fallback.example.net";

    private const string OnPreferred = "11111111-1111-4111-8111-111111111111";
    private const string OnFallback = "22222222-2222-4222-8222-222222222222";
    private const string WithoutAddress = "33333333-3333-4333-8333-333333333333";
    private const string OtherTenantOnPreferred = "44444444-4444-4444-8444-444444444444";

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

    /// <summary>Registers a session the way the registration route does: the address is the host of the request.</summary>
    private static async Task RegisterAsync(
        TableStorageService storage, string tenantId, string sessionId, string? requestUrl, string? fallbackReason = null)
    {
        var facts = RegisterSessionFunction.BuildServerFacts(
            RegisterSessionServerFactsTests.Request(requestUrl == null ? null : new Uri(requestUrl)),
            new SecurityValidationResult());
        var stored = await storage.StoreSessionAsync(
            new SessionRegistration
            {
                TenantId = tenantId,
                SessionId = sessionId,
                SerialNumber = "SN-" + sessionId[..4],
                StartedAt = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
                EndpointFallbackReason = fallbackReason,
            },
            facts);

        // The store reports a failed write as false instead of throwing.
        Assert.True(stored, $"session {sessionId} was not stored");
    }

    private static async Task<TableStorageService> FleetAsync(AzuriteTables tables)
    {
        var storage = Storage(tables);
        await RegisterAsync(storage, Tenant, OnPreferred, "https://Devices.Example.NET/api/agent/register-session");
        await RegisterAsync(storage, Tenant, OnFallback, "https://fallback.example.net/api/agent/register-session", "dns");
        await RegisterAsync(storage, Tenant, WithoutAddress, requestUrl: null);
        await RegisterAsync(storage, OtherTenant, OtherTenantOnPreferred, "https://devices.example.net/api/agent/register-session");
        return storage;
    }

    private static SessionSearchFilter For(string? endpoint) => new() { DeviceEndpoint = endpoint };

    private static async Task<List<string>> IndexRowsAsync(AzuriteTables tables, string? filter)
    {
        var sessionIds = new List<string>();
        await foreach (var row in tables[Constants.TableNames.SessionsIndex].QueryAsync<TableEntity>(filter))
            sessionIds.Add(row.GetString("SessionId") ?? "(no SessionId)");
        sessionIds.Sort(StringComparer.Ordinal);
        return sessionIds;
    }

    [Theory, AzuriteStore]
    public async Task The_pushed_filter_alone_selects_the_rows_of_the_host(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        await FleetAsync(tables);

        // No filter at all reads every row: the four registrations are there.
        Assert.Equal(
            new[] { OnPreferred, OnFallback, WithoutAddress, OtherTenantOnPreferred },
            await IndexRowsAsync(tables, TableStorageService.BuildSearchScanFilter(tenantId: null, new SessionSearchFilter())));

        Assert.Equal(
            new[] { OnPreferred },
            await IndexRowsAsync(tables, TableStorageService.BuildSearchScanFilter(Tenant, For(" DEVICES.Example.NET "))));
        Assert.Equal(
            new[] { OnPreferred, OtherTenantOnPreferred },
            await IndexRowsAsync(tables, TableStorageService.BuildSearchScanFilter(tenantId: null, For(Preferred))));
        Assert.Equal(
            new[] { OnFallback },
            await IndexRowsAsync(tables, TableStorageService.BuildSearchScanFilter(Tenant, For(Fallback))));
    }

    [Theory, AzuriteStore]
    public async Task A_quote_in_the_host_is_a_literal_the_table_accepts_and_matches_nothing(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        await FleetAsync(tables);

        Assert.Empty(await IndexRowsAsync(tables, TableStorageService.BuildSearchScanFilter(tenantId: null, For("x' or '1' eq '1"))));
    }

    [Theory, AzuriteStore]
    public async Task The_search_returns_the_sessions_of_the_host_with_address_and_reason(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = await FleetAsync(tables);

        var onFallback = await storage.SearchSessionsPageAsync(Tenant, For("Fallback.Example.Net"), pageSize: 50, continuation: null, hiddenTenantIds: []);
        var onPreferred = await storage.SearchSessionsPageAsync(Tenant, For(Preferred), pageSize: 50, continuation: null, hiddenTenantIds: []);
        var all = await storage.SearchSessionsPageAsync(Tenant, new SessionSearchFilter(), pageSize: 50, continuation: null, hiddenTenantIds: []);

        var found = Assert.Single(onFallback.Items);
        Assert.Equal(OnFallback, found.SessionId);
        Assert.Equal(Fallback, found.DeviceEndpoint);
        Assert.Equal("dns", found.EndpointFallbackReason);

        var preferred = Assert.Single(onPreferred.Items);
        Assert.Equal(OnPreferred, preferred.SessionId);
        Assert.Equal(Preferred, preferred.DeviceEndpoint);
        Assert.Null(preferred.EndpointFallbackReason);

        Assert.Equal(
            new[] { OnPreferred, OnFallback, WithoutAddress },
            all.Items.Select(s => s.SessionId).Order(StringComparer.Ordinal));
    }

    [Theory, AzuriteStore]
    public async Task The_raw_rows_are_narrowed_the_same_way(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = await FleetAsync(tables);

        var page = await storage.SearchSessionsRawPageAsync(Tenant, For(Fallback), pageSize: 50, continuation: null, hiddenTenantIds: []);

        var row = Assert.Single(page.Items);
        Assert.Equal(OnFallback, row["SessionId"]);
        Assert.Equal(Fallback, row["DeviceEndpoint"]);
        Assert.Equal("dns", row["EndpointFallbackReason"]);
    }

    [Theory, AzuriteStore]
    public async Task The_device_property_search_narrows_by_the_host_as_well(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = await FleetAsync(tables);
        var tpm = new EnrollmentEvent
        {
            EventType = "tpm_status",
            Timestamp = DateTime.UtcNow,
            Data = new Dictionary<string, object> { ["specVersion"] = "2.0" },
        };
        foreach (var sessionId in new[] { OnPreferred, OnFallback, WithoutAddress })
            await storage.UpsertDeviceSnapshotAsync(Tenant, sessionId, new[] { tpm });
        var withTpm = new Dictionary<string, string> { ["tpm_status.specVersion"] = "2.0" };

        var onPreferred = await storage.SearchSessionsPageAsync(
            Tenant, new SessionSearchFilter { DeviceEndpoint = Preferred, DeviceProperties = withTpm }, pageSize: 50, continuation: null, hiddenTenantIds: []);
        var all = await storage.SearchSessionsPageAsync(
            Tenant, new SessionSearchFilter { DeviceProperties = withTpm }, pageSize: 50, continuation: null, hiddenTenantIds: []);

        Assert.Equal(new[] { OnPreferred }, onPreferred.Items.Select(s => s.SessionId));
        Assert.Equal(
            new[] { OnPreferred, OnFallback, WithoutAddress },
            all.Items.Select(s => s.SessionId).Order(StringComparer.Ordinal));
    }
}
