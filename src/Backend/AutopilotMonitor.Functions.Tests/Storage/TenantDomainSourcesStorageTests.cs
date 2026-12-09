using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// The two projected partition reads behind the tenant editor's domain list, against real Table Storage semantics:
/// the rows come from the production writers, and a query with <c>select</c> returns only the listed column.
/// </summary>
[Trait("Category", Azurite.Category)]
public class TenantDomainSourcesStorageTests
{
    private const string TenantId = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string OtherTenantId = "7b7b46b3-41c3-4a3a-8b2c-7e0a2b3c4d5e";

    private static TableStorageService Storage(AzuriteTables tables, string table)
    {
        var service = new Mock<TableServiceClient>();
        service.Setup(s => s.GetTableClient(table)).Returns(tables[table]);
        return new TableStorageService(service.Object, NullLogger<TableStorageService>.Instance);
    }

    [Theory, AzuriteStore]
    public async Task Sign_in_names_are_the_tenants_distinct_persons(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(new[] { Constants.TableNames.UserActivity });
        var storage = Storage(tables, Constants.TableNames.UserActivity);
        await storage.RecordUserLoginAsync(TenantId, "Alice@Contoso.com", "Alice", "oid-1");
        await storage.RecordUserLoginAsync(TenantId, "alice@contoso.com", "Alice", "oid-1");
        await storage.RecordUserLoginAsync(TenantId, "bob@contoso.onmicrosoft.com", "Bob", "oid-2");
        await storage.RecordUserLoginAsync(TenantId, Constants.PrincipalKeys.ForApplication("11111111-2222-3333-4444-555555555555"), null, "oid-3");
        await storage.RecordUserLoginAsync(OtherTenantId, "eve@fabrikam.com", "Eve", "oid-4");

        var upns = await storage.GetSignInUpnsAsync(TenantId.ToUpperInvariant());

        Assert.Equal(new[] { "alice@contoso.com", "bob@contoso.onmicrosoft.com" }, upns.Order(StringComparer.Ordinal));
    }

    private static EnrollmentEvent Profile(string domain) => new()
    {
        EventType = Constants.EventTypes.AutopilotProfile,
        Timestamp = DateTime.UtcNow,
        Data = new Dictionary<string, object>
        {
            ["PolicyJsonCache"] = "{\r\n  \"CloudAssignedTenantDomain\": \"" + domain + "\",\r\n  \"CloudAssignedTenantId\": \"" + TenantId + "\"\r\n}",
            ["ProfileAvailable"] = "1",
            ["diagnosticsRegistry"] = new Dictionary<string, object> { ["CloudAssignedTenantDomain"] = domain, ["TenantId"] = TenantId },
        },
    };

    private static EnrollmentEvent Tpm() => new()
    {
        EventType = "tpm_status",
        Timestamp = DateTime.UtcNow,
        Data = new Dictionary<string, object> { ["specVersion"] = "2.0" },
    };

    private static async Task<TableStorageService> DevicesAsync(AzuriteTables tables)
    {
        var storage = Storage(tables, Constants.TableNames.DeviceSnapshot);
        await storage.UpsertDeviceSnapshotAsync(TenantId, Guid.NewGuid().ToString(), new[] { Profile("contoso.onmicrosoft.com"), Tpm() });
        await storage.UpsertDeviceSnapshotAsync(TenantId, Guid.NewGuid().ToString(), new[] { Profile("contoso.com") });
        await storage.UpsertDeviceSnapshotAsync(TenantId, Guid.NewGuid().ToString(), new[] { Profile("Contoso.com") });
        // A session whose agent sent no profile (Device Preparation).
        await storage.UpsertDeviceSnapshotAsync(TenantId, Guid.NewGuid().ToString(), new[] { Tpm() });
        await storage.UpsertDeviceSnapshotAsync(OtherTenantId, Guid.NewGuid().ToString(), new[] { Profile("fabrikam.com") });
        return storage;
    }

    [Theory, AzuriteStore]
    public async Task Autopilot_profile_domains_are_read_from_every_device_record_of_the_tenant(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(new[] { Constants.TableNames.DeviceSnapshot });
        var storage = await DevicesAsync(tables);

        var (domains, read, capped) = await storage.GetAutopilotProfileTenantDomainsAsync(TenantId, maxRecords: 10);

        Assert.Equal(new[] { "contoso.com", "contoso.onmicrosoft.com" }, domains.Select(d => d.ToLowerInvariant()).Order(StringComparer.Ordinal));
        Assert.Equal(4, read);
        Assert.False(capped);
    }

    [Theory, AzuriteStore]
    public async Task The_read_stops_at_its_limit_and_says_so(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(new[] { Constants.TableNames.DeviceSnapshot });
        var storage = await DevicesAsync(tables);

        var (_, read, capped) = await storage.GetAutopilotProfileTenantDomainsAsync(TenantId, maxRecords: 3);
        var (_, readAll, cappedAtExactCount) = await storage.GetAutopilotProfileTenantDomainsAsync(TenantId, maxRecords: 4);

        Assert.Equal(3, read);
        Assert.True(capped);
        Assert.Equal(4, readAll);
        Assert.False(cappedAtExactCount);
    }
}
