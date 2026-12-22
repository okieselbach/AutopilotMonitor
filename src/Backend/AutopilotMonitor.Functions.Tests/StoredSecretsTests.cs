using System.Reflection;
using AutopilotMonitor.Functions.Functions.Bootstrap;
using AutopilotMonitor.Functions.Functions.Config;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Notifications;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The audit log is read by every tenant role, by delegated readers and by Global Readers, all of whom see the
/// settings redacted: an entry says that a secret changed and never quotes it, also for rows written before.
/// </summary>
public class StoredSecretsTests
{
    private const string TenantId = "11111111-1111-1111-1111-111111111111";
    private const string Marker = "MARKER";

    private static NotificationChannel Channel(string id = "ops", string name = "Ops", string? url = "https://a.example/MARKER") => new()
    {
        Id = id, Name = name, ProviderType = (int)WebhookProviderType.GenericJson, Url = url,
        CustomHeadersJson = "{\"X-Api-Key\":\"MARKER\"}", SigningSecret = "MARKER-0123456789",
    };

    private static string List(params NotificationChannel[] channels) => NotificationChannel.SerializeList(channels);

    private static string? Change(string? before, string? after)
        => ConfigDiffHelper.GetChanges(
            new TenantConfiguration { NotificationChannelsJson = before! },
            new TenantConfiguration { NotificationChannelsJson = after! }).GetValueOrDefault(nameof(TenantConfiguration.NotificationChannelsJson));

    [Theory]
    [InlineData(typeof(TenantConfiguration))]
    [InlineData(typeof(AdminConfiguration))]
    public void A_change_of_a_secret_is_told_and_never_quoted(Type model)
    {
        var fields = model.GetProperties().Where(p => ConfigSecretFields.IsSecret(p.Name)).ToList();
        Assert.NotEmpty(fields);
        foreach (var field in fields)
        {
            var (first, second) = ConfigSecretFields.IsChannelList(field.Name)
                ? (List(Channel()), List(Channel(url: "https://b.example/MARKER")))
                : ("MARKER-1", "MARKER-2");
            foreach (var (before, after) in new[] { (null, first), ("", first), (first, second), (first, ""), (first, (string?)null) })
            {
                var changes = Changes(model, field, before, after);
                var text = Assert.Contains(field.Name, changes);
                Assert.DoesNotContain(Marker, text);
                Assert.DoesNotContain("example", text);
                // What the writer says today passes the reader unchanged.
                Assert.Equal(text, ConfigDiffHelper.HideStoredValue(text));
            }
            Assert.DoesNotContain(field.Name, Changes(model, field, null, ""));
        }

        static Dictionary<string, string> Changes(Type model, PropertyInfo field, string? before, string? after)
        {
            var (old, now) = (Activator.CreateInstance(model)!, Activator.CreateInstance(model)!);
            field.SetValue(old, before);
            field.SetValue(now, after);
            return (Dictionary<string, string>)typeof(ConfigDiffHelper).GetMethod(nameof(ConfigDiffHelper.GetChanges))!
                .MakeGenericMethod(model).Invoke(null, new[] { old, now })!;
        }
    }

    [Fact]
    public void A_channel_change_says_which_channel_and_what()
    {
        var ops = Channel();
        var desk = Channel("desk", "Service Desk");

        Assert.Equal("Channel \"Ops\" (GenericJson) added", Change("", List(ops)));
        Assert.Equal("Channel \"Ops\" (GenericJson) added", Change("[]", List(ops)));
        Assert.Equal("Channel \"Service Desk\" (GenericJson) removed", Change(List(ops, desk), List(ops)));
        Assert.Equal("Channel \"Ops\" (GenericJson) removed", Change(List(ops), "[]"));
        Assert.Equal("Channel \"Ops\": destination changed", Change(List(ops), List(Channel(url: "https://b.example/x"))));

        var edited = Channel("desk", "Desk", url: "https://a.example/MARKER");
        edited.SigningSecret = null;
        edited.NotifyOnFailure = true;
        edited.Enabled = false;
        Assert.Equal(
            "Channel \"Desk\": renamed from \"Service Desk\", signing secret removed, Enabled off, NotifyOnFailure on; Channel \"Ops\" (GenericJson) removed",
            Change(List(ops, desk), List(edited)));

        // Nothing differs but the text, or the text cannot be read: still no quote.
        Assert.Equal(ConfigDiffHelper.SecretChanged, Change(List(ops, desk), List(desk, ops)));
        Assert.Equal(ConfigDiffHelper.SecretChanged, Change("not a list MARKER", List(ops)));
        Assert.Equal(ConfigDiffHelper.SecretSet, Change(null, "not a list MARKER"));
    }

    [Fact]
    public void Every_property_of_a_channel_shows_up_when_it_changes()
    {
        foreach (var property in typeof(NotificationChannel).GetProperties().Where(p => p.CanWrite && p.Name != nameof(NotificationChannel.Id)))
        {
            var changed = Channel();
            property.SetValue(changed, property.PropertyType == typeof(bool) ? !(bool)property.GetValue(changed)!
                : property.PropertyType == typeof(int) ? (int)WebhookProviderType.Slack
                : "other");
            Assert.True(Change(List(Channel()), List(changed))!.StartsWith("Channel \"", StringComparison.Ordinal), property.Name);
        }
    }

    [Fact]
    public void A_setting_that_only_sounds_like_a_secret_keeps_its_values()
    {
        var changes = ConfigDiffHelper.GetChanges(
            new TenantConfiguration { WebhookNotifyOnSuccess = true, DataRetentionDays = 30 },
            new TenantConfiguration { WebhookNotifyOnSuccess = false, DataRetentionDays = 90 });

        Assert.Equal("True → False", changes["WebhookNotifyOnSuccess"]);
        Assert.Equal("30 → 90", changes["DataRetentionDays"]);
    }

    // The form rows had before the change was described: up to 120 characters of each side, 20 for a "url" field.
    [Theory]
    [InlineData("NotificationChannelsJson", "(empty) → [{\"id\":\"ops\",\"url\":\"https://MARKER", ConfigDiffHelper.SecretSet)]
    [InlineData("NotificationChannelsJson", "[{\"id\":\"ops\",\"url\":\"https://MARKER → (empty)", ConfigDiffHelper.SecretRemoved)]
    [InlineData("OpsNotificationChannelsJson", "[{\"url\":\"https://MARKER… → [{\"url\":\"https://MARKER…", ConfigDiffHelper.SecretChanged)]
    [InlineData("NvdApiKey", "MARKER → MARKER", ConfigDiffHelper.SecretChanged)]
    [InlineData("WebhookUrl", "https://MARKER*** → https://MARKER***", ConfigDiffHelper.SecretChanged)]
    public void An_older_row_loses_its_quote_and_keeps_the_rest(string field, string stored, string shown)
    {
        var row = new Dictionary<string, string>
        {
            ["DataRetentionDays"] = "30 → 90", [field] = stored, ["At"] = "2026-12-01T10:00:00.0000000Z", ["BackupId"] = "b1",
        };

        foreach (var json in new[] { JsonConvert.SerializeObject(row), System.Text.Json.JsonSerializer.Serialize(row) })
        {
            var read = JsonConvert.DeserializeObject<Dictionary<string, string>>(StoredSecrets.AuditDetails(json),
                new JsonSerializerSettings { DateParseHandling = DateParseHandling.None })!;
            Assert.Equal(new Dictionary<string, string>(row) { [field] = shown }, read);
        }
    }

    [Fact]
    public void Details_without_a_secret_field_stay_as_they_are_and_unreadable_ones_are_hidden()
    {
        foreach (var details in new[] { "", "plain text", "{ \"Reason\" : \"x\" }" })
            Assert.Equal(details, StoredSecrets.AuditDetails(details));
        Assert.Equal(string.Empty, StoredSecrets.AuditDetails(null));
        Assert.Equal(Constants.RedactedSecretPlaceholder, StoredSecrets.AuditDetails("{\"NvdApiKey\":\"MARK"));
    }

    [Fact]
    public async Task The_snapshot_list_hides_what_an_older_diff_quotes()
    {
        var backups = new Mock<IConfigBackupRepository>();
        backups.Setup(b => b.ListByPartitionAsync(TenantId, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ConfigBackupEntry>
        {
            new() { PartitionKey = TenantId, RowKey = "b1", DiffJson = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["NotificationChannelsJson"] = "(empty) → [{\"url\":\"https://MARKER", ["DataRetentionDays"] = "30 → 90",
            }) },
        });
        var (req, _) = EndpointHarness.Request(TenantId);

        var response = await new ListTenantConfigBackupsFunction(NullLogger<ListTenantConfigBackupsFunction>.Instance, backups.Object).Run(req, TenantId);

        response.Body.Position = 0;
        using var body = await System.Text.Json.JsonDocument.ParseAsync(response.Body);
        var diff = body.RootElement.GetProperty("backups")[0].GetProperty("diff");
        Assert.Equal(ConfigDiffHelper.SecretSet, diff.GetProperty("NotificationChannelsJson").GetString());
        Assert.Equal("30 → 90", diff.GetProperty("DataRetentionDays").GetString());
    }

    // ── Bootstrap codes: whoever has one gets the token without a sign-in ──

    [Theory]
    [InlineData("k7m2xq", "k7****")]
    [InlineData("k7****", "k7****")]
    [InlineData("k", "k****")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void A_bootstrap_code_is_named_by_its_start(string? code, string shown)
    {
        Assert.Equal(shown, StoredSecrets.AuditEntityId("BootstrapSession", code));
        Assert.Equal(code ?? string.Empty, StoredSecrets.AuditEntityId("TenantAdmin", code));
    }

    [Fact]
    public async Task Creating_and_revoking_a_bootstrap_session_writes_no_code_to_the_audit_log()
    {
        var sessions = new Mock<IBootstrapRepository>();
        sessions.Setup(r => r.CreateBootstrapSessionAsync(It.IsAny<BootstrapSession>())).ReturnsAsync(true);
        sessions.Setup(r => r.RevokeBootstrapSessionAsync(TenantId, "k7m2xq")).ReturnsAsync(true);
        var config = new Mock<IConfigRepository>();
        config.Setup(r => r.GetTenantConfigurationAsync(TenantId))
            .ReturnsAsync(() => { var c = TenantConfiguration.CreateDefault(TenantId); c.BootstrapTokenEnabled = true; return c; });
        var entries = new List<(string Action, string EntityType, string EntityId, string Details)>();
        var audit = new Mock<IMaintenanceRepository>();
        audit.Setup(m => m.LogAuditEntryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>?>()))
            .Callback<string, string, string, string, string, Dictionary<string, string>?>((_, action, type, id, _, details) => entries.Add((action, type, id, JsonConvert.SerializeObject(details))))
            .ReturnsAsync(true);
        var service = new BootstrapSessionService(sessions.Object, NullLogger<BootstrapSessionService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        var tenants = new TenantConfigurationService(config.Object, NullLogger<TenantConfigurationService>.Instance, new MemoryCache(new MemoryCacheOptions()), ManagedTenantProIndex.None);

        var (create, _) = EndpointHarness.Request(TenantId, jsonBody: "{\"validityHours\":8,\"label\":\"Bench\"}");
        var created = await new CreateBootstrapSessionFunction(NullLogger<CreateBootstrapSessionFunction>.Instance, service, tenants, audit.Object).Run(create);
        var code = EndpointHarness.Text(created, "shortCode")!;
        var (revoke, _) = EndpointHarness.Request(TenantId);
        await new RevokeBootstrapSessionFunction(NullLogger<RevokeBootstrapSessionFunction>.Instance, service, tenants, audit.Object).Run(revoke, "k7m2xq");

        Assert.Equal(6, code.Length);
        Assert.Equal(new[] { ("CREATE", code[..2] + "****"), ("DELETE", "k7****") }, entries.Select(e => (e.Action, e.EntityId)));
        Assert.All(entries, e => Assert.Equal(StoredSecrets.BootstrapEntityType, e.EntityType));
        Assert.DoesNotContain(code, entries[0].Details);
    }
}
