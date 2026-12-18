using AutopilotMonitor.Functions.Functions.Sessions;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Functions.Services.SessionCopy;
using AutopilotMonitor.Functions.Tests.Storage;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Deletion;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.SessionCopy;

/// <summary>
/// A copy end to end against real Table Storage semantics: the source written by the production writers, the dry
/// run, the copy with its token, the read-back the deletion of the copy would do, and a failed write that leaves
/// nothing behind, its software inventory counter included.
/// </summary>
[Trait("Category", Azurite.Category)]
public class SessionCopyStorageTests
{
    private const string SourceTenant = "aaaaaaaa-0000-4000-8000-000000000001";
    private const string TargetTenant = "bbbbbbbb-0000-4000-8000-000000000002";
    private const string SourceSession = "cccccccc-0000-4000-8000-000000000003";
    private const string Actor = "ga@example.test";

    private static readonly DateTime Started = new(2026, 11, 2, 8, 0, 0, DateTimeKind.Utc);

    private static readonly SoftwareInventoryItem VpnClient = new()
    {
        NormalizedVendor = "contoso", NormalizedName = "contoso vpn client", NormalizedVersion = "1.0",
        DisplayName = "Contoso VPN Client", Publisher = "Contoso Ltd", RegistrySource = "HKLM", NormalizationConfidence = "high",
    };

    private static readonly string[] Tables = SessionCopyTables.Known
        .Concat(new[] { Constants.TableNames.SoftwareInventory, Constants.TableNames.SessionTombstones })
        .ToArray();

    [Theory, AzuriteStore]
    public async Task A_copy_writes_every_row_once_and_its_token_writes_nothing_twice(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = Storage(tables);
        await SeedSourceAsync(storage);
        var service = Service(storage, storage);

        var dryRun = (await service.CopyAsync(SourceSession, Body(), Actor, CancellationToken.None)).Response!;
        Assert.True(dryRun.Outcome == SessionCopyOutcomes.Planned, Describe(dryRun));
        Assert.Null(await storage.GetSessionAsync(TargetTenant, dryRun.NewSessionId));

        var copy = await service.CopyAsync(SourceSession, Body(dryRun.PlanToken), Actor, CancellationToken.None);
        var copied = copy.Response!;
        Assert.True(copied.Outcome == SessionCopyOutcomes.Copied, copy.Error ?? Describe(copied));
        Assert.True(copied.Verification!.Ok, string.Join("; ", copied.Verification.Problems));
        var newSession = copied.NewSessionId;

        var session = await storage.GetSessionAsync(TargetTenant, newSession);
        Assert.NotNull(session);
        Assert.Equal(SessionStatus.Succeeded, session!.Status);
        Assert.StartsWith("DESKTOP-", session.DeviceName);

        var events = await RowsAsync(tables[Constants.TableNames.Events], TargetTenant + "_" + newSession);
        Assert.Equal(2, events.Count);
        var signIn = events.Single(e => e.GetString("EventType") == "user_signed_in");
        Assert.EndsWith("@tatooine.example", signIn.GetString("Message"));
        Assert.DoesNotContain("jdoe", signIn.GetString("DataJson"), StringComparison.OrdinalIgnoreCase);

        var lookup = await tables[Constants.TableNames.SessionTenantLookup].GetEntityAsync<TableEntity>(newSession, "tenant");
        Assert.Equal(TargetTenant, lookup.Value.GetString("TenantId"));
        var provenance = await tables[Constants.TableNames.SessionAnnotations]
            .GetEntityAsync<TableEntity>(TargetTenant, newSession + "_" + AnnotationLanes.GlobalAdmin);
        Assert.StartsWith($"copy: source={SourceTenant}/{SourceSession} at=", provenance.Value.GetString("Note"));

        var counter = await tables[Constants.TableNames.SoftwareInventory]
            .GetEntityAsync<TableEntity>(TargetTenant, "tatooine:tatooine vpn client:1.0");
        Assert.Equal(1, counter.Value.GetInt32("SessionCount"));
        Assert.Equal("Tatooine VPN Client", counter.Value.GetString("DisplayName"));
        var sourceCounter = await tables[Constants.TableNames.SoftwareInventory]
            .GetEntityAsync<TableEntity>(SourceTenant, "contoso:contoso vpn client:1.0");
        Assert.Equal(1, sourceCounter.Value.GetInt32("SessionCount"));
        Assert.NotNull(await storage.GetSessionAsync(SourceTenant, SourceSession));

        var again = (await service.CopyAsync(SourceSession, Body(dryRun.PlanToken), Actor, CancellationToken.None)).Response!;
        Assert.Equal((SessionCopyOutcomes.AlreadyCopied, newSession), (again.Outcome, again.NewSessionId));
        Assert.Equal(1, (await tables[Constants.TableNames.SoftwareInventory]
            .GetEntityAsync<TableEntity>(TargetTenant, "tatooine:tatooine vpn client:1.0")).Value.GetInt32("SessionCount"));
    }

    [Theory, AzuriteStore]
    public async Task A_failed_write_removes_every_row_and_counter_of_the_copy(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = Storage(tables);
        await SeedSourceAsync(storage);
        var dryRun = (await Service(storage, storage).CopyAsync(SourceSession, Body(), Actor, CancellationToken.None)).Response!;
        Assert.True(dryRun.Outcome == SessionCopyOutcomes.Planned, Describe(dryRun));

        // The Sessions row is written last: everything else is in place when it fails.
        var failing = new FailingStore(storage, Constants.TableNames.Sessions);
        var result = await Service(storage, failing).CopyAsync(SourceSession, Body(dryRun.PlanToken), Actor, CancellationToken.None);

        Assert.Equal(System.Net.HttpStatusCode.InternalServerError, result.Status);
        Assert.Contains("removed again", result.Error);
        Assert.True(failing.Failed);
        foreach (var table in Tables)
        {
            var left = new List<string>();
            await foreach (var row in tables[table].QueryAsync<TableEntity>())
            {
                if ((row.PartitionKey + "/" + row.RowKey).Contains(dryRun.NewSessionId, StringComparison.OrdinalIgnoreCase)
                    || row.PartitionKey.StartsWith(TargetTenant, StringComparison.OrdinalIgnoreCase))
                    left.Add(row.PartitionKey + "/" + row.RowKey);
            }
            Assert.True(left.Count == 0, $"{table} keeps {string.Join(", ", left)}");
        }
        Assert.NotNull(await storage.GetSessionAsync(SourceTenant, SourceSession));
    }

    // ---------------------------------------------------------------- fixture

    private static SessionCopyRequest Body(string? planToken = null) => new()
    {
        TargetTenantId = TargetTenant,
        SourceTenantId = SourceTenant,
        Replacements = new() { new() { From = "Contoso", To = "Tatooine" } },
        PlanToken = planToken,
    };

    private static TableStorageService Storage(AzuriteTables tables)
    {
        var service = new Mock<TableServiceClient>();
        foreach (var table in Tables)
            service.Setup(s => s.GetTableClient(table)).Returns(tables[table]);
        return new TableStorageService(service.Object, NullLogger<TableStorageService>.Instance);
    }

    private static SessionCopyService Service(TableStorageService storage, ISessionCopyStore store)
    {
        var configs = new Mock<IConfigRepository>();
        configs.Setup(c => c.GetTenantConfigurationAsync(SourceTenant))
            .ReturnsAsync(new TenantConfiguration { TenantId = SourceTenant, DomainName = "contoso.com" });
        configs.Setup(c => c.GetTenantConfigurationAsync(TargetTenant))
            .ReturnsAsync(new TenantConfiguration { TenantId = TargetTenant, DomainName = "tatooine.example" });
        return new SessionCopyService(new DeletionManifestBuilder(storage), storage, store, configs.Object,
            new Mock<ISessionRepository>().Object, new Mock<IMaintenanceRepository>().Object, NullLogger<SessionCopyService>.Instance);
    }

    private static async Task SeedSourceAsync(TableStorageService storage)
    {
        var facts = RegisterSessionFunction.BuildServerFacts(
            RegisterSessionServerFactsTests.Request(new Uri("https://devices.example.net/api/agent/register-session")),
            new SecurityValidationResult());
        Assert.True(await storage.StoreSessionAsync(new SessionRegistration
        {
            TenantId = SourceTenant,
            SessionId = SourceSession,
            SerialNumber = "5CG1234XYZ",
            DeviceName = "CX-LAPTOP-0042",
            Manufacturer = "HP",
            Model = "EliteBook 840",
            StartedAt = Started,
        }, facts));

        await storage.StoreEventsBatchAsync(new List<EnrollmentEvent>
        {
            Event(1, "autopilot_profile", "Autopilot profile received",
                new() { ["CloudAssignedTenantDomain"] = "contoso.com", ["CloudAssignedDeviceName"] = "CX-%SERIAL%" }),
            Event(2, "user_signed_in", "Signed in as jdoe@contoso.com", new() { ["upn"] = "jdoe@contoso.com" }),
        });

        await storage.UpsertSessionInventoryContributionsAsync(SourceTenant, SourceSession, new[] { VpnClient });
        await storage.IncrementSoftwareInventoryEntryAsync(SourceTenant, VpnClient, SourceSession);
        Assert.True(await storage.UpdateSessionStatusAsync(SourceTenant, SourceSession, SessionStatus.Succeeded, "test",
            completedAt: Started.AddHours(1)));
    }

    private static EnrollmentEvent Event(int sequence, string type, string message, Dictionary<string, object> data) => new()
    {
        EventId = Guid.NewGuid().ToString("D"),
        TenantId = SourceTenant,
        SessionId = SourceSession,
        Timestamp = Started.AddMinutes(sequence),
        EventType = type,
        Severity = EventSeverity.Info,
        Source = "Agent",
        Message = message,
        Data = data,
        Sequence = sequence,
    };

    private static async Task<List<TableEntity>> RowsAsync(TableClient table, string partitionKey)
    {
        var rows = new List<TableEntity>();
        await foreach (var row in table.QueryAsync<TableEntity>(e => e.PartitionKey == partitionKey))
            rows.Add(row);
        return rows;
    }

    private static string Describe(SessionCopyResponse response)
        => response.Message
           + " blockers: " + string.Join(" | ", response.Blockers ?? new())
           + " unresolved: " + string.Join(", ", (response.Unresolved ?? new()).Select(u => u.Kind + "=" + u.Value))
           + " leaks: " + string.Join(", ", (response.Leaks ?? new()).Select(l => l.Table + "." + l.Column + "=" + l.Value));

    /// <summary>The real store, failing the first insert into one table as a storage outage would.</summary>
    private sealed class FailingStore(TableStorageService inner, string failTable) : ISessionCopyStore
    {
        public bool Failed { get; private set; }

        public Task<TableEntity?> GetEntityOrNullAsync(string tableName, string partitionKey, string rowKey, CancellationToken cancellationToken = default)
            => inner.GetEntityOrNullAsync(tableName, partitionKey, rowKey, cancellationToken);

        public Task<TableEntity?> GetSoftwareInventoryRowAsync(string tenantId, string vendor, string name, string version, CancellationToken cancellationToken = default)
            => inner.GetSoftwareInventoryRowAsync(tenantId, vendor, name, version, cancellationToken);

        public Task InsertEntityAsync(string tableName, TableEntity entity, CancellationToken cancellationToken = default)
        {
            if (tableName == failTable && !Failed)
            {
                Failed = true;
                throw new RequestFailedException(503, "The server is busy.");
            }
            return inner.InsertEntityAsync(tableName, entity, cancellationToken);
        }

        public Task InsertEntitiesAsync(string tableName, IReadOnlyList<TableEntity> entities, Action<IReadOnlyList<TableEntity>> beforeBatch, CancellationToken cancellationToken = default)
            => inner.InsertEntitiesAsync(tableName, entities, beforeBatch, cancellationToken);

        public Task IncrementSoftwareInventoryEntryAsync(string tenantId, SoftwareInventoryItem item, string sessionId, CancellationToken cancellationToken = default)
            => inner.IncrementSoftwareInventoryEntryAsync(tenantId, item, sessionId, cancellationToken);

        public Task DecrementSoftwareInventoryEntryAsync(string tenantId, string normalizedVendor, string normalizedName, string normalizedVersion, CancellationToken cancellationToken = default)
            => inner.DecrementSoftwareInventoryEntryAsync(tenantId, normalizedVendor, normalizedName, normalizedVersion, cancellationToken);

        public Task<DeletionBatchResult> DeleteByExactKeysInBatchesAsync(string tableName, IReadOnlyList<(string Pk, string Rk)> keys, CancellationToken cancellationToken = default)
            => inner.DeleteByExactKeysInBatchesAsync(tableName, keys, cancellationToken);
    }
}
