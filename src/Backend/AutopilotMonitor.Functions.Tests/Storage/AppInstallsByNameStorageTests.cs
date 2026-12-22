using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// The installs of one app across every tenant against real Table Storage semantics: the rows come from the production
/// writer, so the column the filter names, the quote in a name and the case-sensitive compare are the real ones.
/// </summary>
[Trait("Category", Azurite.Category)]
public class AppInstallsByNameStorageTests
{
    private const string TenantA = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string TenantB = "7b7b46b3-41c3-4a3a-8b2c-7e0a2b3c4d5e";

    private static readonly DateTime Since = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly string[] Tables =
    {
        Constants.TableNames.AppInstallSummaries, Constants.TableNames.TenantConfiguration, Constants.TableNames.PlatformStats,
    };

    [Theory]
    [AzuriteStore]
    public async Task FindsTheWrittenName_InEveryTenant_InsideTheWindow(string _)
    {
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = SessionFillFixture.StorageService(tables, Tables);
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await tables[Constants.TableNames.TenantConfiguration].AddEntityAsync(new TableEntity(tenant, "config"));
            await tables[Constants.TableNames.PlatformStats].AddEntityAsync(new TableEntity(tenant, "current") { ["TotalEnrollments"] = 1L });
        }
        await InstallAsync(storage, TenantA, "a-hit", "Bob's Tool (x64)", Since.AddDays(1), "Failed");
        await InstallAsync(storage, TenantA, "a-other", "Bob's Tool", Since.AddDays(1));
        await InstallAsync(storage, TenantA, "a-before", "Bob's Tool (x64)", Since.AddDays(-1));
        await InstallAsync(storage, TenantB, "b-hit", "Bob's Tool (x64)", Since.AddDays(2));
        await InstallAsync(storage, TenantB, "b-case", "BOB'S TOOL (X64)", Since.AddDays(2));

        var rows = await storage.GetAppInstallsByNameAcrossTenantsAsync(Since, "Bob's Tool (x64)");

        Assert.Equal(
            new[] { (TenantA, "a-hit", "Failed"), (TenantB, "b-hit", "Succeeded") },
            rows.Select(r => (r.TenantId, r.SessionId, r.Status)).Order());
    }

    private static async Task InstallAsync(TableStorageService storage, string tenantId, string sessionId, string appName, DateTime startedAt, string status = "Succeeded")
        => Assert.True(await storage.StoreAppInstallSummaryAsync(new AppInstallSummary
        {
            TenantId = tenantId,
            SessionId = sessionId,
            AppName = appName,
            Status = status,
            StartedAt = startedAt,
            CompletedAt = startedAt.AddMinutes(1),
            DurationSeconds = 60,
        }));
}
