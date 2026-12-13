using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// The first increment of a platform counter in a table without the platform row. The storage client refuses a
/// value it cannot store before the request leaves, which a table double never shows.
/// </summary>
[Trait("Category", Azurite.Category)]
public class PlatformStatFirstIncrementStorageTests
{
    private static TableStorageService Storage(AzuriteTables tables)
    {
        var service = new Mock<TableServiceClient>();
        service.Setup(s => s.GetTableClient(Constants.TableNames.PlatformStats)).Returns(tables[Constants.TableNames.PlatformStats]);
        return new TableStorageService(service.Object, NullLogger<TableStorageService>.Instance);
    }

    [Theory, AzuriteStore]
    public async Task The_first_increment_creates_the_platform_row_and_later_ones_add_to_it(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(new[] { Constants.TableNames.PlatformStats });
        var storage = Storage(tables);

        await storage.IncrementPlatformStatAsync("IssuesDetected", 3);

        var created = await storage.GetPlatformStatsAsync();
        Assert.NotNull(created);
        Assert.Equal(3, created!.IssuesDetected);
        Assert.Equal(0, created.TotalEnrollments);
        // No rollup has run yet: the row reads as never computed.
        Assert.Equal(DateTime.MinValue, created.LastFullCompute);

        await storage.IncrementPlatformStatAsync("IssuesDetected", 2);

        Assert.Equal(5, (await storage.GetPlatformStatsAsync())!.IssuesDetected);
    }
}
