using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models.Offboarding;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// The read of the whole offboarding trail against real Table Storage semantics: marker and pointer rows share the
/// table and never show up as offboardings, and the row key brings the oldest one first.
/// </summary>
[Trait("Category", Azurite.Category)]
public class OffboardingHistoryStorageTests
{
    private const string Tenant = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string OtherTenant = "7b7b46b3-41c3-4a3a-8b2c-7e0a2b3c4d5e";

    private static readonly DateTime First = new(2026, 11, 3, 13, 11, 11, DateTimeKind.Utc);
    private static readonly DateTime Second = First.AddDays(40);

    private static OffboardingHistoryEntry Entry(string tenantId, DateTime at) => new()
    {
        PartitionKey = Constants.OffboardingPartitionKeys.History,
        RowKey = $"{at:yyyyMMddHHmmssfff}_{tenantId}",
        TenantId = tenantId,
        DomainName = "contoso.example",
        OffboardedAt = at,
        Status = "Completed",
        DeletedRowCountsJson = "{\"SessionTombstones\":16}",
        CascadeSessionsEnqueued = 16,
    };

    [Theory, AzuriteStore]
    public async Task The_trail_holds_every_history_row_and_no_marker_or_pointer(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(new[] { Constants.TableNames.OffboardingAudit });
        var service = new Mock<TableServiceClient>();
        service.Setup(s => s.GetTableClient(Constants.TableNames.OffboardingAudit)).Returns(tables[Constants.TableNames.OffboardingAudit]);
        var repo = new TableOffboardingAuditRepository(
            new TableStorageService(service.Object, NullLogger<TableStorageService>.Instance));

        await repo.InsertHistoryAsync(Entry(OtherTenant, Second));
        await repo.InsertHistoryAsync(Entry(Tenant, First));
        await repo.InsertMarkerAsync(new OffboardingMarkerEntry
        {
            PartitionKey = Constants.OffboardingPartitionKeys.Marker, RowKey = Tenant, TenantId = Tenant, InitiatedAt = First,
        });
        await repo.InsertByTenantPointerAsync(new OffboardingByTenantPointer
        {
            PartitionKey = Constants.OffboardingPartitionKeys.ByTenant, RowKey = Tenant, TenantId = Tenant,
            LatestHistoryRowKey = Entry(Tenant, First).RowKey, LatestUpdatedAt = First,
        });

        var trail = new List<OffboardingHistoryEntry>();
        await foreach (var entry in repo.QueryHistoryAsync())
            trail.Add(entry);

        Assert.Equal(new[] { (Tenant, First), (OtherTenant, Second) }, trail.Select(e => (e.TenantId, e.OffboardedAt)));
        Assert.Equal(DateTimeKind.Utc, trail[0].OffboardedAt.Kind);
        Assert.Equal("contoso.example", trail[0].DomainName);
        Assert.Equal("{\"SessionTombstones\":16}", trail[0].DeletedRowCountsJson);
        Assert.Equal(16, trail[0].CascadeSessionsEnqueued);
    }
}
