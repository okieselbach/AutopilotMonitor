using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using Azure.Data.Tables;
using static AutopilotMonitor.Functions.Tests.Storage.SessionFillFixture;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// Which configuration snapshots survive a prune, on the store's own row order: rows with the production row key,
/// written oldest first and mixed across partitions.
/// </summary>
[Trait("Category", Azurite.Category)]
public class ConfigBackupStorageTests
{
    private const string Busy = "11111111-1111-1111-1111-111111111111";
    private const string Quiet = "22222222-2222-2222-2222-222222222222";
    private const string Platform = "GlobalConfig";

    private static readonly string[] Tables = { Constants.TableNames.ConfigurationBackups };
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    private static async Task<TableConfigBackupRepository> SeedAsync(AzuriteTables tables, params (string Partition, int DaysOld)[] snapshots)
    {
        var sut = new TableConfigBackupRepository(StorageService(tables, Tables));
        foreach (var (partition, daysOld) in snapshots.OrderByDescending(s => s.DaysOld))
        {
            var takenAt = Now.AddDays(-daysOld);
            await sut.UpsertAsync(new ConfigBackupEntry
            {
                PartitionKey = partition, RowKey = TableConfigBackupRepository.BuildRowKey(takenAt), TenantId = partition,
                EntityJson = "{}", ChangedBy = "admin@contoso.com", Source = "api-patch", BackupTakenAt = takenAt,
            });
        }
        return sut;
    }

    /// <summary>The ages left in a partition, newest first.</summary>
    private static async Task<int[]> AgesAsync(TableConfigBackupRepository sut, string partition)
        => (await sut.ListByPartitionAsync(partition, max: 100)).Select(b => (int)(Now - b.BackupTakenAt).TotalDays).ToArray();

    [Theory, AzuriteStore]
    public async Task PruneAll_counts_each_partition_on_its_own_and_drops_what_is_too_old(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var sut = await SeedAsync(tables,
            (Busy, 1), (Busy, 2), (Busy, 3), (Busy, 4), (Busy, 200),
            (Quiet, 89), (Quiet, 91),
            (Platform, 120));

        var deleted = await sut.PruneAllAsync(keep: 3, Now.AddDays(-90));

        Assert.Equal(4, deleted);
        Assert.Equal(new[] { 1, 2, 3 }, await AgesAsync(sut, Busy));
        Assert.Equal(new[] { 89 }, await AgesAsync(sut, Quiet));
        // The newest snapshot goes too: it holds replaced secrets.
        Assert.Empty(await AgesAsync(sut, Platform));
        Assert.Equal(0, await sut.PruneAllAsync(keep: 3, Now.AddDays(-90)));
    }

    [Theory, AzuriteStore]
    public async Task Prune_keeps_the_newest_of_one_partition_and_leaves_the_others_alone(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var sut = await SeedAsync(tables, (Busy, 1), (Busy, 2), (Busy, 200), (Quiet, 5), (Quiet, 6), (Quiet, 7));

        Assert.Equal(1, await sut.PruneAsync(Busy, keep: 2));

        Assert.Equal(new[] { 1, 2 }, await AgesAsync(sut, Busy));
        Assert.Equal(new[] { 5, 6, 7 }, await AgesAsync(sut, Quiet));
    }
}
