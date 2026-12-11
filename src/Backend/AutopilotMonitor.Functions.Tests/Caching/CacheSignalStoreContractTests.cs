using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Caching;
using AutopilotMonitor.Functions.Tests.Storage;
using AutopilotMonitor.Shared;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.Caching;

/// <summary>
/// The store of the change signals against the table on Azurite and against the in-memory double
/// the listener and write-site tests use: both rows of each theory must agree, which is what makes
/// the answers of those tests worth anything.
/// </summary>
[Trait("Category", Azurite.Category)]
public class CacheSignalStoreContractTests
{
    private static readonly DateTime T0 = new(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly AzuriteTables? _tables;

        private Fixture(AzuriteTables? tables) => _tables = tables;

        public ICacheSignalStore Store { get; private set; } = null!;

        /// <summary>The clock of the writer: the time the next rows are keyed by.</summary>
        public DateTime Now { get; set; } = T0;

        public static async Task<Fixture> CreateAsync(string store)
        {
            if (store == Azurite.Memory)
            {
                var memory = new Fixture(null);
                memory.Store = new InMemoryCacheSignalStore { UtcNow = () => memory.Now };
                return memory;
            }

            var tables = await AzuriteTables.CreateAsync(new[] { Constants.TableNames.CacheSignals });
            var emulator = new Fixture(tables);
            emulator.Store = new CacheSignalStore(Storage(tables[Constants.TableNames.CacheSignals])) { UtcNow = () => emulator.Now };
            return emulator;
        }

        public Task AddAsync(params CacheSignal[] signals) => Store.AddAsync(signals, "process-a", "portal", CancellationToken.None);

        /// <summary>Every stored row from <paramref name="sinceUtc"/> on, without its random key.</summary>
        public async Task<(DateTime RaisedUtc, CacheSignal Signal, string Origin, string Role)[]> ReadAsync(DateTime sinceUtc)
            => (await Store.ReadSinceAsync(sinceUtc, CancellationToken.None))
                .Select(row => (row.RaisedUtc, row.Signal, row.Origin, row.Role))
                .ToArray();

        public ValueTask DisposeAsync() => _tables?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    private static TableStorageService Storage(TableClient table)
    {
        var service = new Mock<TableServiceClient>();
        service.Setup(s => s.GetTableClient(Constants.TableNames.CacheSignals)).Returns(table);
        return new TableStorageService(service.Object, NullLogger<TableStorageService>.Instance);
    }

    private static CacheSignal Config(int n) => new(CacheSignalArea.TenantConfiguration, $"tenant-{n:D3}");

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_signal_comes_back_with_its_time_area_scope_origin_and_role(string store)
    {
        await using var f = await Fixture.CreateAsync(store);
        var signal = new CacheSignal(CacheSignalArea.GatherRules, CacheSignalScope.Global);

        await f.AddAsync(signal);

        var row = Assert.Single(await f.Store.ReadSinceAsync(T0, CancellationToken.None));
        Assert.Equal((T0, signal, "process-a", "portal"), (row.RaisedUtc, row.Signal, row.Origin, row.Role));
        Assert.StartsWith(CacheSignalStore.KeyPrefix(T0) + "-", row.RowKey);
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_batch_larger_than_one_transaction_is_stored_completely(string store)
    {
        await using var f = await Fixture.CreateAsync(store);
        var signals = Enumerable.Range(0, 250).Select(Config).ToArray();

        await f.AddAsync(signals);

        var read = await f.ReadAsync(T0);
        Assert.Equal(signals.OrderBy(s => s.Scope, StringComparer.Ordinal), read.Select(r => r.Signal).OrderBy(s => s.Scope, StringComparer.Ordinal));
        Assert.All(read, row => Assert.Equal(T0, row.RaisedUtc));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_read_returns_the_rows_keyed_at_or_after_its_point_in_time_oldest_first(string store)
    {
        await using var f = await Fixture.CreateAsync(store);
        // Written out of order: the answer is ordered by the key, not by arrival.
        foreach (var seconds in new[] { 20, 0, 10 })
        {
            f.Now = T0.AddSeconds(seconds);
            await f.AddAsync(Config(seconds));
        }

        var read = await f.ReadAsync(T0.AddSeconds(10));

        Assert.Equal(new[] { (T0.AddSeconds(10), Config(10)), (T0.AddSeconds(20), Config(20)) }, read.Select(r => (r.RaisedUtc, r.Signal)));
        Assert.Empty(await f.ReadAsync(T0.AddSeconds(20).AddTicks(1)));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Deleting_removes_the_rows_keyed_before_the_cutoff_and_no_other(string store)
    {
        await using var f = await Fixture.CreateAsync(store);
        foreach (var seconds in new[] { 0, 10, 20 })
        {
            f.Now = T0.AddSeconds(seconds);
            await f.AddAsync(Config(seconds));
        }

        Assert.Equal(1, await f.Store.DeleteOlderThanAsync(T0.AddSeconds(10)));
        Assert.Equal(0, await f.Store.DeleteOlderThanAsync(T0.AddSeconds(10)));

        Assert.Equal(new[] { Config(10), Config(20) }, (await f.ReadAsync(DateTime.MinValue)).Select(r => r.Signal));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Deleting_takes_more_rows_than_one_transaction_holds(string store)
    {
        await using var f = await Fixture.CreateAsync(store);
        await f.AddAsync(Enumerable.Range(0, 150).Select(Config).ToArray());
        f.Now = T0.AddDays(1);
        await f.AddAsync(Config(999));

        Assert.Equal(150, await f.Store.DeleteOlderThanAsync(T0.AddHours(1)));

        Assert.Equal(new[] { Config(999) }, (await f.ReadAsync(DateTime.MinValue)).Select(r => r.Signal));
    }

    [Fact]
    public async Task A_row_this_build_cannot_read_is_passed_over()
    {
        // Rows as another build, or a hand, may have left them: no time in the key, no area, no scope.
        var key = CacheSignalStore.KeyPrefix(T0);
        var table = RuleCatalogCacheTests.MockTableClientReturning(new[]
        {
            new TableEntity(CacheSignalStore.Partition, "not-a-time") { ["Area"] = CacheSignalArea.GatherRules, ["Scope"] = "global" },
            new TableEntity(CacheSignalStore.Partition, key + "-a") { ["Scope"] = "global" },
            new TableEntity(CacheSignalStore.Partition, key + "-b") { ["Area"] = CacheSignalArea.AdminConfiguration },
        });
        var store = new CacheSignalStore(Storage(table.Object));

        var row = Assert.Single(await store.ReadSinceAsync(DateTime.MinValue, CancellationToken.None));

        // Without a scope a row names every key of its area; origin and role are empty, not null.
        Assert.Equal(new StoredCacheSignal(key + "-b", T0, new CacheSignal(CacheSignalArea.AdminConfiguration, CacheSignalScope.All), "", ""), row);
    }
}
