using System.IO.Compression;
using System.Net;
using System.Text.Json;
using AutopilotMonitor.Functions.Functions.Sessions;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Functions.Services.SessionExport;
using AutopilotMonitor.Functions.Tests.SessionCopy;
using AutopilotMonitor.Functions.Tests.Storage;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Azure.Data.Tables;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.SessionExport;

/// <summary>
/// An export end to end against real Table Storage semantics: a session written by the production writers, the ticket
/// a Global Admin of its tenant gets, and the downloaded file, which holds every row the writers stored for the
/// session, each column with its stored type, plus the inventory counter of its software.
/// </summary>
[Trait("Category", Azurite.Category)]
public class SessionExportStorageTests
{
    private const string Tenant = SessionStorageSeed.Tenant;
    private const string Session = SessionStorageSeed.Session;

    private static readonly HashSet<string> SystemColumns = new(StringComparer.Ordinal) { "PartitionKey", "RowKey", "Timestamp", "odata.etag" };

    [Theory, AzuriteStore]
    public async Task The_export_holds_every_stored_row_of_the_session_with_its_column_types(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(SessionStorageSeed.Tables);
        var storage = SessionStorageSeed.Storage(tables);
        await SessionStorageSeed.SeedAsync(storage);

        // What the writers stored, read straight from the tables. The counters stay out: the export ships them apart.
        var stored = new Dictionary<string, TableEntity>(StringComparer.Ordinal);
        foreach (var table in SessionStorageSeed.Tables.Where(t => t != Constants.TableNames.SoftwareInventory))
        {
            await foreach (var row in tables[table].QueryAsync<TableEntity>())
                stored[$"{table}|{row.PartitionKey}|{row.RowKey}"] = row;
        }
        Assert.Contains(stored.Keys, k => k.StartsWith(Constants.TableNames.Events + "|", StringComparison.Ordinal));
        Assert.Contains(stored.Keys, k => k.StartsWith(Constants.TableNames.Sessions + "|", StringComparison.Ordinal));

        var audit = new Mock<IMaintenanceRepository>();
        audit.Setup(a => a.LogAuditEntryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<Dictionary<string, string>?>()))
            .ReturnsAsync(true);
        var caller = new RequestContext
        {
            TenantId = Tenant, TargetTenantId = Tenant, UserPrincipalName = "ga@example.test",
            IsGlobalAdmin = true, UserRole = Constants.GlobalRoles.GlobalAdmin,
        };
        var (ticketRequest, ticketContext) = EndpointHarness.Request(Tenant, requestContext: caller);
        var ticket = await new SessionExportTicketFunction(NullLogger<SessionExportTicketFunction>.Instance, storage, audit.Object)
            .Run(ticketRequest, Session, ticketContext);
        Assert.Equal(HttpStatusCode.OK, ticket.StatusCode);
        var url = EndpointHarness.Text(ticket, "url")!;

        var configs = new Mock<IConfigRepository>();
        configs.Setup(c => c.GetTenantConfigurationAsync(Tenant))
            .ReturnsAsync(new TenantConfiguration { TenantId = Tenant, DomainName = "contoso.com" });
        var export = new SessionExportService(new DeletionManifestBuilder(storage), storage, configs.Object);
        var rateLimit = new RateLimitService(new MemoryCache(new MemoryCacheOptions()), NullLogger<RateLimitService>.Instance);
        var (downloadRequest, downloadContext) = EndpointHarness.Request(Tenant, queryString: url[url.IndexOf('?')..],
            path: "/api/global/session-exports/download");
        var download = await new SessionExportDownloadFunction(NullLogger<SessionExportDownloadFunction>.Instance, export, rateLimit)
            .Run(downloadRequest, downloadContext);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);

        download.Body.Position = 0;
        using var gzip = new GZipStream(download.Body, CompressionMode.Decompress);
        using var document = await JsonDocument.ParseAsync(gzip);
        var root = document.RootElement;
        Assert.Equal("autopilot-monitor-session-export", root.GetProperty("format").GetString());
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.Equal((Tenant, Session, "contoso.com"),
            (root.GetProperty("tenantId").GetString(), root.GetProperty("sessionId").GetString(), root.GetProperty("tenantDomainName").GetString()));

        var exported = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var step in root.GetProperty("manifest").GetProperty("steps").EnumerateArray())
        {
            var stepTable = step.TryGetProperty("table", out var named) ? named.GetString() : null;
            foreach (var row in step.GetProperty("rows").EnumerateArray())
            {
                var table = stepTable ?? row.GetProperty("table").GetString();
                Assert.True(exported.TryAdd($"{table}|{row.GetProperty("pk").GetString()}|{row.GetProperty("rk").GetString()}", row.GetProperty("props")));
            }
        }
        Assert.Equal(stored.Keys.Order(StringComparer.Ordinal), exported.Keys.Order(StringComparer.Ordinal));

        foreach (var (key, entity) in stored)
        {
            var props = exported[key];
            foreach (var column in entity.Keys.Where(c => !SystemColumns.Contains(c)))
            {
                Assert.True(props.TryGetProperty(column, out var prop), $"{key} lacks {column}");
                Assert.True(EdmType(entity[column]) == prop.GetProperty("edmType").GetString(),
                    $"{key}.{column}: stored as {EdmType(entity[column])}, exported as {prop.GetProperty("edmType").GetString()}");
            }
            Assert.Equal(entity.Keys.Count(c => !SystemColumns.Contains(c)), props.EnumerateObject().Count());
        }

        var sessionProps = exported[$"{Constants.TableNames.Sessions}|{Tenant}|{Session}"];
        Assert.Equal(nameof(SessionStatus.Succeeded), sessionProps.GetProperty("Status").GetProperty("value").GetString());
        Assert.Equal(SessionStorageSeed.Started,
            sessionProps.GetProperty("StartedAt").GetProperty("value").GetDateTime().ToUniversalTime());

        var inventory = Assert.Single(root.GetProperty("softwareInventory").EnumerateArray());
        Assert.Equal((Tenant, "contoso:contoso vpn client:1.0"), (inventory.GetProperty("pk").GetString(), inventory.GetProperty("rk").GetString()));
        Assert.Equal(SessionStorageSeed.VpnClient.DisplayName,
            inventory.GetProperty("props").GetProperty("DisplayName").GetProperty("value").GetString());

        audit.Verify(a => a.LogAuditEntryAsync(Constants.AuditGlobalTenantId, SessionExportService.AuditAction, "Session", Session,
            "ga@example.test", It.IsAny<Dictionary<string, string>?>()), Times.Once);
    }

    /// <summary>The EDM type name of a value as the table client returns it.</summary>
    private static string EdmType(object? value) => value switch
    {
        string or null => "String",
        bool => "Boolean",
        int => "Int32",
        long => "Int64",
        double => "Double",
        Guid => "Guid",
        DateTimeOffset or DateTime => "DateTime",
        byte[] or BinaryData => "Binary",
        _ => "unexpected " + value.GetType().Name,
    };
}
