using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// Which rows each audit view shows, against real Table Storage semantics: the filters nest an "or" inside a chain of
/// "and", which a comparison of filter text cannot judge. The rows go through the production writer.
/// </summary>
[Trait("Category", Azurite.Category)]
public class AuditLogVisibilityStorageTests
{
    private const string Tenant = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string Admin = "admin@contoso.com";
    private const string Maintenance = "System.Maintenance";

    private static readonly string[] Tables = { Constants.TableNames.AuditLogs, Constants.TableNames.TenantConfiguration };

    private static async Task<TableStorageService> StorageAsync(AzuriteTables tables)
    {
        var service = new Mock<TableServiceClient>();
        foreach (var table in Tables)
            service.Setup(s => s.GetTableClient(table)).Returns(tables[table]);
        var storage = new TableStorageService(service.Object, NullLogger<TableStorageService>.Instance);
        await tables[Constants.TableNames.TenantConfiguration].AddEntityAsync(new TableEntity(Tenant, "config"));

        async Task Write(string action, string entityType, string entityId, string performedBy)
            => Assert.True(await storage.LogAuditEntryAsync(Tenant, action, entityType, entityId, performedBy));

        await Write("PATCH", "TenantConfiguration", "configuration", Admin);
        await Write("CREATE", "DeviceBlock", "blocked by the event limit", Maintenance);
        await Write("CREATE", "DeviceBlock", "blocked by an operator", "operator@contoso.com");
        await Write("SessionTimeout", "Session", "3 sessions", Maintenance);
        await Write("SessionStalled", "Session", "2 sessions", Maintenance);
        await Write("deletion_started", "Session", "started by the retention", Maintenance);
        await Write("deletion_completed", "Session", "completed for the retention", SessionDeletionHandler.RetentionPerformer);
        await Write("deletion_started", "Session", "started by an admin", Admin);
        await Write("deletion_completed", "Session", "completed for an admin", $"system (admin: {Admin})");
        return storage;
    }

    private static readonly string[] Always =
    {
        "configuration", "blocked by the event limit", "blocked by an operator",
    };

    private static readonly (string Name, bool ExcludeDeletions, bool ExcludeRetention, string[] More)[] Views =
    {
        ("every action", false, false, new[] { "completed for the retention", "started by an admin", "completed for an admin" }),
        ("without deletions (the page's default)", true, false, Array.Empty<string>()),
        ("without the retention's own deletions", false, true, new[] { "started by an admin", "completed for an admin" }),
    };

    [Theory]
    [AzuriteStore]
    public async Task Every_view_shows_an_automatic_device_block_and_no_other_maintenance_row(string store)
    {
        Assert.Equal(Azurite.Emulator, store);
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = await StorageAsync(tables);

        foreach (var (view, excludeDeletions, excludeRetention, more) in Views)
        {
            var filters = new AuditLogQueryFilters { ExcludeRetentionDeletions = excludeRetention };
            var expected = Always.Concat(more).OrderBy(id => id, StringComparer.Ordinal).ToArray();

            var tenant = await storage.GetAuditLogsPageAsync(Tenant, null, null, pageSize: 50, continuation: null, excludeDeletions, filters);
            var platform = await storage.GetAllAuditLogsPageAsync(null, null, pageSize: 50, continuation: null, excludeDeletions, filters);

            Assert.True(expected.SequenceEqual(Ids(tenant.Items)), $"tenant, {view}: {string.Join(" | ", Ids(tenant.Items))}");
            Assert.True(expected.SequenceEqual(Ids(platform.Items)), $"platform, {view}: {string.Join(" | ", Ids(platform.Items))}");
        }
    }

    private static string[] Ids(IEnumerable<AuditLogEntry> rows)
        => rows.Select(row => row.EntityId).OrderBy(id => id, StringComparer.Ordinal).ToArray();
}
