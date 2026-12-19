using AutopilotMonitor.Functions.Functions.Sessions;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.SessionCopy;
using AutopilotMonitor.Functions.Tests.Storage;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Deletion;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.SessionCopy;

/// <summary>
/// A finished session written into Azurite by the production writers: registration, two events, one software
/// inventory counter with its contribution row, and the final status. The copy and the export storage tests start
/// from it.
/// </summary>
internal static class SessionStorageSeed
{
    public const string Tenant = "aaaaaaaa-0000-4000-8000-000000000001";
    public const string Session = "cccccccc-0000-4000-8000-000000000003";

    public static readonly DateTime Started = new(2026, 11, 2, 8, 0, 0, DateTimeKind.Utc);

    public static readonly SoftwareInventoryItem VpnClient = new()
    {
        NormalizedVendor = "contoso", NormalizedName = "contoso vpn client", NormalizedVersion = "1.0",
        DisplayName = "Contoso VPN Client", Publisher = "Contoso Ltd", RegistrySource = "HKLM", NormalizationConfidence = "high",
    };

    /// <summary>Every table a session copy reads or writes, plus the inventory counters and the tombstones.</summary>
    public static readonly string[] Tables = SessionCopyTables.Known
        .Concat(new[] { Constants.TableNames.SoftwareInventory, Constants.TableNames.SessionTombstones })
        .ToArray();

    /// <summary>The production table service over the Azurite tables of one test.</summary>
    public static TableStorageService Storage(AzuriteTables tables)
    {
        var service = new Mock<TableServiceClient>();
        foreach (var table in Tables)
            service.Setup(s => s.GetTableClient(table)).Returns(tables[table]);
        return new TableStorageService(service.Object, NullLogger<TableStorageService>.Instance);
    }

    public static async Task SeedAsync(TableStorageService storage)
    {
        var facts = RegisterSessionFunction.BuildServerFacts(
            RegisterSessionServerFactsTests.Request(new Uri("https://devices.example.net/api/agent/register-session")),
            new SecurityValidationResult());
        Assert.True(await storage.StoreSessionAsync(new SessionRegistration
        {
            TenantId = Tenant,
            SessionId = Session,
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

        await storage.UpsertSessionInventoryContributionsAsync(Tenant, Session, new[] { VpnClient });
        await storage.IncrementSoftwareInventoryEntryAsync(Tenant, VpnClient, Session);
        Assert.True(await storage.UpdateSessionStatusAsync(Tenant, Session, SessionStatus.Succeeded, "test",
            completedAt: Started.AddHours(1)));
    }

    private static EnrollmentEvent Event(int sequence, string type, string message, Dictionary<string, object> data) => new()
    {
        EventId = Guid.NewGuid().ToString("D"),
        TenantId = Tenant,
        SessionId = Session,
        Timestamp = Started.AddMinutes(sequence),
        EventType = type,
        Severity = EventSeverity.Info,
        Source = "Agent",
        Message = message,
        Data = data,
        Sequence = sequence,
    };
}
