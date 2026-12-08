using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.EmailUpdates;
using AutopilotMonitor.Functions.Services.Notifications;
using AutopilotMonitor.Functions.Services.Push;
using AutopilotMonitor.Functions.Services.WhatsNew;
using AutopilotMonitor.Functions.Tests.EmailUpdates;
using AutopilotMonitor.Functions.Tests.Push;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Notifications;
using AutopilotMonitor.Shared.Models.WhatsNew;
using Azure.Data.Tables;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// What's new → channel digest, and service announcements → one message each: feed parsing,
/// watermark semantics (baseline on first run and per new feed channel, diff by entry key,
/// claim-then-send with ETag CAS), per-channel opt-in routing, the announcements' age limit, the
/// per-tenant dispatch scope (the Push transport trusts it), the message shapes, and the state row.
/// </summary>
public class WhatsNewNotificationServiceTests
{
    // ── Fakes ─────────────────────────────────────────────────────────────

    private sealed class InMemoryStateRepository : IWhatsNewNotificationStateRepository
    {
        private WhatsNewNotificationState? _row;
        private long _version = 0;
        public int ConflictsToInject { get; set; }
        public int Writes { get; private set; }

        public WhatsNewNotificationState? Current => _row;

        /// <summary>A row as the code before the announcements channel wrote it: the changelog channels only.</summary>
        public void Seed(params string[] knownKeys) => SeedWithChannels(WhatsNewFeed.Channels, knownKeys);

        public void SeedWithChannels(string[] knownChannels, params string[] knownKeys)
        {
            _row = new WhatsNewNotificationState
            {
                KnownEntryKeys = new HashSet<string>(knownKeys, StringComparer.Ordinal),
                KnownChannels = new HashSet<string>(knownChannels, StringComparer.Ordinal),
            };
            _version++;
        }

        public Task<(WhatsNewNotificationState? State, string? ETag)> GetWithETagAsync()
            => Task.FromResult(_row == null ? ((WhatsNewNotificationState?)null, (string?)null) : (Clone(_row), _version.ToString()));

        public Task<bool> TryUpsertAsync(WhatsNewNotificationState state, string? ifMatchETag)
        {
            if (ConflictsToInject > 0)
            {
                ConflictsToInject--;
                _version++;
                return Task.FromResult(false);
            }
            if (ifMatchETag is null && _row != null) return Task.FromResult(false);
            if (ifMatchETag is not null && ifMatchETag != _version.ToString()) return Task.FromResult(false);

            _row = Clone(state);
            _version++;
            Writes++;
            return Task.FromResult(true);
        }

        private static WhatsNewNotificationState Clone(WhatsNewNotificationState s) => new()
        {
            KnownEntryKeys = new HashSet<string>(s.KnownEntryKeys, StringComparer.Ordinal),
            KnownChannels = new HashSet<string>(s.KnownChannels, StringComparer.Ordinal),
            LastDocsCommit = s.LastDocsCommit,
            LastRunUtc = s.LastRunUtc,
            LastNotifiedUtc = s.LastNotifiedUtc,
            LastNotifiedEntryCount = s.LastNotifiedEntryCount,
        };
    }

    private sealed class Harness
    {
        public InMemoryStateRepository StateRepo { get; } = new();
        public Mock<IWhatsNewFeedClient> Feed { get; } = new();
        public Mock<IConfigRepository> ConfigRepo { get; } = new();
        public Mock<NotificationChannelDispatcher> Dispatcher { get; }
        public List<(List<NotificationChannel> Channels, NotificationAlert Alert)> Sent { get; } = new();
        /// <summary>The scope of every dispatch, in send order (parallel to <see cref="Sent"/>).</summary>
        public List<NotificationScope> Scopes { get; } = new();
        public WhatsNewNotificationService Service { get; }
        public DateTime Now { get; } = new(2026, 9, 8, 12, 0, 0, DateTimeKind.Utc);
        /// <summary>The e-mail updates behind the run: subscriptions in memory, the provider as a stub.</summary>
        public EmailUpdatesHarness Mail { get; } = new();
        public PushDeliveryServiceTests.CapturingChannel Telemetry { get; } = new();

        /// <summary>The update mails the provider got (the confirmation mails of the setup aside).</summary>
        public List<SentMail> UpdateMails => Mail.Provider.Sent.Where(m => m.Tag == EmailUpdatesService.UpdatesTag).ToList();

        public List<EventTelemetry> Events(string name)
            => Telemetry.Items.OfType<EventTelemetry>().Where(e => e.Name == name).ToList();

        public Harness()
        {
            var webhook = new WebhookNotificationService(new HttpClient());
            Dispatcher = new Mock<NotificationChannelDispatcher>(webhook, Mock.Of<IPushChannelSender>());
            Dispatcher
                .Setup(d => d.SendToChannelsAsync(It.IsAny<IEnumerable<NotificationChannel>>(), It.IsAny<NotificationAlert>(), It.IsAny<NotificationScope>()))
                .Returns<IEnumerable<NotificationChannel>, NotificationAlert, NotificationScope>((channels, alert, scope) =>
                {
                    Sent.Add((channels.ToList(), alert));
                    Scopes.Add(scope);
                    return Task.CompletedTask;
                });

            ConfigRepo.Setup(r => r.GetAllTenantConfigurationsAsync()).ReturnsAsync(new List<TenantConfiguration>());

            Service = new WhatsNewNotificationService(
                Feed.Object,
                StateRepo,
                ConfigRepo.Object,
                Dispatcher.Object,
                Mail.Sut,
                PushDeliveryServiceTests.Telemetry(Telemetry),
                NullLogger<WhatsNewNotificationService>.Instance,
                () => Now);
        }

        public void SetFeed(WhatsNewFeed? feed)
            => Feed.Setup(f => f.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(feed);

        public void SetTenants(params TenantConfiguration[] tenants)
            => ConfigRepo.Setup(r => r.GetAllTenantConfigurationsAsync()).ReturnsAsync(tenants.ToList());
    }

    private static WhatsNewFeedEntry Entry(string channel, string id, string? title = null, string body = "Body text.", int daysAgo = 0)
        => new()
        {
            Channel = channel,
            Id = id,
            AddedUtc = new DateTime(2026, 9, 8, 0, 0, 0, DateTimeKind.Utc).AddDays(-daysAgo),
            Period = "September 2026",
            Title = title,
            Body = body,
            Link = null,
        };

    private static WhatsNewFeed Feed(params WhatsNewFeedEntry[] entries) => new()
    {
        DocsCommit = "abc1234",
        Entries = entries,
        DocsUrls = new Dictionary<string, string>
        {
            [WhatsNewFeed.PlatformChannel] = Constants.DocsBaseUrl + "/changelog/platform-changelog",
            [WhatsNewFeed.AgentChannel] = Constants.DocsBaseUrl + "/changelog/agent-changelog",
        },
    };

    private static readonly string[] AllChannels = { WhatsNewFeed.PlatformChannel, WhatsNewFeed.AgentChannel, WhatsNewFeed.AnnouncementsChannel };

    private static readonly string AnnouncementsPage = Constants.DocsBaseUrl + "/troubleshooting-and-support/service-announcements";

    /// <summary>A payload that carries the announcements channel (entries or not).</summary>
    private static WhatsNewFeed FeedWithAnnouncements(params WhatsNewFeedEntry[] entries)
    {
        var feed = Feed(entries);
        feed.PresentChannels = AllChannels;
        feed.DocsUrls = new Dictionary<string, string>(feed.DocsUrls) { [WhatsNewFeed.AnnouncementsChannel] = AnnouncementsPage };
        return feed;
    }

    /// <summary>A service announcement as the generator emits it: title "Announcement {id}", anchored link, no period.</summary>
    private static WhatsNewFeedEntry Announcement(string id, string kind = "Change", int daysAgo = 0, string body = "Lead paragraph.")
    {
        var entry = Entry(WhatsNewFeed.AnnouncementsChannel, id, title: $"Announcement {id}", body: body, daysAgo: daysAgo);
        entry.Period = string.Empty;
        entry.Kind = kind;
        entry.Link = $"{AnnouncementsPage}#id-{id}";
        return entry;
    }

    private static TenantConfiguration Tenant(string id, params NotificationChannel[] channels) => new()
    {
        TenantId = id,
        NotificationChannelsJson = NotificationChannel.SerializeList(channels),
    };

    private static NotificationChannel Channel(string id, bool whatsNew, bool enabled = true, string url = "https://hooks.example/x", bool announcements = false)
        => new() { Id = id, Name = id, ProviderType = 20, Url = url, Enabled = enabled, NotifyOnWhatsNew = whatsNew, NotifyOnServiceAnnouncements = announcements, NotifyOnSuccess = true };

    // ── Feed parsing ──────────────────────────────────────────────────────

    [Fact]
    public void Parse_ValidPayload_YieldsEntriesForBothChannels()
    {
        const string json = """
        {
          "schemaVersion": 1,
          "generatedUtc": "2026-09-08T10:00:00.000Z",
          "docsCommit": "deadbee",
          "channels": {
            "platform": { "docsUrl": "https://docs.autopilotmonitor.com/changelog/platform-changelog", "entries": [
              { "id": "0a1b2c3d", "addedUtc": "2026-09-07T09:00:00.000Z", "period": "September 2026", "title": "**Bold lead**", "body": "Body with [link](https://docs.autopilotmonitor.com/x).", "link": "https://docs.autopilotmonitor.com/x" }
            ] },
            "agent": { "docsUrl": "https://docs.autopilotmonitor.com/changelog/agent-changelog", "entries": [
              { "id": "ffffffff", "addedUtc": "2026-09-01T09:00:00.000Z", "period": "September 2026", "title": null, "body": "Agent bullet.", "link": null }
            ] }
          }
        }
        """;

        var feed = WhatsNewFeed.Parse(json);

        Assert.NotNull(feed);
        Assert.Equal("deadbee", feed!.DocsCommit);
        Assert.Equal(2, feed.Entries.Count);
        Assert.Equal("platform:0a1b2c3d", feed.Entries[0].Key);
        Assert.Equal("agent:ffffffff", feed.Entries[1].Key);
        Assert.Equal(new DateTime(2026, 9, 7, 9, 0, 0, DateTimeKind.Utc), feed.Entries[0].AddedUtc);
        Assert.Equal("https://docs.autopilotmonitor.com/changelog/agent-changelog", feed.DocsUrls[WhatsNewFeed.AgentChannel]);
    }

    [Fact]
    public void Parse_OffShape_YieldsNull()
    {
        Assert.Null(WhatsNewFeed.Parse(null));
        Assert.Null(WhatsNewFeed.Parse(""));
        Assert.Null(WhatsNewFeed.Parse("not json"));
        Assert.Null(WhatsNewFeed.Parse("""{"schemaVersion":2,"channels":{"platform":{"entries":[]},"agent":{"entries":[]}}}"""));
        // Missing channel
        Assert.Null(WhatsNewFeed.Parse("""{"schemaVersion":1,"channels":{"platform":{"entries":[]}}}"""));
        // Entry without id
        Assert.Null(WhatsNewFeed.Parse("""{"schemaVersion":1,"channels":{"platform":{"entries":[{"addedUtc":"2026-09-07T09:00:00Z","body":"x"}]},"agent":{"entries":[]}}}"""));
    }

    [Fact]
    public void Parse_AnnouncementsChannel_IsOptionalAndCarriesKind()
    {
        var withoutChannel = WhatsNewFeed.Parse("""{"schemaVersion":1,"channels":{"platform":{"entries":[]},"agent":{"entries":[]}}}""");
        Assert.NotNull(withoutChannel);
        Assert.Equal(new[] { "platform", "agent" }, withoutChannel!.PresentChannels);

        const string json = """
        {
          "schemaVersion": 1,
          "channels": {
            "platform": { "entries": [] },
            "agent": { "entries": [] },
            "announcements": { "docsUrl": "https://docs.autopilotmonitor.com/troubleshooting-and-support/service-announcements", "entries": [
              { "id": "5ba9e486", "addedUtc": "2026-11-30T00:00:00.000Z", "kind": "Change", "title": "Backups Kept 90 Days", "body": "First.\n\nSecond.", "link": "https://docs.autopilotmonitor.com/troubleshooting-and-support/service-announcements#id-2026-11-30-change-backups-kept-90-days" }
            ] }
          }
        }
        """;

        var feed = WhatsNewFeed.Parse(json);

        Assert.NotNull(feed);
        Assert.Equal(new[] { "platform", "agent", "announcements" }, feed!.PresentChannels);
        var entry = Assert.Single(feed.Entries);
        Assert.Equal("announcements:5ba9e486", entry.Key);
        Assert.Equal("Change", entry.Kind);
        Assert.Equal("Backups Kept 90 Days", entry.Title);
        Assert.Equal("First.\n\nSecond.", entry.Body);
        Assert.Equal(string.Empty, entry.Period);
        Assert.Equal(new DateTime(2026, 11, 30, 0, 0, 0, DateTimeKind.Utc), entry.AddedUtc);
    }

    [Fact]
    public void Parse_MalformedAnnouncementsChannel_YieldsNull()
    {
        Assert.Null(WhatsNewFeed.Parse("""{"schemaVersion":1,"channels":{"platform":{"entries":[]},"agent":{"entries":[]},"announcements":[]}}"""));
        Assert.Null(WhatsNewFeed.Parse("""{"schemaVersion":1,"channels":{"platform":{"entries":[]},"agent":{"entries":[]},"announcements":{"entries":[{"body":"no id"}]}}}"""));
    }

    // ── Run semantics ─────────────────────────────────────────────────────

    [Fact]
    public async Task Run_FeedUnavailable_DoesNotTouchStateOrSend()
    {
        var h = new Harness();
        h.SetFeed(null);
        h.StateRepo.Seed("platform:old");

        var result = await h.Service.RunAsync();

        Assert.True(result.FeedUnavailable);
        Assert.Equal(0, h.StateRepo.Writes);
        Assert.Empty(h.Sent);
    }

    [Fact]
    public async Task Run_FirstRun_BaselinesWithoutSending()
    {
        var h = new Harness();
        h.SetFeed(Feed(Entry("platform", "a"), Entry("agent", "b")));
        h.SetTenants(Tenant("t1", Channel("c1", whatsNew: true)));

        var result = await h.Service.RunAsync();

        Assert.True(result.Baselined);
        Assert.Empty(h.Sent);
        Assert.NotNull(h.StateRepo.Current);
        Assert.Equal(new[] { "agent:b", "platform:a" }, h.StateRepo.Current!.KnownEntryKeys.OrderBy(k => k));
        Assert.Equal("abc1234", h.StateRepo.Current.LastDocsCommit);
        Assert.Null(h.StateRepo.Current.LastNotifiedUtc);
    }

    [Fact]
    public async Task Run_EmptyKnownSet_IsTreatedAsBaseline()
    {
        var h = new Harness();
        h.StateRepo.Seed(); // row exists, no keys
        h.SetFeed(Feed(Entry("platform", "a")));
        h.SetTenants(Tenant("t1", Channel("c1", whatsNew: true)));

        var result = await h.Service.RunAsync();

        Assert.True(result.Baselined);
        Assert.Empty(h.Sent);
    }

    [Fact]
    public async Task Run_NothingNew_NoSendAndNoWriteWhenUnchanged()
    {
        var h = new Harness();
        h.StateRepo.Seed("platform:a", "agent:b");
        h.SetFeed(Feed(Entry("platform", "a"), Entry("agent", "b")));
        h.SetTenants(Tenant("t1", Channel("c1", whatsNew: true)));

        var result = await h.Service.RunAsync();

        Assert.Equal(0, result.NewEntries);
        Assert.Empty(h.Sent);
        Assert.Equal(0, h.StateRepo.Writes);
    }

    [Fact]
    public async Task Run_EntriesRolledOut_UpdatesWatermarkWithoutSending()
    {
        var h = new Harness();
        h.StateRepo.Seed("platform:a", "platform:old");
        h.SetFeed(Feed(Entry("platform", "a")));

        var result = await h.Service.RunAsync();

        Assert.Equal(0, result.NewEntries);
        Assert.Empty(h.Sent);
        Assert.Equal(1, h.StateRepo.Writes);
        Assert.Equal(new[] { "platform:a" }, h.StateRepo.Current!.KnownEntryKeys.ToArray());
    }

    [Fact]
    public async Task Run_NewEntries_SendsOneDigestPerTenantToOptedInChannelsOnly()
    {
        var h = new Harness();
        h.StateRepo.Seed("platform:a");
        h.SetFeed(Feed(Entry("platform", "a"), Entry("platform", "b", title: "**New** thing"), Entry("agent", "c")));
        h.SetTenants(
            Tenant("opted-in", Channel("yes", whatsNew: true), Channel("no", whatsNew: false), Channel("disabled", whatsNew: true, enabled: false)),
            Tenant("not-opted-in", Channel("no", whatsNew: false)),
            Tenant("no-channels"));

        var result = await h.Service.RunAsync();

        Assert.Equal(2, result.NewEntries);
        Assert.Equal(1, result.TenantsNotified);
        Assert.Equal(1, result.ChannelsNotified);

        var (channels, alert) = Assert.Single(h.Sent);
        Assert.Equal("yes", Assert.Single(channels).Id);
        Assert.Equal("whats_new", alert.EventType);
        Assert.Equal(NotificationScope.Tenant("opted-in"), Assert.Single(h.Scopes));
        Assert.Equal(2, alert.Sections.Count);
        Assert.Contains("2 new updates", alert.Summary);
        Assert.Contains("1 platform, 1 agent", alert.Summary);

        // Watermark advanced to the full live set and marked as notified.
        var state = h.StateRepo.Current!;
        Assert.Equal(new[] { "agent:c", "platform:a", "platform:b" }, state.KnownEntryKeys.OrderBy(k => k));
        Assert.Equal(h.Now, state.LastNotifiedUtc);
        Assert.Equal(2, state.LastNotifiedEntryCount);
    }

    [Fact]
    public async Task Run_NewEntries_DispatchesEachDigestOnTheTenantsOwnScope()
    {
        const string first = "11111111-1111-1111-1111-111111111111";
        const string second = "22222222-2222-2222-2222-222222222222";
        var h = new Harness();
        h.StateRepo.Seed("platform:a");
        h.SetFeed(Feed(Entry("platform", "a"), Entry("platform", "b")));
        h.SetTenants(Tenant(first, Channel("c1", whatsNew: true)), Tenant(second, Channel("c2", whatsNew: true)));

        var result = await h.Service.RunAsync();

        // One digest per tenant, each on that tenant's scope — a Push channel resolves its devices from it.
        Assert.Equal(2, result.TenantsNotified);
        Assert.Equal(new[] { NotificationScope.Tenant(first), NotificationScope.Tenant(second) }, h.Scopes);
    }

    [Fact]
    public async Task Run_SkipsDisabledTenants()
    {
        var h = new Harness();
        h.StateRepo.Seed("platform:a");
        h.SetFeed(Feed(Entry("platform", "a"), Entry("platform", "b")));
        var disabled = Tenant("off", Channel("yes", whatsNew: true));
        disabled.Disabled = true;
        h.SetTenants(disabled);

        var result = await h.Service.RunAsync();

        Assert.Equal(1, result.NewEntries);
        Assert.Empty(h.Sent);
    }

    [Fact]
    public async Task Run_LostRace_DoesNotSend()
    {
        var h = new Harness();
        h.StateRepo.Seed("platform:a");
        h.StateRepo.ConflictsToInject = 1;
        h.SetFeed(Feed(Entry("platform", "a"), Entry("platform", "b")));
        h.SetTenants(Tenant("t1", Channel("c1", whatsNew: true)));

        var result = await h.Service.RunAsync();

        Assert.True(result.LostRace);
        Assert.Empty(h.Sent);
        h.ConfigRepo.Verify(r => r.GetAllTenantConfigurationsAsync(), Times.Never);
    }

    [Fact]
    public async Task Run_SecondRunAfterAnnouncement_IsQuiet()
    {
        var h = new Harness();
        h.StateRepo.Seed("platform:a");
        h.SetFeed(Feed(Entry("platform", "a"), Entry("platform", "b")));
        h.SetTenants(Tenant("t1", Channel("c1", whatsNew: true)));

        await h.Service.RunAsync();
        var second = await h.Service.RunAsync();

        Assert.Equal(0, second.NewEntries);
        Assert.Single(h.Sent);
    }

    [Fact]
    public async Task Run_LegacySingleWebhookTenant_NeverReceivesWhatsNew()
    {
        var h = new Harness();
        h.StateRepo.Seed("platform:a");
        h.SetFeed(Feed(Entry("platform", "a"), Entry("platform", "b")));
        h.SetTenants(new TenantConfiguration
        {
            TenantId = "legacy",
            WebhookUrl = "https://hooks.example/legacy",
            WebhookProviderType = 2,
            WebhookNotifyOnSuccess = true,
        });

        var result = await h.Service.RunAsync();

        Assert.Equal(1, result.NewEntries);
        Assert.Empty(h.Sent);
    }

    [Fact]
    public async Task Run_FirstRun_RecordsEveryChannelThePayloadCarries()
    {
        var h = new Harness();
        h.SetFeed(FeedWithAnnouncements(Entry("platform", "a"), Entry("announcements", "x")));

        var result = await h.Service.RunAsync();

        Assert.True(result.Baselined);
        Assert.Equal(new[] { "agent", "announcements", "platform" }, h.StateRepo.Current!.KnownChannels.OrderBy(c => c));
    }

    [Fact]
    public async Task Run_ChannelAppearsForTheFirstTime_IsRecordedWhileKnownChannelsStillAnnounce()
    {
        var h = new Harness();
        h.StateRepo.Seed("platform:a");
        h.SetFeed(FeedWithAnnouncements(Entry("platform", "a"), Entry("platform", "b"), Announcement("x"), Announcement("y")));
        h.SetTenants(Tenant("t1", Channel("c1", whatsNew: true, announcements: true)));

        var result = await h.Service.RunAsync();

        Assert.Equal(1, result.NewEntries);
        Assert.Equal(0, result.Announcements);
        var (_, alert) = Assert.Single(h.Sent);
        Assert.Equal("whats_new", alert.EventType);
        Assert.Single(alert.Sections);
        var state = h.StateRepo.Current!;
        Assert.Equal(new[] { "announcements:x", "announcements:y", "platform:a", "platform:b" }, state.KnownEntryKeys.OrderBy(k => k));
        Assert.Contains("announcements", state.KnownChannels);
    }

    [Fact]
    public async Task Run_ChannelAppearsWithNothingElseNew_RecordsItWithoutSending()
    {
        var h = new Harness();
        h.StateRepo.Seed("platform:a");
        h.SetFeed(FeedWithAnnouncements(Entry("platform", "a"), Announcement("x")));
        h.SetTenants(Tenant("t1", Channel("c1", whatsNew: true, announcements: true)));

        var result = await h.Service.RunAsync();

        Assert.Equal(0, result.NewEntries);
        Assert.Equal(0, result.Announcements);
        Assert.Empty(h.Sent);
        Assert.Equal(1, h.StateRepo.Writes);
        Assert.Contains("announcements:x", h.StateRepo.Current!.KnownEntryKeys);
    }

    [Fact]
    public async Task Run_ChannelAppearsEmpty_IsStoredSoItsFirstEntryCountsAsNew()
    {
        var h = new Harness();
        h.StateRepo.Seed("platform:a");
        h.SetFeed(FeedWithAnnouncements(Entry("platform", "a")));

        await h.Service.RunAsync();

        // Same keys as before, but the channel must be remembered: otherwise its first entry
        // would arrive on a channel the state does not know and be recorded silently.
        Assert.Equal(1, h.StateRepo.Writes);
        Assert.Contains("announcements", h.StateRepo.Current!.KnownChannels);
    }

    [Fact]
    public async Task Run_NewAnnouncement_NeverJoinsTheDigest()
    {
        var h = new Harness();
        h.StateRepo.SeedWithChannels(AllChannels, "platform:a", "announcements:x");
        h.SetFeed(FeedWithAnnouncements(Entry("platform", "a"), Entry("platform", "b"), Announcement("x"), Announcement("y")));
        h.SetTenants(Tenant("t1", Channel("c1", whatsNew: true)));

        var result = await h.Service.RunAsync();

        Assert.Equal(1, result.NewEntries);
        var (_, alert) = Assert.Single(h.Sent);
        Assert.Single(alert.Sections);
        Assert.StartsWith("Platform", alert.Sections[0].Title);
        Assert.Equal(2, h.StateRepo.Current!.LastNotifiedEntryCount); // the digest's entry plus the announcement
        Assert.Contains("announcements:y", h.StateRepo.Current.KnownEntryKeys);
    }

    [Fact]
    public async Task Run_OnlyAnAnnouncementIsNew_SendsItWithoutADigest()
    {
        var h = new Harness();
        h.StateRepo.SeedWithChannels(AllChannels, "platform:a", "announcements:x");
        h.SetFeed(FeedWithAnnouncements(Entry("platform", "a"), Announcement("x"), Announcement("y")));
        h.SetTenants(Tenant("t1", Channel("c1", whatsNew: true, announcements: true)));

        var result = await h.Service.RunAsync();

        Assert.Equal(0, result.NewEntries);
        Assert.Equal(1, result.Announcements);
        var (_, alert) = Assert.Single(h.Sent);
        Assert.Equal(NotificationAlertBuilder.ServiceAnnouncementEventType, alert.EventType);
        Assert.Equal("📢 Announcement y", alert.Title);
        Assert.Contains("announcements:y", h.StateRepo.Current!.KnownEntryKeys);
        Assert.Equal(h.Now, h.StateRepo.Current.LastNotifiedUtc);
        Assert.Equal(1, h.StateRepo.Current.LastNotifiedEntryCount);
    }

    [Fact]
    public async Task Run_ChannelGoneAndBack_IsRecordedAgainNotAnnounced()
    {
        var h = new Harness();
        h.StateRepo.SeedWithChannels(AllChannels, "platform:a", "announcements:x");
        h.SetTenants(Tenant("t1", Channel("c1", whatsNew: true, announcements: true)));

        // A web rollback ships a payload without the channel …
        h.SetFeed(Feed(Entry("platform", "a")));
        await h.Service.RunAsync();
        Assert.Equal(new[] { "agent", "platform" }, h.StateRepo.Current!.KnownChannels.OrderBy(c => c));

        // … and the next deploy brings it back with an entry the rollback window never saw.
        h.SetFeed(FeedWithAnnouncements(Entry("platform", "a"), Announcement("x"), Announcement("y")));
        var result = await h.Service.RunAsync();

        Assert.Equal(0, result.NewEntries);
        Assert.Equal(0, result.Announcements);
        Assert.Empty(h.Sent);
        Assert.Equal(new[] { "announcements:x", "announcements:y", "platform:a" }, h.StateRepo.Current!.KnownEntryKeys.OrderBy(k => k));
        Assert.Contains("announcements", h.StateRepo.Current.KnownChannels);
    }

    [Fact]
    public async Task Run_UnreadableKnownChannels_RecordsWhatIsNewWithoutSending()
    {
        var h = new Harness();
        // What the repository returns for a malformed KnownChannelsJson column.
        h.StateRepo.SeedWithChannels(Array.Empty<string>(), "platform:a");
        h.SetFeed(Feed(Entry("platform", "a"), Entry("platform", "b")));
        h.SetTenants(Tenant("t1", Channel("c1", whatsNew: true)));

        var result = await h.Service.RunAsync();

        // At-most-once: the entry new in this run is dropped rather than risking a repeat,
        // and the stored channel set is whole again for the next run.
        Assert.Equal(0, result.NewEntries);
        Assert.Empty(h.Sent);
        Assert.Contains("platform:b", h.StateRepo.Current!.KnownEntryKeys);
        Assert.Equal(new[] { "agent", "platform" }, h.StateRepo.Current.KnownChannels.OrderBy(c => c));
    }

    // ── Service announcements ─────────────────────────────────────────────

    [Fact]
    public async Task Run_NewAnnouncement_GoesToItsSubscribersAndTheDigestToItsOwn()
    {
        var h = new Harness();
        h.StateRepo.SeedWithChannels(AllChannels, "platform:a", "announcements:x");
        h.SetFeed(FeedWithAnnouncements(Entry("platform", "a"), Entry("platform", "b"), Announcement("x"), Announcement("y")));
        h.SetTenants(Tenant("t1",
            Channel("digest-only", whatsNew: true),
            Channel("announcements-only", whatsNew: false, announcements: true),
            Channel("both", whatsNew: true, announcements: true),
            Channel("disabled", whatsNew: true, enabled: false, announcements: true)));

        var result = await h.Service.RunAsync();

        Assert.Equal(1, result.NewEntries);
        Assert.Equal(1, result.Announcements);
        Assert.Equal(2, h.Sent.Count);
        Assert.Equal("whats_new", h.Sent[0].Alert.EventType);
        Assert.Equal(new[] { "digest-only", "both" }, h.Sent[0].Channels.Select(c => c.Id));
        Assert.Equal(NotificationAlertBuilder.ServiceAnnouncementEventType, h.Sent[1].Alert.EventType);
        Assert.Equal(new[] { "announcements-only", "both" }, h.Sent[1].Channels.Select(c => c.Id));
        Assert.All(h.Scopes, scope => Assert.Equal(NotificationScope.Tenant("t1"), scope));
        h.ConfigRepo.Verify(r => r.GetAllTenantConfigurationsAsync(), Times.Once);
    }

    [Fact]
    public async Task Run_SeveralNewAnnouncements_GoOutOneByOneOldestFirst()
    {
        var h = new Harness();
        h.StateRepo.SeedWithChannels(AllChannels, "platform:a", "announcements:x");
        h.SetFeed(FeedWithAnnouncements(Entry("platform", "a"), Announcement("newer"), Announcement("older", daysAgo: 3), Announcement("x", daysAgo: 9)));
        h.SetTenants(Tenant("t1", Channel("c1", whatsNew: false, announcements: true)));

        var result = await h.Service.RunAsync();

        Assert.Equal(2, result.Announcements);
        Assert.Equal(new[] { "📢 Announcement older", "📢 Announcement newer" }, h.Sent.Select(s => s.Alert.Title));
    }

    [Fact]
    public async Task Run_AnnouncementBeyondTheMaxAge_IsClaimedWithoutAMessage()
    {
        var h = new Harness();
        h.StateRepo.SeedWithChannels(AllChannels, "platform:a", "announcements:x");
        // "slid-back" re-entered the window after a newer entry was deleted; "recent" is just inside the limit.
        h.SetFeed(FeedWithAnnouncements(Entry("platform", "a"), Announcement("x"), Announcement("recent", daysAgo: 29), Announcement("slid-back", daysAgo: 31)));
        h.SetTenants(Tenant("t1", Channel("c1", whatsNew: false, announcements: true)));

        var result = await h.Service.RunAsync();

        Assert.Equal(1, result.Announcements);
        Assert.Equal(1, result.StaleAnnouncements);
        var (_, alert) = Assert.Single(h.Sent);
        Assert.Equal("📢 Announcement recent", alert.Title);
        Assert.Contains("announcements:slid-back", h.StateRepo.Current!.KnownEntryKeys);
    }

    [Fact]
    public async Task Run_OnlyAStaleAnnouncementIsNew_SendsNothingAndLeavesLastNotified()
    {
        var h = new Harness();
        h.StateRepo.SeedWithChannels(AllChannels, "platform:a", "announcements:x");
        h.SetFeed(FeedWithAnnouncements(Entry("platform", "a"), Announcement("x"), Announcement("slid-back", daysAgo: 60)));
        h.SetTenants(Tenant("t1", Channel("c1", whatsNew: true, announcements: true)));

        var result = await h.Service.RunAsync();

        Assert.Equal(1, result.StaleAnnouncements);
        Assert.Empty(h.Sent);
        Assert.Contains("announcements:slid-back", h.StateRepo.Current!.KnownEntryKeys);
        Assert.Null(h.StateRepo.Current.LastNotifiedUtc);
        h.ConfigRepo.Verify(r => r.GetAllTenantConfigurationsAsync(), Times.Never);
    }

    [Fact]
    public async Task Run_LostRace_SendsNoAnnouncement()
    {
        var h = new Harness();
        h.StateRepo.SeedWithChannels(AllChannels, "platform:a", "announcements:x");
        h.StateRepo.ConflictsToInject = 1;
        h.SetFeed(FeedWithAnnouncements(Entry("platform", "a"), Announcement("x"), Announcement("y")));
        h.SetTenants(Tenant("t1", Channel("c1", whatsNew: false, announcements: true)));

        var result = await h.Service.RunAsync();

        Assert.True(result.LostRace);
        Assert.Empty(h.Sent);
    }

    [Fact]
    public async Task Run_LegacySingleWebhookTenant_NeverReceivesServiceAnnouncements()
    {
        var h = new Harness();
        h.StateRepo.SeedWithChannels(AllChannels, "platform:a", "announcements:x");
        h.SetFeed(FeedWithAnnouncements(Entry("platform", "a"), Announcement("x"), Announcement("y")));
        h.SetTenants(new TenantConfiguration
        {
            TenantId = "legacy",
            WebhookUrl = "https://hooks.example/legacy",
            WebhookProviderType = 2,
            WebhookNotifyOnSuccess = true,
        });

        var result = await h.Service.RunAsync();

        Assert.Equal(1, result.Announcements);
        Assert.Empty(h.Sent);
    }

    // ── E-mail updates ────────────────────────────────────────────────────

    [Fact]
    public async Task Run_NewBatch_GoesToTheConfirmedSubscribersAfterTheChannels()
    {
        var h = new Harness();
        await h.Mail.SubscribeConfirmedAsync();
        h.StateRepo.SeedWithChannels(AllChannels, "platform:a", "announcements:x");
        h.SetFeed(FeedWithAnnouncements(Entry("platform", "a"), Entry("platform", "b", title: "Platform news"), Entry("agent", "c"), Announcement("x"), Announcement("y")));
        h.SetTenants(Tenant("t1", Channel("c1", whatsNew: true, announcements: true)));

        var result = await h.Service.RunAsync();

        Assert.Equal(2, h.Sent.Count);
        Assert.Equal(new EmailUpdatesSendResult(1, 1, 0, 0), result.EmailUpdates);
        var mail = Assert.Single(h.UpdateMails);
        Assert.Equal(EmailUpdatesHarness.Anna.Upn, mail.To);
        Assert.Equal("Service announcement: Announcement y", mail.Subject);
        Assert.Contains("Platform news", mail.Text);
        Assert.DoesNotContain("Announcement x", mail.Text);

        var sent = Assert.Single(h.Events("EmailUpdatesSent"));
        Assert.Equal(new Dictionary<string, string>
        {
            ["Recipients"] = "1", ["Accepted"] = "1", ["Removed"] = "0", ["Failed"] = "0",
            ["WhatsNewEntries"] = "2", ["Announcements"] = "1", ["DocsCommit"] = "abc1234",
        }, sent.Properties.OrderBy(p => p.Key).ToDictionary(p => p.Key, p => p.Value));
    }

    [Fact]
    public async Task Run_EmailUpdatesSentCountsEachOutcome()
    {
        var h = new Harness();
        await h.Mail.SubscribeConfirmedAsync();
        // One accepted, two refused for good, three failed otherwise: every count differs, so no two can trade places.
        var answers = new[] { "hard-bounce", "hard-bounce", "soft-bounce", "soft-bounce", "soft-bounce" };
        for (var i = 0; i < answers.Length; i++)
        {
            var address = $"subscriber{i}@contoso.invalid";
            var caller = new EmailUpdatesCaller(EmailUpdatesHarness.HomeTenant, $"bbbbbbbb-0000-0000-0000-00000000000{i}", address);
            Assert.True((await h.Mail.Sut.ConfirmAsync(await h.Mail.SubscribeAsync(EmailUpdatesHarness.Request(address), caller))).Ok);
            h.Mail.Provider.Answers[address] = ("rejected", answers[i]);
        }
        h.StateRepo.Seed("platform:a");
        h.SetFeed(Feed(Entry("platform", "a"), Entry("platform", "b"), Entry("agent", "c")));

        var result = await h.Service.RunAsync();

        Assert.Equal(new EmailUpdatesSendResult(6, 1, 2, 3), result.EmailUpdates);
        var sent = Assert.Single(h.Events("EmailUpdatesSent")).Properties;
        Assert.Equal(("6", "1", "2", "3"), (sent["Recipients"], sent["Accepted"], sent["Removed"], sent["Failed"]));
        Assert.Equal(("2", "0"), (sent["WhatsNewEntries"], sent["Announcements"]));
    }

    [Fact]
    public async Task Run_WithoutSubscribers_StillReportsTheMailStep()
    {
        var h = new Harness();
        h.StateRepo.Seed("platform:a");
        h.SetFeed(Feed(Entry("platform", "a"), Entry("platform", "b")));

        var result = await h.Service.RunAsync();

        Assert.Equal(new EmailUpdatesSendResult(0, 0, 0, 0), result.EmailUpdates);
        Assert.Equal("0", Assert.Single(h.Events("EmailUpdatesSent")).Properties["Recipients"]);
    }

    [Fact]
    public async Task Run_BaselineNothingNewLostRaceOrOnlyStale_SendsNoMail()
    {
        var baseline = new Harness();
        await baseline.Mail.SubscribeConfirmedAsync();
        baseline.SetFeed(Feed(Entry("platform", "a")));

        var quiet = new Harness();
        await quiet.Mail.SubscribeConfirmedAsync();
        quiet.StateRepo.Seed("platform:a");
        quiet.SetFeed(Feed(Entry("platform", "a")));

        var lost = new Harness();
        await lost.Mail.SubscribeConfirmedAsync();
        lost.StateRepo.Seed("platform:a");
        lost.StateRepo.ConflictsToInject = 1;
        lost.SetFeed(Feed(Entry("platform", "a"), Entry("platform", "b")));

        var stale = new Harness();
        await stale.Mail.SubscribeConfirmedAsync();
        stale.StateRepo.SeedWithChannels(AllChannels, "platform:a", "announcements:x");
        stale.SetFeed(FeedWithAnnouncements(Entry("platform", "a"), Announcement("x"), Announcement("slid-back", daysAgo: 60)));

        foreach (var h in new[] { baseline, quiet, lost, stale })
        {
            var result = await h.Service.RunAsync();

            Assert.Null(result.EmailUpdates);
            Assert.Empty(h.UpdateMails);
            Assert.Empty(h.Events("EmailUpdatesSent"));
        }
    }

    [Fact]
    public async Task Run_UnreadableSubscriptions_LoseTheMailsButKeepTheChannelResult()
    {
        var h = new Harness();
        await h.Mail.SubscribeConfirmedAsync();
        h.Mail.Repo.FailRowScan = true;
        h.StateRepo.Seed("platform:a");
        h.SetFeed(Feed(Entry("platform", "a"), Entry("platform", "b")));
        h.SetTenants(Tenant("t1", Channel("c1", whatsNew: true)));

        var result = await h.Service.RunAsync();

        Assert.Equal(1, result.NewEntries);
        Assert.Equal(1, result.ChannelsNotified);
        Assert.Single(h.Sent);
        Assert.Null(result.EmailUpdates);
        Assert.Empty(h.UpdateMails);
        Assert.Empty(h.Events("EmailUpdatesSent"));
        Assert.Contains("platform:b", h.StateRepo.Current!.KnownEntryKeys);
    }

    // ── State row ─────────────────────────────────────────────────────────

    [Fact]
    public void StateRow_WrittenBeforeKnownChannels_ReadsAsTheChangelogChannels()
    {
        var legacy = new TableEntity("WhatsNewNotifications", "state") { ["KnownEntryKeysJson"] = "[\"platform:a\"]" };

        var state = TableWhatsNewNotificationStateRepository.MapFromEntity(legacy, NullLogger.Instance);

        Assert.Equal(new[] { "agent", "platform" }, state.KnownChannels.OrderBy(c => c));
        Assert.Equal(new[] { "platform:a" }, state.KnownEntryKeys);
    }

    [Fact]
    public void StateRow_RoundTripsKnownChannels_AndReadsMalformedOnesAsNone()
    {
        var state = new WhatsNewNotificationState
        {
            KnownEntryKeys = new HashSet<string>(new[] { "announcements:x" }, StringComparer.Ordinal),
            KnownChannels = new HashSet<string>(AllChannels, StringComparer.Ordinal),
        };

        var entity = TableWhatsNewNotificationStateRepository.MapToEntity(state);
        var read = TableWhatsNewNotificationStateRepository.MapFromEntity(entity, NullLogger.Instance);
        Assert.Equal(AllChannels.OrderBy(c => c), read.KnownChannels.OrderBy(c => c));

        entity["KnownChannelsJson"] = "not json";
        Assert.Empty(TableWhatsNewNotificationStateRepository.MapFromEntity(entity, NullLogger.Instance).KnownChannels);
    }

    // ── Digest shape ──────────────────────────────────────────────────────

    [Fact]
    public void BuildWhatsNewAlert_NewestFirst_PlainText_Actions()
    {
        var entries = new List<WhatsNewFeedEntry>
        {
            Entry("agent", "old", body: "Older agent `fix` here.", daysAgo: 5),
            Entry("platform", "new", title: "**Rules editor** revamp", body: "Read the [guide](https://docs.autopilotmonitor.com/g) for _details_."),
        };
        var docs = new Dictionary<string, string>
        {
            [WhatsNewFeed.PlatformChannel] = Constants.DocsBaseUrl + "/changelog/platform-changelog",
            [WhatsNewFeed.AgentChannel] = Constants.DocsBaseUrl + "/changelog/agent-changelog",
        };

        var alert = NotificationAlertBuilder.BuildWhatsNewAlert(entries, docs, WhatsNewNotificationService.PortalWhatsNewUrl("platform"));

        Assert.Equal(2, alert.Sections.Count);
        Assert.StartsWith("Platform \u00b7 Sep 8, 2026 \u2014 Rules editor revamp", alert.Sections[0].Title);
        Assert.Equal("Read the guide for details.", alert.Sections[0].Text);
        Assert.StartsWith("Agent \u00b7 Sep 3, 2026", alert.Sections[1].Title);
        Assert.Equal("Older agent fix here.", alert.Sections[1].Text);

        Assert.Equal(2, alert.Actions.Count);
        Assert.Equal(Constants.PortalBaseUrl + "/dashboard?whats-new=platform", alert.Actions[0].Url);
        // Tie (1 platform, 1 agent) → platform changelog.
        Assert.Equal(Constants.DocsBaseUrl + "/changelog/platform-changelog", alert.Actions[1].Url);
    }

    [Fact]
    public void BuildWhatsNewAlert_CapsSectionsAndFoldsRemainder()
    {
        var entries = Enumerable.Range(0, NotificationAlertBuilder.WhatsNewMaxSections + 3)
            .Select(i => Entry("agent", $"id{i}", body: $"Bullet {i}", daysAgo: i))
            .ToList();

        var alert = NotificationAlertBuilder.BuildWhatsNewAlert(entries, null, WhatsNewNotificationService.PortalWhatsNewUrl("agent"));

        Assert.Equal(NotificationAlertBuilder.WhatsNewMaxSections + 1, alert.Sections.Count);
        Assert.Contains("+ 3 more updates", alert.Sections[^1].Text);
        Assert.Single(alert.Actions); // no docs URLs → only the portal button
        Assert.Contains($"{entries.Count} new updates", alert.Summary);
    }

    [Fact]
    public void BuildWhatsNewAlert_EmailText_CarriesSectionsAndLinks()
    {
        var alert = NotificationAlertBuilder.BuildWhatsNewAlert(
            new List<WhatsNewFeedEntry> { Entry("platform", "p", title: "**Lead**", body: "Body.") },
            null,
            WhatsNewNotificationService.PortalWhatsNewUrl("platform"));

        var text = EmailAlertRenderer.Text(alert);

        Assert.Contains("What's new in Autopilot Monitor", text);
        Assert.Contains("Platform \u00b7 Sep 8, 2026 \u2014 Lead", text);
        Assert.Contains("Body.", text);
        Assert.Contains("Open What's new: " + Constants.PortalBaseUrl + "/dashboard?whats-new=platform", text);
    }

    // ── Announcement shape ────────────────────────────────────────────────

    [Fact]
    public void BuildServiceAnnouncementAlert_TitleTypeDateLeadAndButton()
    {
        var entry = Announcement("b", kind: "Breaking",
            body: "IME **1.101.x** drops the `DO` lines. See [the guide](https://docs.autopilotmonitor.com/g).\n\nThe second paragraph stays on the page.");
        entry.Title = "**IME 1.101.x** Removes Telemetry";

        var alert = NotificationAlertBuilder.BuildServiceAnnouncementAlert(entry, AnnouncementsPage);

        Assert.Equal("service_announcement", alert.EventType);
        Assert.Equal("📢 IME 1.101.x Removes Telemetry", alert.Title);
        Assert.Equal("Service announcement · Breaking · Sep 8, 2026", alert.Summary);
        Assert.Equal(NotificationSeverity.Warning, alert.Severity);
        Assert.Equal("FFA500", alert.ThemeColor);
        Assert.Equal("IME 1.101.x drops the DO lines. See the guide.", Assert.Single(alert.Sections).Text);
        Assert.Empty(alert.Facts);
        var action = Assert.Single(alert.Actions);
        Assert.Equal("Read the announcement", action.Title);
        Assert.Equal(AnnouncementsPage + "#id-b", action.Url);
    }

    [Theory]
    [InlineData("Breaking", NotificationSeverity.Warning, "FFA500")]
    [InlineData("Known Issue", NotificationSeverity.Warning, "FFA500")]
    [InlineData("Resolved", NotificationSeverity.Success, "00B050")]
    [InlineData("Change", NotificationSeverity.Info, "0078D4")]
    [InlineData("Scheduled", NotificationSeverity.Info, "0078D4")]
    public void BuildServiceAnnouncementAlert_SeverityFollowsTheType(string kind, NotificationSeverity severity, string color)
    {
        var alert = NotificationAlertBuilder.BuildServiceAnnouncementAlert(Announcement("k", kind: kind), AnnouncementsPage);

        Assert.Equal(severity, alert.Severity);
        Assert.Equal(color, alert.ThemeColor);
    }

    [Fact]
    public void BuildServiceAnnouncementAlert_ListLeadIsBulleted_LongLeadIsCut()
    {
        var list = NotificationAlertBuilder.BuildServiceAnnouncementAlert(Announcement("l", body: "* First item\n* Second item"), AnnouncementsPage);
        Assert.Equal("• First item • Second item", Assert.Single(list.Sections).Text);

        var longLead = NotificationAlertBuilder.BuildServiceAnnouncementAlert(Announcement("t", body: new string('a', 700)), AnnouncementsPage);
        var text = Assert.Single(longLead.Sections).Text;
        Assert.Equal(600, text.Length);
        Assert.EndsWith("…", text);
    }

    [Fact]
    public void BuildServiceAnnouncementAlert_WithoutAUsableLink_FallsBackToThePage()
    {
        var entry = Announcement("n");
        entry.Link = null;
        Assert.Equal(AnnouncementsPage, Assert.Single(NotificationAlertBuilder.BuildServiceAnnouncementAlert(entry, AnnouncementsPage).Actions).Url);

        entry.Link = "javascript:alert(1)";
        Assert.Equal(AnnouncementsPage, Assert.Single(NotificationAlertBuilder.BuildServiceAnnouncementAlert(entry, AnnouncementsPage).Actions).Url);

        Assert.Empty(NotificationAlertBuilder.BuildServiceAnnouncementAlert(entry, null).Actions);
    }

    [Fact]
    public void BuildServiceAnnouncementAlert_LockScreenShowsTitleTypeAndDateOnly()
    {
        var alert = NotificationAlertBuilder.BuildServiceAnnouncementAlert(
            Announcement("p", kind: "Known Issue", body: "Details that stay in the channel."), AnnouncementsPage);

        var push = PushAlertProjector.Project(alert, NotificationScope.Tenant("t1"), "entry", new DateTime(2026, 9, 8, 12, 0, 0, DateTimeKind.Utc));

        Assert.Equal("📢 Announcement p", push.Title);
        Assert.Equal("Service announcement · Known Issue · Sep 8, 2026", push.Body);
        Assert.Equal("warning", push.Severity);
        Assert.Empty(push.Facts);
        Assert.Null(push.PortalUrl); // the button leads to the docs, which a push never links
    }

    [Fact]
    public void BuildServiceAnnouncementAlert_EmailText_CarriesLeadAndLink()
    {
        var text = EmailAlertRenderer.Text(NotificationAlertBuilder.BuildServiceAnnouncementAlert(Announcement("e", body: "Lead."), AnnouncementsPage));

        Assert.Contains("Announcement e", text);
        Assert.Contains("Service announcement · Change · Sep 8, 2026", text);
        Assert.Contains("Lead.", text);
        Assert.Contains("Read the announcement: " + AnnouncementsPage + "#id-e", text);
    }

    [Theory]
    [InlineData("**Bold** text", "Bold text")]
    [InlineData("See [the docs](https://docs.autopilotmonitor.com/x) now", "See the docs now")]
    [InlineData("Run `agent.exe --verbose`", "Run agent.exe --verbose")]
    [InlineData("_emphasis_ and *more*", "emphasis and more")]
    [InlineData("snake_case_name stays", "snake_case_name stays")]
    [InlineData("  spaced   out  ", "spaced out")]
    [InlineData(null, "")]
    public void StripInlineMarkdown_Flattens(string? input, string expected)
        => Assert.Equal(expected, NotificationAlertBuilder.StripInlineMarkdown(input));

    // ── Channel model ─────────────────────────────────────────────────────

    [Fact]
    public void NotifyOnWhatsNew_RoundTripsThroughJson_AndDefaultsOff()
    {
        var json = NotificationChannel.SerializeList(new[] { Channel("c", whatsNew: true) });
        Assert.Contains("\"notifyOnWhatsNew\":true", json);
        Assert.True(NotificationChannel.ParseList(json).Single().NotifyOnWhatsNew);

        var legacyShape = "[{\"id\":\"x\",\"name\":\"x\",\"providerType\":20,\"url\":\"https://hooks.example/x\",\"enabled\":true}]";
        Assert.False(NotificationChannel.ParseList(legacyShape).Single().NotifyOnWhatsNew);
    }

    [Fact]
    public void NotifyOnServiceAnnouncements_RoundTripsThroughJson_AndDefaultsOff()
    {
        var json = NotificationChannel.SerializeList(new[] { Channel("c", whatsNew: false, announcements: true) });
        Assert.Contains("\"notifyOnServiceAnnouncements\":true", json);
        Assert.True(NotificationChannel.ParseList(json).Single().NotifyOnServiceAnnouncements);

        var legacyShape = "[{\"id\":\"x\",\"name\":\"x\",\"providerType\":20,\"url\":\"https://hooks.example/x\",\"enabled\":true}]";
        Assert.False(NotificationChannel.ParseList(legacyShape).Single().NotifyOnServiceAnnouncements);
    }
}
