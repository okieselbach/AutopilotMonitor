using System.Net.Sockets;
using System.Reflection;
using Azure.Data.Tables;
using Xunit.Sdk;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// Tests against real Table Storage semantics on the Azurite emulator: conditional writes, transactions, what a merge
/// does with a null column — behaviour a mock cannot show. A theory takes the store as a string from
/// <see cref="MemoryStoreAttribute"/> and/or <see cref="AzuriteStoreAttribute"/>; each test works on tables of its own
/// (<see cref="AzuriteTables"/>).
/// <para>
/// A test class with an Azurite row carries <c>[Trait("Category", Azurite.Category)]</c>: the CI job
/// <c>storage-semantics</c>, the one that provides the emulator, selects by it (<see cref="AzuriteSelectionTests"/>
/// keeps both true). Locally: start the emulator (<c>npm --prefix tools/local-dev run azurite</c>) and run
/// <c>dotnet test --filter Category=Azurite</c>.
/// </para>
/// </summary>
internal static class Azurite
{
    /// <summary>Trait value of every test class with an Azurite row; the CI job filters on it.</summary>
    public const string Category = "Azurite";

    /// <summary>Set to <c>1</c> where an emulator is guaranteed (CI): a missing one then fails instead of skipping.</summary>
    public const string RequireVariable = "AM_REQUIRE_AZURITE";

    /// <summary>Theory value of the in-memory double.</summary>
    public const string Memory = "memory";

    /// <summary>Theory value of the emulator.</summary>
    public const string Emulator = "azurite";

    // Only ever the local emulator: these tests create and drop tables and must never reach a real account.
    public const string ConnectionString = "UseDevelopmentStorage=true";

    private static readonly Lazy<bool> Listening = new(() =>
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

    public static bool Reachable => Listening.Value;

    public static bool Required => Environment.GetEnvironmentVariable(RequireVariable) == "1";
}

/// <summary>Theory row: the in-memory double, always.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class MemoryStoreAttribute : DataAttribute
{
    public override IEnumerable<object[]> GetData(MethodInfo testMethod)
    {
        yield return new object[] { Azurite.Memory };
    }
}

/// <summary>
/// Theory row: the Azurite emulator. Skipped, and shown as skipped, when none listens on 127.0.0.1:10002, unless
/// <see cref="Azurite.RequireVariable"/> is set: there a missing emulator fails the run instead of passing it with
/// nothing tested.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class AzuriteStoreAttribute : DataAttribute
{
    public AzuriteStoreAttribute()
    {
        if (!Azurite.Reachable && !Azurite.Required)
            Skip = "Azurite is not reachable on 127.0.0.1:10002; start it with: npm --prefix tools/local-dev run azurite";
    }

    public override IEnumerable<object[]> GetData(MethodInfo testMethod)
    {
        yield return new object[] { Azurite.Emulator };
    }
}

/// <summary>
/// Emulator tables of one test, addressed by their production names: each gets a unique physical name, so tests run in
/// parallel and never touch the tables of a local development setup, and all of them are dropped on dispose.
/// </summary>
internal sealed class AzuriteTables : IAsyncDisposable
{
    private readonly Dictionary<string, TableClient> _clients;

    private AzuriteTables(Dictionary<string, TableClient> clients) => _clients = clients;

    public static async Task<AzuriteTables> CreateAsync(IEnumerable<string> names)
    {
        var service = new TableServiceClient(Azurite.ConnectionString);
        var prefix = "T" + Guid.NewGuid().ToString("N")[..12];
        var clients = new Dictionary<string, TableClient>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var client = service.GetTableClient(prefix + name);
            await client.CreateIfNotExistsAsync();
            clients[name] = client;
        }
        return new AzuriteTables(clients);
    }

    public TableClient this[string name] => _clients[name];

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients.Values)
            await client.DeleteAsync();
    }
}
