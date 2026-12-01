using System.Net.Sockets;
using System.Reflection;
using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Functions.Services.PrincipalRename;
using Azure;
using Azure.Data.Tables;
using Xunit.Sdk;

namespace AutopilotMonitor.Functions.Tests.PrincipalRename;

/// <summary>The stores a storage-semantics test runs against.</summary>
internal static class RenameStores
{
    public const string Memory = "memory";
    public const string Azurite = "azurite";

    // Only ever the local emulator: these tests create and drop tables and must never reach a real account.
    public const string EmulatorConnectionString = "UseDevelopmentStorage=true";

    private static readonly Lazy<bool> EmulatorListening = new(() =>
    {
        try
        {
            using var client = new TcpClient();
            return client.ConnectAsync("127.0.0.1", 10002).Wait(TimeSpan.FromMilliseconds(500)) && client.Connected;
        }
        catch (Exception)
        {
            return false;
        }
    });

    public static bool AzuriteReachable => EmulatorListening.Value;
}

/// <summary>Theory row: the in-memory store, always.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class MemoryStoreAttribute : DataAttribute
{
    public override IEnumerable<object[]> GetData(MethodInfo testMethod)
    {
        yield return new object[] { RenameStores.Memory };
    }
}

/// <summary>
/// Theory row: the Table Storage store against the local Azurite emulator. Skipped, and shown as skipped, when no
/// emulator listens on 127.0.0.1:10002 (<c>npm --prefix tools/local-dev run azurite</c> starts one), unless
/// <c>AM_REQUIRE_AZURITE=1</c>: the CI job that provides the emulator sets it, so a missing one fails the run there
/// instead of passing it with nothing tested.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class AzuriteStoreAttribute : DataAttribute
{
    public AzuriteStoreAttribute()
    {
        if (!RenameStores.AzuriteReachable && Environment.GetEnvironmentVariable("AM_REQUIRE_AZURITE") != "1")
            Skip = "Azurite is not reachable on 127.0.0.1:10002; start it with: npm --prefix tools/local-dev run azurite";
    }

    public override IEnumerable<object[]> GetData(MethodInfo testMethod)
    {
        yield return new object[] { RenameStores.Azurite };
    }
}

/// <summary>
/// One store per test: the in-memory double, or the real store on emulator tables of its own (unique names, dropped on
/// dispose), behind an <see cref="InterceptingRenameStore"/>. Seeding, revoking and changing rows go to the store
/// underneath, unconditionally, the way an admin's write would land between the code's read and its write.
/// </summary>
internal sealed class RenameStoreFixture : IAsyncDisposable
{
    private readonly InMemoryRenameStore? _memory;
    private readonly Dictionary<RenameTable, TableClient>? _tables;

    private RenameStoreFixture(IPrincipalRenameStore inner, InMemoryRenameStore? memory, Dictionary<RenameTable, TableClient>? tables)
    {
        Store = new InterceptingRenameStore(inner);
        _memory = memory;
        _tables = tables;
    }

    public InterceptingRenameStore Store { get; }

    public static async Task<RenameStoreFixture> CreateAsync(string kind)
    {
        if (kind == RenameStores.Memory)
        {
            var memory = new InMemoryRenameStore();
            return new RenameStoreFixture(memory, memory, null);
        }

        var service = new TableServiceClient(RenameStores.EmulatorConnectionString);
        var prefix = "Rn" + Guid.NewGuid().ToString("N")[..12];
        var tables = new Dictionary<RenameTable, TableClient>();
        foreach (var table in Enum.GetValues<RenameTable>())
        {
            var client = service.GetTableClient(prefix + table);
            await client.CreateIfNotExistsAsync();
            tables[table] = client;
        }
        return new RenameStoreFixture(new TablePrincipalRenameStore(table => tables[table]), null, tables);
    }

    public async Task SeedAsync(RenameTable table, TableEntity row)
    {
        if (_memory != null)
            _memory.Seed(table, row);
        else
            await _tables![table].UpsertEntityAsync(row, TableUpdateMode.Replace);
    }

    /// <summary>An admin deletes the row (a revoke).</summary>
    public async Task RemoveAsync(RenameTable table, string partitionKey, string rowKey)
    {
        if (_memory != null)
            _memory.Remove(table, partitionKey, rowKey);
        else
            await _tables![table].DeleteEntityAsync(partitionKey, rowKey, ETag.All);
    }

    /// <summary>An admin edits one column of the row; its ETag changes.</summary>
    public async Task ChangeAsync(RenameTable table, string partitionKey, string rowKey, string column, object value)
    {
        if (_memory != null)
        {
            _memory.Change(table, partitionKey, rowKey, column, value);
            return;
        }
        var patch = new TableEntity(partitionKey, rowKey) { [column] = value };
        await _tables![table].UpdateEntityAsync(patch, ETag.All, TableUpdateMode.Merge);
    }

    public Task<TableEntity?> GetAsync(RenameTable table, string partitionKey, string rowKey)
        => Store.GetAsync(table, partitionKey, rowKey);

    public async ValueTask DisposeAsync()
    {
        if (_tables == null)
            return;
        foreach (var client in _tables.Values)
            await client.DeleteAsync();
    }
}
