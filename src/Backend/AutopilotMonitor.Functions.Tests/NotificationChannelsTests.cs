using AutopilotMonitor.Functions.Functions.Config;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Notifications;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Multi-channel notification config: JSON parse hardening, legacy single-webhook synthesis
/// (behavior parity for non-migrated tenants), and per-channel secret redaction/restore.
/// </summary>
public class NotificationChannelsTests
{
    private static string ChannelJson(string id, int providerType = 20, string url = "https://hooks.example/x",
        string extra = "")
        => $"{{\"id\":\"{id}\",\"name\":\"{id}\",\"providerType\":{providerType},\"url\":\"{url}\",\"enabled\":true{extra}}}";

    // ── ParseList hardening ───────────────────────────────────────────────

    [Fact]
    public void ParseList_NullEmptyOrMalformed_YieldsEmpty()
    {
        Assert.Empty(NotificationChannel.ParseList(null));
        Assert.Empty(NotificationChannel.ParseList(""));
        Assert.Empty(NotificationChannel.ParseList("   "));
        Assert.Empty(NotificationChannel.ParseList("not-json"));
        Assert.Empty(NotificationChannel.ParseList("{\"id\":\"obj-not-array\"}"));
    }

    [Fact]
    public void ParseList_DropsEntriesWithoutIdOrWithInvalidProvider()
    {
        var json = "[" + string.Join(",",
            ChannelJson("ok", providerType: 10),
            "{\"name\":\"no-id\",\"providerType\":20,\"url\":\"https://x.example\"}",
            ChannelJson("none-provider", providerType: 0),
            ChannelJson("retired-teams-connector", providerType: 1),
            ChannelJson("retired-provider", providerType: 40),
            ChannelJson("unknown-provider", providerType: 99)) + "]";

        var parsed = NotificationChannel.ParseList(json);

        Assert.Single(parsed);
        Assert.Equal("ok", parsed[0].Id);
    }

    [Fact]
    public void ParseList_CapsAtMaxChannelsPerTenant()
    {
        var entries = Enumerable.Range(0, NotificationChannel.MaxChannelsPerTenant + 5)
            .Select(i => ChannelJson($"ch-{i}"));
        var parsed = NotificationChannel.ParseList("[" + string.Join(",", entries) + "]");

        Assert.Equal(NotificationChannel.MaxChannelsPerTenant, parsed.Count);
    }

    [Fact]
    public void GetCustomHeaders_OnlyForGenericJson()
    {
        var headers = "{\"X-Api-Key\":\"k\",\"Host\":\"evil\"}";
        var generic = new NotificationChannel { Id = "g", ProviderType = 20, CustomHeadersJson = headers };
        var slack = new NotificationChannel { Id = "s", ProviderType = 10, CustomHeadersJson = headers };

        Assert.Equal("k", generic.GetCustomHeaders()["X-Api-Key"]);
        Assert.False(generic.GetCustomHeaders().ContainsKey("Host")); // restricted header dropped
        Assert.Empty(slack.GetCustomHeaders());
    }

    [Fact]
    public void GetSigningSecret_OnlyForGenericJson()
    {
        var secret = "0123456789abcdef";
        Assert.Equal(secret, new NotificationChannel { Id = "g", ProviderType = 20, SigningSecret = secret }.GetSigningSecret());
        Assert.Null(new NotificationChannel { Id = "s", ProviderType = 10, SigningSecret = secret }.GetSigningSecret());
        Assert.Null(new NotificationChannel { Id = "d", ProviderType = 30, SigningSecret = secret }.GetSigningSecret());
        Assert.Null(new NotificationChannel { Id = "w", ProviderType = 20, SigningSecret = "  " }.GetSigningSecret());
        Assert.Null(new NotificationChannel { Id = "n", ProviderType = 20 }.GetSigningSecret());
    }

    // ── Legacy synthesis (GetNotificationChannels) ────────────────────────

    [Fact]
    public void GetNotificationChannels_NoWebhookAtAll_Empty()
    {
        Assert.Empty(new TenantConfiguration().GetNotificationChannels());
    }

    [Fact]
    public void GetNotificationChannels_LegacyWebhookFields_SynthesizesOneChannelWithParity()
    {
        var cfg = new TenantConfiguration
        {
            WebhookProviderType = 20,
            WebhookUrl = "https://desk.example/hook",
            WebhookCustomHeadersJson = "{\"X-Api-Key\":\"k\"}",
            WebhookNotifyOnSuccess = false,
            WebhookNotifyOnFailure = true,
            WebhookNotifyOnStart = true,
            WebhookNotifyOnHardwareRejection = true,
        };

        var channels = cfg.GetNotificationChannels();

        var ch = Assert.Single(channels);
        Assert.Equal(TenantConfiguration.LegacyChannelId, ch.Id);
        Assert.Equal(20, ch.ProviderType);
        Assert.Equal("https://desk.example/hook", ch.Url);
        Assert.True(ch.Enabled);
        Assert.False(ch.NotifyOnSuccess);
        Assert.True(ch.NotifyOnFailure);
        Assert.True(ch.NotifyOnStart);
        Assert.True(ch.NotifyOnHardwareRejection);
        Assert.True(ch.NotifyOnSlaEvents); // legacy: SLA alerts always went to the single webhook
        Assert.Equal("k", ch.GetCustomHeaders()["X-Api-Key"]);
    }

    [Fact]
    public void GetNotificationChannels_ChannelsJsonWinsOverLegacyFields()
    {
        var cfg = new TenantConfiguration
        {
            WebhookProviderType = 20,
            WebhookUrl = "https://legacy.example/hook",
            NotificationChannelsJson = "[" + ChannelJson("ch-1", providerType: 10, url: "https://slack.example/h") + "]",
        };

        var ch = Assert.Single(cfg.GetNotificationChannels());
        Assert.Equal("ch-1", ch.Id);
        Assert.Equal("https://slack.example/h", ch.Url);
    }

    // ── Redaction / restore ───────────────────────────────────────────────

    [Fact]
    public void RedactedCopy_RedactsPerChannelSecretsButKeepsStructure()
    {
        var cfg = new TenantConfiguration
        {
            NotificationChannelsJson = "[" +
                ChannelJson("ch-1", extra: ",\"customHeadersJson\":\"{\\\"X-Api-Key\\\":\\\"k\\\"}\",\"signingSecret\":\"0123456789abcdef\"") + "," +
                ChannelJson("ch-2", providerType: 10, url: "https://slack.example/h") + "]",
        };

        var redacted = NotificationChannel.ParseList(cfg.RedactedCopyForReader().NotificationChannelsJson);

        Assert.Equal(2, redacted.Count);
        Assert.Equal("ch-1", redacted[0].Id);                                  // structure visible
        Assert.Equal(Constants.RedactedSecretPlaceholder, redacted[0].Url);    // secrets masked
        Assert.Equal(Constants.RedactedSecretPlaceholder, redacted[0].CustomHeadersJson);
        Assert.Equal(Constants.RedactedSecretPlaceholder, redacted[0].SigningSecret);
        Assert.Equal(Constants.RedactedSecretPlaceholder, redacted[1].Url);
        Assert.Null(redacted[1].CustomHeadersJson);                            // unset stays unset
        Assert.Null(redacted[1].SigningSecret);
    }

    [Fact]
    public void RedactedCopy_MasksTheRecipientsOfAnEmailChannel()
    {
        var cfg = new TenantConfiguration
        {
            NotificationChannelsJson = "[" + ChannelJson("mail", providerType: 60, url: "ops@example.invalid") + "]",
        };

        var redacted = NotificationChannel.ParseList(cfg.RedactedCopyForReader().NotificationChannelsJson);

        Assert.Equal("mail", Assert.Single(redacted).Id);
        Assert.Equal(Constants.RedactedSecretPlaceholder, redacted[0].Url);
    }

    [Fact]
    public void RedactedCopy_UnparseableChannelsJson_FallsBackToWholeStringRedaction()
    {
        var cfg = new TenantConfiguration { NotificationChannelsJson = "not-json-but-maybe-secret" };
        Assert.Equal(Constants.RedactedSecretPlaceholder, cfg.RedactedCopyForReader().NotificationChannelsJson);
    }

    private const string StoredHeaders = ",\"customHeadersJson\":\"{\\\"X-Api-Key\\\":\\\"real\\\"}\",\"signingSecret\":\"real-secret-0123\"";

    private static string Stored => "[" + ChannelJson("ch-1", url: "https://real.example/hook", extra: StoredHeaders) + "]";

    private static NotificationChannel RedactedOnce() => Assert.Single(NotificationChannel.ParseList(NotificationChannel.RedactList(Stored)));

    [Fact]
    public void A_redacted_list_written_back_keeps_the_secrets_and_takes_the_edit()
    {
        var edited = RedactedOnce();
        edited.Name = "Renamed";
        var added = new NotificationChannel { Id = "ch-2", Name = "New", ProviderType = 10, Url = "https://second.example/hook" };

        var restored = NotificationChannel.ParseList(
            NotificationChannel.RestoreRedactedList(NotificationChannel.SerializeList(new[] { edited, added }), Stored, out var error));

        Assert.Null(error);
        Assert.Equal(new[] { "Renamed", "New" }, restored.Select(c => c.Name));
        Assert.Equal("https://real.example/hook", restored[0].Url);
        Assert.Equal("{\"X-Api-Key\":\"real\"}", restored[0].CustomHeadersJson);
        Assert.Equal("real-secret-0123", restored[0].SigningSecret);
        Assert.Equal("https://second.example/hook", restored[1].Url);
    }

    [Fact]
    public void A_redacted_list_written_back_unedited_is_the_stored_text()
        // Another client writes keys in another order: without this the save would look like a change.
        => Assert.Equal(Stored, NotificationChannel.RestoreRedactedList(NotificationChannel.RedactList(Stored), Stored, out _));

    [Fact]
    public void Stored_credentials_never_move_to_a_new_destination()
    {
        foreach (var (headers, secret) in new[]
        {
            (Constants.RedactedSecretPlaceholder, (string?)null), (null, Constants.RedactedSecretPlaceholder),
        })
        {
            var moved = RedactedOnce();
            moved.Url = "https://elsewhere.example/hook";
            moved.CustomHeadersJson = headers;
            moved.SigningSecret = secret;

            var result = NotificationChannel.RestoreRedactedList(NotificationChannel.SerializeList(new[] { moved }), Stored, out var error);

            Assert.Contains("new destination", error);
            Assert.DoesNotContain("real", result);
        }

        // With its own credentials, or without any, a new destination is an ordinary edit.
        var fresh = RedactedOnce();
        fresh.Url = "https://elsewhere.example/hook";
        fresh.CustomHeadersJson = null;
        fresh.SigningSecret = "another-secret-0123";
        Assert.DoesNotContain("real", NotificationChannel.RestoreRedactedList(NotificationChannel.SerializeList(new[] { fresh }), Stored, out var none));
        Assert.Null(none);
    }

    [Fact]
    public void A_placeholder_that_stands_for_nothing_is_an_error()
    {
        var unknown = RedactedOnce();
        unknown.Id = "ch-9";
        var partial = RedactedOnce();
        partial.Url = "https://real.example/" + Constants.RedactedSecretPlaceholder;
        var notStored = RedactedOnce();

        foreach (var (channel, stored, says) in new[]
        {
            (unknown, Stored, "no stored channel"),
            (partial, Stored, "only as the whole value"),
            (notStored, "[" + ChannelJson("ch-1", url: "https://real.example/hook") + "]", "only where one is stored"),
        })
        {
            NotificationChannel.RestoreRedactedList(NotificationChannel.SerializeList(new[] { channel }), stored, out var error);
            Assert.Contains(says, error);
        }
    }

    [Theory]
    [InlineData("[{\"id\":\"ch-1\",\"providerType\":99,\"url\":\"***REDACTED***\"}]", "invalid provider type")]
    [InlineData("[{\"providerType\":20,\"url\":\"***REDACTED***\"}]", "needs an id")]
    [InlineData("{\"url\":\"***REDACTED***\"}", "not valid JSON")]
    public void A_list_with_an_unusable_channel_reaches_the_validation_as_sent(string sent, string says)
    {
        var result = NotificationChannel.RestoreRedactedList(sent, Stored, out var error);

        Assert.Null(error);
        Assert.Equal(sent, result);
        Assert.Contains(says, TenantConfigValidation.ValidateNotificationChannels(result));
    }

    // ── Save-time validation (TenantConfigValidation) ─────────

    [Fact]
    public void ValidateNotificationChannels_NullEmptyOrValidList_PassesThrough()
    {
        Assert.Null(TenantConfigValidation.ValidateNotificationChannels(null));
        Assert.Null(TenantConfigValidation.ValidateNotificationChannels(""));
        Assert.Null(TenantConfigValidation.ValidateNotificationChannels(
            "[" + ChannelJson("ch-1") + "," + ChannelJson("ch-2", providerType: 10) + "]"));
    }

    [Theory]
    [InlineData("not-json", "not valid JSON")]
    [InlineData("[{\"name\":\"no-id\",\"providerType\":20}]", "needs an id")]
    [InlineData("[{\"id\":\"a\",\"providerType\":99}]", "invalid provider type")]
    [InlineData("[{\"id\":\"a\",\"providerType\":1}]", "invalid provider type")] // retired Teams Office 365 Connector
    [InlineData("[{\"id\":\"a\",\"providerType\":40}]", "invalid provider type")] // retired, never reused
    [InlineData("[{\"id\":\"a\",\"providerType\":20,\"url\":\"http://plain.example\"}]", "")] // non-https rejected by SsrfGuard format check
    public void ValidateNotificationChannels_RejectsInvalidEntries(string json, string expectedFragment)
    {
        var error = TenantConfigValidation.ValidateNotificationChannels(json);
        Assert.NotNull(error);
        if (expectedFragment.Length > 0)
            Assert.Contains(expectedFragment, error);
    }

    [Fact]
    public void ValidateNotificationChannels_RejectsDuplicateIds()
    {
        var error = TenantConfigValidation.ValidateNotificationChannels(
            "[" + ChannelJson("ch-1") + "," + ChannelJson("ch-1") + "]");
        Assert.NotNull(error);
        Assert.Contains("duplicate", error);
    }

    [Theory]
    [InlineData(1, false)]  // retired Teams Office 365 Connector
    [InlineData(40, false)] // retired, never reused
    [InlineData(99, false)]
    [InlineData(0, true)]
    [InlineData(2, true)]
    public void ValidateModel_LegacyWebhookProviderType_MustBeSupportedOrNone(int providerType, bool valid)
    {
        var existing = TenantConfiguration.CreateDefault("tenant-1");
        var candidate = TenantConfiguration.CreateDefault("tenant-1");
        candidate.WebhookProviderType = providerType;
        candidate.WebhookUrl = "https://hooks.example/x";

        var error = TenantConfigValidation.ValidateModel(candidate, existing, isGlobalAdmin: false);

        if (valid)
            Assert.Null(error);
        else
            Assert.Equal("Invalid webhook provider type.", error);
    }

    [Theory]
    [InlineData(50, false)]   // Push
    [InlineData(50, true)]
    [InlineData(60, false)]   // E-mail
    [InlineData(60, true)]
    public void ValidateModel_LegacyWebhook_RefusesANewlySetNonWebhookProvider_ForEveryCaller(int providerType, bool isGlobalAdmin)
    {
        var existing = TenantConfiguration.CreateDefault("tenant-1");
        var candidate = TenantConfiguration.CreateDefault("tenant-1");
        candidate.WebhookProviderType = providerType;
        candidate.WebhookUrl = "https://hooks.example/x";

        Assert.Equal("The legacy webhook supports webhook providers only; use a notification channel for the others.",
            TenantConfigValidation.ValidateModel(candidate, existing, isGlobalAdmin));
    }

    [Theory]
    [InlineData(50)]
    [InlineData(60)]
    public void ValidateModel_LegacyWebhook_KeepsAnUnchangedStoredNonWebhookProviderSaveable(int providerType)
    {
        var existing = TenantConfiguration.CreateDefault("tenant-1");
        existing.WebhookProviderType = providerType;
        existing.WebhookUrl = "https://hooks.example/x";
        var candidate = TenantConfiguration.CreateDefault("tenant-1");
        candidate.WebhookProviderType = providerType;
        candidate.WebhookUrl = "https://hooks.example/x";
        candidate.CompanyName = "Contoso";   // an unrelated change

        Assert.Null(TenantConfigValidation.ValidateModel(candidate, existing, isGlobalAdmin: false));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(10)]
    [InlineData(20)]
    [InlineData(30)]
    [InlineData(0)]
    public void ValidateModel_LegacyWebhook_TakesWebhookProvidersOrNone(int providerType)
    {
        var existing = TenantConfiguration.CreateDefault("tenant-1");
        existing.WebhookProviderType = 50;   // even switching away from a stored Push value
        var candidate = TenantConfiguration.CreateDefault("tenant-1");
        candidate.WebhookProviderType = providerType;
        candidate.WebhookUrl = "https://hooks.example/x";

        Assert.Null(TenantConfigValidation.ValidateModel(candidate, existing, isGlobalAdmin: false));
    }

    [Fact]
    public void ValidateNotificationChannels_RejectsBadPerChannelHeaders()
    {
        var json = "[" + ChannelJson("ch-1", extra: ",\"customHeadersJson\":\"not-json\"") + "]";
        var error = TenantConfigValidation.ValidateNotificationChannels(json);
        Assert.NotNull(error);
        Assert.Contains("headers", error);
    }

    // ── Signing-secret validation ─────────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0123456789abcdef")] // 16 chars (minimum)
    public void ValidateWebhookSigningSecret_AcceptsAbsentOrValid(string? secret)
    {
        Assert.Null(TenantConfigValidation.ValidateWebhookSigningSecret(secret));
        // 128 chars (maximum) and a typical generated 64-char hex secret
        Assert.Null(TenantConfigValidation.ValidateWebhookSigningSecret(new string('a', 128)));
        Assert.Null(TenantConfigValidation.ValidateWebhookSigningSecret(new string('f', 64)));
    }

    [Theory]
    [InlineData("short-15-chars.")]                  // below minimum
    [InlineData("has a space in the middle!")]       // whitespace
    [InlineData("line\nbreak-0123456789")]           // control char
    [InlineData("umlauts-äöü-0123456789")]           // non-ASCII
    [InlineData("***REDACTED***")]                   // unrestored sentinel (too short anyway)
    public void ValidateWebhookSigningSecret_RejectsInvalid(string secret)
    {
        Assert.NotNull(TenantConfigValidation.ValidateWebhookSigningSecret(secret));
        Assert.NotNull(TenantConfigValidation.ValidateWebhookSigningSecret(new string('a', 129)));
    }

    [Fact]
    public void ValidateNotificationChannels_RejectsBadPerChannelSigningSecret()
    {
        var json = "[" + ChannelJson("ch-1", extra: ",\"signingSecret\":\"too-short\"") + "]";
        var error = TenantConfigValidation.ValidateNotificationChannels(json);
        Assert.NotNull(error);
        Assert.Contains("signing secret", error);
    }
}
