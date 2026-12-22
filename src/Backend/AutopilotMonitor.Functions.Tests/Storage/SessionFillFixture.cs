using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Functions.Functions.Sessions;
using AutopilotMonitor.Functions.Pagination;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Pagination;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// What the fill tests of the session lists share: the storage service over emulator tables, sessions written through
/// the production registration, and a walk that follows the cursors of filled pages to the end.
/// </summary>
internal static class SessionFillFixture
{
    /// <summary>The service over the emulator tables named in <paramref name="names"/>; <paramref name="sessions"/> replaces the Sessions table when given.</summary>
    public static TableStorageService StorageService(AzuriteTables tables, IEnumerable<string> names, TableClient? sessions = null)
    {
        var service = new Mock<TableServiceClient>();
        foreach (var name in names)
            service.Setup(s => s.GetTableClient(name)).Returns(tables[name]);
        if (sessions != null)
            service.Setup(s => s.GetTableClient(Constants.TableNames.Sessions)).Returns(sessions);
        return new TableStorageService(service.Object, NullLogger<TableStorageService>.Instance);
    }

    /// <summary>Configures the tenants a platform-wide read merges; without it such a read has no tenant to ask.</summary>
    public static async Task ConfigureTenantsAsync(AzuriteTables tables, params string[] tenantIds)
    {
        foreach (var tenantId in tenantIds)
            await tables[Constants.TableNames.TenantConfiguration].AddEntityAsync(new TableEntity(tenantId, "config"));
    }

    /// <summary>A Sessions table that counts its point reads and passes each on to <paramref name="real"/>; nothing else is set up.</summary>
    public static TableClient CountingPointReads(TableClient real, Action onRead)
    {
        var counting = new Mock<TableClient>();
        counting.Setup(c => c.GetEntityAsync<TableEntity>(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .Returns((string pk, string rk, IEnumerable<string> select, CancellationToken ct) =>
            {
                onRead();
                return real.GetEntityAsync<TableEntity>(pk, rk, select, ct);
            });
        return counting.Object;
    }

    /// <summary>A session id that sorts by <paramref name="i"/>; <paramref name="tenantMark"/> keeps the ids of two tenants apart.</summary>
    public static string Id(int i, char tenantMark = '1') => $"{i:D8}-{new string(tenantMark, 4)}-4111-8111-111111111111";

    public static async Task RegisterAsync(
        TableStorageService storage, string tenantId, string sessionId, DateTime startedAt, bool isCloudPc = false, string deviceName = "DESK",
        string? manufacturer = null, string? model = null, string? agentVersion = null)
    {
        var facts = RegisterSessionFunction.BuildServerFacts(
            RegisterSessionServerFactsTests.Request(new Uri("https://devices.example.net/api/agent/register-session")),
            new SecurityValidationResult());
        var stored = await storage.StoreSessionAsync(
            new SessionRegistration
            {
                TenantId = tenantId,
                SessionId = sessionId,
                SerialNumber = "SN-" + sessionId[..8],
                DeviceName = deviceName,
                StartedAt = startedAt,
                IsCloudPc = isCloudPc,
                Manufacturer = manufacturer ?? string.Empty,
                Model = model ?? string.Empty,
                AgentVersion = agentVersion ?? string.Empty,
            },
            facts);
        Assert.True(stored, $"session {sessionId} was not stored");
    }

    /// <summary>Follows the cursors to the end; every cursor is a scan cursor, its store token a watermark where tenants are merged.</summary>
    public static async Task<List<RawPage<T>>> WalkAsync<T>(Func<string?, Task<RawPage<T>>> page, bool mergesTenants = false)
    {
        var pages = new List<RawPage<T>>();
        string? cursor = null;
        do
        {
            var next = await page(cursor);
            pages.Add(next);
            cursor = next.NextRawToken;
            if (cursor != null)
            {
                Assert.True(ScanCursor.TryDecode(cursor, out var scan));
                Assert.Equal(mergesTenants, PerPartitionFanOutMerge.DecodeWatermark(scan!.StoreToken) != null);
            }
            Assert.True(pages.Count < 100, "the walk does not end");
        }
        while (cursor != null);
        return pages;
    }
}
