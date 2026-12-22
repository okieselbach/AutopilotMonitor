using System.Text;
using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Functions.Functions.Raw;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Notifications;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using static AutopilotMonitor.Functions.Tests.Storage.SessionFillFixture;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// Rows from the production writers with a marker in every secret, read back through the audit readers and the raw
/// table endpoint: the marker reaches the store and none of the answers.
/// </summary>
[Trait("Category", Azurite.Category)]
public class StoredSecretsStorageTests
{
    private const string Tenant = "7a7a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string Marker = "MARKER";

    private static readonly string[] Tables =
    {
        Constants.TableNames.TenantConfiguration, Constants.TableNames.AdminConfiguration,
        Constants.TableNames.ConfigurationBackups, Constants.TableNames.AuditLogs,
    };

    private static string Channels => NotificationChannel.SerializeList(new[]
    {
        new NotificationChannel
        {
            Id = "ops", Name = "Ops", ProviderType = 20, Url = "https://a.example/MARKER",
            CustomHeadersJson = "{\"X-Api-Key\":\"MARKER\"}", SigningSecret = "MARKER-0123456789",
        },
    });

    private static T WithSecrets<T>(T config) where T : class
    {
        foreach (var property in typeof(T).GetProperties().Where(p => ConfigSecretFields.IsSecret(p.Name)))
            property.SetValue(config, ConfigSecretFields.IsChannelList(property.Name) ? Channels : "https://acct.example/MARKER");
        return config;
    }

    private static async Task<TableStorageService> StorageAsync(AzuriteTables tables)
    {
        var storage = StorageService(tables, Tables);
        var tenant = WithSecrets(TenantConfiguration.CreateDefault(Tenant));
        tenant.DomainName = "contoso.com";
        var tenantRow = TableConfigRepository.ConvertToTenantTableEntity(tenant);
        var adminRow = TableConfigRepository.ConvertToAdminTableEntity(WithSecrets(AdminConfiguration.CreateDefault()));
        await tables[Constants.TableNames.TenantConfiguration].AddEntityAsync(tenantRow);
        await tables[Constants.TableNames.AdminConfiguration].AddEntityAsync(adminRow);

        // Rows from before a change was described quote the start of the value.
        var quoted = new Dictionary<string, string>
        {
            ["NotificationChannelsJson"] = $"(empty) → {Channels}", ["NvdApiKey"] = "MARKER → MARKER", ["DataRetentionDays"] = "30 → 90",
        };
        var backups = new TableConfigBackupRepository(storage);
        foreach (var (row, partition) in new[] { (tenantRow, Tenant), (adminRow, "GlobalConfig") })
        {
            await backups.UpsertAsync(TableConfigRepository.BuildBackupEntry(row, partition, "admin@contoso.com", "test", null,
                System.Text.Json.JsonSerializer.Serialize(quoted)));
        }
        Assert.True(await storage.LogAuditEntryAsync(Tenant, "PATCH", "TenantConfiguration", Tenant, "admin@contoso.com", quoted));
        Assert.True(await storage.LogAuditEntryAsync(Tenant, "CREATE", "BootstrapSession", "MARKER", "admin@contoso.com"));
        return storage;
    }

    [Theory, AzuriteStore]
    public async Task The_raw_table_answers_hide_every_secret_and_keep_the_rest(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = await StorageAsync(tables);

        foreach (var (table, query, kept) in new[]
        {
            (Constants.TableNames.TenantConfiguration, "", new[] { "contoso.com", "DataRetentionDays", "\\u0022name\\u0022:\\u0022Ops" }),
            (Constants.TableNames.TenantConfiguration, "?fields=webhookUrl,NotificationChannelsJson", new[] { Constants.RedactedSecretPlaceholder }),
            (Constants.TableNames.AdminConfiguration, "", new[] { "GlobalRateLimitRequestsPerMinute", Constants.RedactedSecretPlaceholder }),
            (Constants.TableNames.ConfigurationBackups, "", new[] { "contoso.com", "30 ", ConfigDiffHelper.SecretSet, Constants.RedactedSecretPlaceholder }),
            (Constants.TableNames.AuditLogs, "", new[] { "30 ", ConfigDiffHelper.SecretSet, "MA****" }),
        })
        {
            // The row in the store does carry it: otherwise the answer below would prove nothing.
            var stored = 0;
            await foreach (var row in tables[table].QueryAsync<TableEntity>())
                if (row.Any(column => column.Value?.ToString()?.Contains(Marker) == true)) stored++;
            Assert.True(stored > 0, table);

            var body = await QueryAsync(storage, table, query);

            Assert.False(body.Contains(Marker), $"{table}{query}: {body}");
            var text = System.Text.RegularExpressions.Regex.Unescape(body).Replace("\\u0022", "\"");
            foreach (var part in kept)
                Assert.Contains(part.Replace("\\u0022", "\""), text);
        }

        var denied = await RunAsync(storage, Constants.TableNames.BootstrapSessions, "");
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Theory, AzuriteStore]
    public async Task Every_audit_reader_hides_what_an_older_row_quotes(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var storage = await StorageAsync(tables);
        var filters = new AuditLogQueryFilters();

        foreach (var (reader, rows) in new[]
        {
            ("tenant page", (await storage.GetAuditLogsPageAsync(Tenant, null, null, 50, null, false, filters)).Items),
            ("platform page", (await storage.GetAllAuditLogsPageAsync(null, null, 50, null, false, filters)).Items),
            ("tenant list", await storage.GetAuditLogsAsync(Tenant)),
            ("platform list", await storage.GetAllAuditLogsAsync()),
        })
        {
            Assert.True(rows.Count == 2, $"{reader}: {rows.Count} rows");
            Assert.All(rows, row => Assert.DoesNotContain(Marker, row.Details + row.EntityId));
            var details = rows.Single(r => r.EntityType == "TenantConfiguration").Details;
            Assert.Contains("30 → 90", details);
            Assert.Contains(ConfigDiffHelper.SecretSet, details);
        }
    }

    private static async Task<string> QueryAsync(TableStorageService storage, string table, string query)
    {
        var response = await RunAsync(storage, table, query);
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        response.Body.Position = 0;
        return await new StreamReader(response.Body, Encoding.UTF8).ReadToEndAsync();
    }

    private static Task<Microsoft.Azure.Functions.Worker.Http.HttpResponseData> RunAsync(TableStorageService storage, string table, string query)
    {
        var admin = new RequestContext { TenantId = Tenant, TargetTenantId = Tenant, UserPrincipalName = "ga@contoso.com", IsGlobalAdmin = true };
        var (req, context) = EndpointHarness.Request(Tenant, queryString: query, requestContext: admin);
        var optOut = new DetectionOptOutService(() => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>()));
        return new TableQueryFunction(NullLogger<TableQueryFunction>.Instance, storage, optOut).QueryTable(req, table, context);
    }
}
