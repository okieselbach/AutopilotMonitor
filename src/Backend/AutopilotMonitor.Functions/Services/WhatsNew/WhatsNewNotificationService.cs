using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services.EmailUpdates;
using AutopilotMonitor.Functions.Services.Notifications;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models.Notifications;
using AutopilotMonitor.Shared.Models.WhatsNew;
using Microsoft.ApplicationInsights;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services.WhatsNew
{
    /// <summary>
    /// Announces newly published What's new entries to every tenant channel that opted in
    /// (<see cref="NotificationChannel.NotifyOnWhatsNew"/>), and new service announcements to
    /// every tenant channel with <see cref="NotificationChannel.NotifyOnServiceAnnouncements"/>.
    /// <para>
    /// "New" means: present in the live <c>/whats-new.json</c> but absent from the platform-wide
    /// watermark (<see cref="WhatsNewNotificationState.KnownEntryKeys"/>) — i.e. the entry became
    /// visible in the portal since the last run. Diffing on ids rather than dates matters because
    /// the payload is regenerated only on web deploys: a bullet's docs commit date can be days
    /// older than the moment it actually appears. All new entries of a run go out as ONE digest
    /// per channel, so a release that adds five bullets is one message, not five.
    /// </para>
    /// <para>
    /// Ordering is claim-then-send: the watermark is advanced with an ETag compare-and-swap
    /// BEFORE any channel is contacted. A lost race means another run owns this batch and this
    /// one exits without sending; a crash after the claim loses the batch rather than
    /// double-announcing it (at-most-once, like every other channel notification here).
    /// The very first run — no state row, or an empty known set — only baselines and never
    /// announces: a fresh deployment must not blast the entire changelog at every tenant. The
    /// same holds per channel: entries of a channel the last payload did not carry
    /// (<see cref="WhatsNewNotificationState.KnownChannels"/>) are recorded, not announced.
    /// </para>
    /// <para>
    /// The digest covers the changelog channels (<see cref="WhatsNewFeed.Channels"/>). Entries of
    /// <see cref="WhatsNewFeed.AnnouncementsChannel"/> never appear in it: each one is a message of
    /// its own, oldest first, and only while its date lies within
    /// <see cref="ServiceAnnouncementMaxAge"/>. An older one is claimed without a message: it
    /// slid back into the feed's window (a newer one was deleted), or every id changed at once.
    /// </para>
    /// <para>
    /// After the channels, the same batch goes by e-mail to the confirmed subscribers of the e-mail
    /// updates (<see cref="EmailUpdatesService.SendUpdatesAsync"/>), one mail per person with the
    /// entries of their topics; claimed before like the channel messages.
    /// </para>
    /// </summary>
    public class WhatsNewNotificationService
    {
        /// <summary>Portal deep link that opens the panel on load (WhatsNewPanelHost reads <c>?whats-new=</c>).</summary>
        internal static string PortalWhatsNewUrl(string channel)
            => $"{Constants.PortalBaseUrl}/dashboard?whats-new={Uri.EscapeDataString(channel)}";

        /// <summary>
        /// How old a new service announcement may be and still be sent. An announcement reaches the
        /// feed with the next web deploy, within hours of its docs commit; the longest gap between
        /// web deploys from 2026-10 to 2026-12 was six days, so 30 days leaves room for a holiday.
        /// </summary>
        internal static readonly TimeSpan ServiceAnnouncementMaxAge = TimeSpan.FromDays(30);

        private readonly IWhatsNewFeedClient _feedClient;
        private readonly IWhatsNewNotificationStateRepository _stateRepo;
        private readonly IConfigRepository _configRepo;
        private readonly NotificationChannelDispatcher _channelDispatcher;
        private readonly EmailUpdatesService _emailUpdates;
        private readonly TelemetryClient _telemetryClient;
        private readonly ILogger<WhatsNewNotificationService> _logger;
        private readonly Func<DateTime> _nowProvider;

        public WhatsNewNotificationService(
            IWhatsNewFeedClient feedClient,
            IWhatsNewNotificationStateRepository stateRepo,
            IConfigRepository configRepo,
            NotificationChannelDispatcher channelDispatcher,
            EmailUpdatesService emailUpdates,
            TelemetryClient telemetryClient,
            ILogger<WhatsNewNotificationService> logger,
            Func<DateTime>? nowProvider = null)
        {
            _feedClient = feedClient;
            _stateRepo = stateRepo;
            _configRepo = configRepo;
            _channelDispatcher = channelDispatcher;
            _emailUpdates = emailUpdates;
            _telemetryClient = telemetryClient;
            _logger = logger;
            _nowProvider = nowProvider ?? (() => DateTime.UtcNow);
        }

        public sealed class RunResult
        {
            public bool FeedUnavailable { get; init; }
            public bool Baselined { get; init; }
            public bool LostRace { get; init; }
            /// <summary>New changelog entries, i.e. the size of the digest.</summary>
            public int NewEntries { get; init; }
            /// <summary>Tenants the digest reached.</summary>
            public int TenantsNotified { get; init; }
            /// <summary>Channels the digest reached.</summary>
            public int ChannelsNotified { get; init; }
            /// <summary>New service announcements within the age limit, one message each.</summary>
            public int Announcements { get; init; }
            /// <summary>New service announcements claimed without a message because they are older than <see cref="ServiceAnnouncementMaxAge"/>.</summary>
            public int StaleAnnouncements { get; init; }
            /// <summary>The update mails of the batch; null when nothing was sent or the subscriptions could not be read.</summary>
            public EmailUpdatesSendResult? EmailUpdates { get; init; }
        }

        /// <summary>Timer entry point. Never throws for expected conditions (feed down, nothing new, lost race).</summary>
        public async Task<RunResult> RunAsync(CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();

            var feed = await _feedClient.GetAsync(ct);
            if (feed == null)
            {
                _logger.LogWarning("What's new notifier: feed unavailable — skipping run");
                return new RunResult { FeedUnavailable = true };
            }

            var (state, etag) = await _stateRepo.GetWithETagAsync();
            var now = _nowProvider();
            var currentKeys = new HashSet<string>(feed.Entries.Select(e => e.Key), StringComparer.Ordinal);
            var currentChannels = new HashSet<string>(feed.PresentChannels, StringComparer.Ordinal);

            var next = new WhatsNewNotificationState
            {
                KnownEntryKeys = currentKeys,
                KnownChannels = currentChannels,
                LastDocsCommit = feed.DocsCommit,
                LastRunUtc = now,
                LastNotifiedUtc = state?.LastNotifiedUtc,
                LastNotifiedEntryCount = state?.LastNotifiedEntryCount ?? 0,
            };

            // First run (or a wiped/malformed watermark): record what is live, announce nothing.
            if (state == null || state.KnownEntryKeys.Count == 0)
            {
                var stored = await _stateRepo.TryUpsertAsync(next, etag);
                _logger.LogInformation("What's new notifier: baselined {Count} entries (docs @ {Commit}), stored={Stored}",
                    currentKeys.Count, feed.DocsCommit ?? "unknown", stored);
                return new RunResult { Baselined = true };
            }

            var recordOnly = currentChannels.Where(c => !state.KnownChannels.Contains(c)).OrderBy(c => c, StringComparer.Ordinal).ToList();
            if (recordOnly.Count > 0)
                _logger.LogInformation("What's new notifier: recording the entries of new channel(s) {Channels} without announcing them",
                    string.Join(", ", recordOnly));

            var newEntries = feed.Entries
                .Where(e => state.KnownChannels.Contains(e.Channel) && !state.KnownEntryKeys.Contains(e.Key))
                .ToList();
            if (newEntries.Count == 0)
            {
                // Only touch storage when the payload actually changed (entries rolled out of the
                // window, a channel appeared or went away).
                if (!currentKeys.SetEquals(state.KnownEntryKeys) || !currentChannels.SetEquals(state.KnownChannels))
                    await _stateRepo.TryUpsertAsync(next, etag);
                _logger.LogDebug("What's new notifier: nothing new ({Count} entries live)", currentKeys.Count);
                return new RunResult();
            }

            var digestEntries = newEntries.Where(e => WhatsNewFeed.Channels.Contains(e.Channel)).ToList();
            var cutoff = now - ServiceAnnouncementMaxAge;
            var newAnnouncements = newEntries.Where(e => e.Channel == WhatsNewFeed.AnnouncementsChannel).ToList();
            var announcements = newAnnouncements.Where(e => e.AddedUtc >= cutoff).OrderBy(e => e.AddedUtc).ToList();
            var stale = newAnnouncements.Where(e => e.AddedUtc < cutoff).ToList();

            if (digestEntries.Count + announcements.Count > 0)
            {
                next.LastNotifiedUtc = now;
                next.LastNotifiedEntryCount = digestEntries.Count + announcements.Count;
            }

            if (!await _stateRepo.TryUpsertAsync(next, etag))
            {
                _logger.LogInformation("What's new notifier: watermark changed underneath this run — another run owns the batch");
                return new RunResult { LostRace = true, NewEntries = digestEntries.Count, Announcements = announcements.Count };
            }

            if (stale.Count > 0)
            {
                _logger.LogWarning(
                    "What's new notifier: not sending {Count} service announcement(s) dated before {Cutoff:yyyy-MM-dd}: {Titles}. An older entry slid back into the feed window, or its id changed",
                    stale.Count, cutoff, string.Join("; ", stale.Select(e => e.Title)));
            }

            if (digestEntries.Count + announcements.Count == 0)
                return new RunResult { StaleAnnouncements = stale.Count };

            var digest = digestEntries.Count > 0 ? new Delivery(BuildDigest(feed, digestEntries), c => c.NotifyOnWhatsNew) : null;
            feed.DocsUrls.TryGetValue(WhatsNewFeed.AnnouncementsChannel, out var announcementsPage);
            var announcementDeliveries = announcements
                .Select(e => new Delivery(NotificationAlertBuilder.BuildServiceAnnouncementAlert(e, announcementsPage), c => c.NotifyOnServiceAnnouncements))
                .ToList();

            var deliveries = new List<Delivery>(announcementDeliveries.Count + 1);
            if (digest != null)
                deliveries.Add(digest);
            deliveries.AddRange(announcementDeliveries);
            await DispatchAsync(deliveries, ct);

            if (digest != null)
            {
                _logger.LogInformation(
                    "What's new notifier: announced {New} new entries to {Channels} channels across {Tenants} tenants in {ElapsedMs}ms",
                    digestEntries.Count, digest.Channels, digest.Tenants, sw.ElapsedMilliseconds);

                _telemetryClient.TrackEvent("WhatsNewNotificationSent", new Dictionary<string, string>
                {
                    { "NewEntries", digestEntries.Count.ToString() },
                    { "PlatformEntries", digestEntries.Count(e => e.Channel == WhatsNewFeed.PlatformChannel).ToString() },
                    { "AgentEntries", digestEntries.Count(e => e.Channel == WhatsNewFeed.AgentChannel).ToString() },
                    { "Tenants", digest.Tenants.ToString() },
                    { "Channels", digest.Channels.ToString() },
                    { "DocsCommit", feed.DocsCommit ?? "unknown" },
                });
            }

            for (var i = 0; i < announcements.Count; i++)
            {
                var entry = announcements[i];
                var delivery = announcementDeliveries[i];
                _logger.LogInformation(
                    "What's new notifier: sent service announcement \"{Title}\" to {Channels} channels across {Tenants} tenants",
                    entry.Title, delivery.Channels, delivery.Tenants);

                _telemetryClient.TrackEvent("ServiceAnnouncementNotificationSent", new Dictionary<string, string>
                {
                    { "EntryId", entry.Id },
                    { "Kind", entry.Kind ?? string.Empty },
                    { "Title", entry.Title ?? string.Empty },
                    { "Tenants", delivery.Tenants.ToString() },
                    { "Channels", delivery.Channels.ToString() },
                    { "DocsCommit", feed.DocsCommit ?? "unknown" },
                });
            }

            var emailUpdates = await SendEmailUpdatesAsync(feed, digestEntries, announcements, ct);

            return new RunResult
            {
                NewEntries = digestEntries.Count,
                TenantsNotified = digest?.Tenants ?? 0,
                ChannelsNotified = digest?.Channels ?? 0,
                Announcements = announcements.Count,
                StaleAnnouncements = stale.Count,
                EmailUpdates = emailUpdates,
            };
        }

        /// <summary>
        /// The batch by e-mail to the confirmed subscribers, after the channels. A failure here loses this
        /// run's mails (the batch is claimed) and never touches what the channels already got.
        /// </summary>
        private async Task<EmailUpdatesSendResult?> SendEmailUpdatesAsync(WhatsNewFeed feed, List<WhatsNewFeedEntry> digestEntries,
            List<WhatsNewFeedEntry> announcements, CancellationToken ct)
        {
            EmailUpdatesSendResult result;
            try
            {
                result = await _emailUpdates.SendUpdatesAsync(new EmailUpdateBatch(digestEntries, announcements, feed.DocsUrls), ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "What's new notifier: reading the e-mail update subscriptions failed; this batch's update mails are lost");
                return null;
            }

            _logger.LogInformation(
                "What's new notifier: update mails to {Recipients} subscribers: {Accepted} accepted, {Removed} subscriptions ended (address refused), {Failed} failed",
                result.Recipients, result.Accepted, result.Removed, result.Failed);

            _telemetryClient.TrackEvent("EmailUpdatesSent", new Dictionary<string, string>
            {
                { "Recipients", result.Recipients.ToString() },
                { "Accepted", result.Accepted.ToString() },
                { "Removed", result.Removed.ToString() },
                { "Failed", result.Failed.ToString() },
                { "WhatsNewEntries", digestEntries.Count.ToString() },
                { "Announcements", announcements.Count.ToString() },
                { "DocsCommit", feed.DocsCommit ?? "unknown" },
            });
            return result;
        }

        private static NotificationAlert BuildDigest(WhatsNewFeed feed, List<WhatsNewFeedEntry> entries)
        {
            var platformCount = entries.Count(e => e.Channel == WhatsNewFeed.PlatformChannel);
            var primaryChannel = entries.Count - platformCount > platformCount
                ? WhatsNewFeed.AgentChannel
                : WhatsNewFeed.PlatformChannel;
            return NotificationAlertBuilder.BuildWhatsNewAlert(entries, feed.DocsUrls, PortalWhatsNewUrl(primaryChannel));
        }

        /// <summary>One message, the channel switch that subscribes to it, and how far it got.</summary>
        private sealed class Delivery
        {
            public Delivery(NotificationAlert alert, Func<NotificationChannel, bool> subscribes)
            {
                Alert = alert;
                Subscribes = subscribes;
            }

            public NotificationAlert Alert { get; }
            public Func<NotificationChannel, bool> Subscribes { get; }
            public int Tenants { get; set; }
            public int Channels { get; set; }
        }

        /// <summary>
        /// Reads the tenant configurations once and hands each delivery, in order, to the enabled
        /// channels that subscribe to it. A failed send is logged and never stops the others.
        /// </summary>
        private async Task DispatchAsync(IReadOnlyList<Delivery> deliveries, CancellationToken ct)
        {
            var configs = await _configRepo.GetAllTenantConfigurationsAsync();

            foreach (var config in configs)
            {
                if (ct.IsCancellationRequested) break;
                if (config.IsCurrentlyDisabled()) continue;

                var channels = config.GetNotificationChannels().Where(c => c.Enabled && c.HasDestination()).ToList();
                foreach (var delivery in deliveries)
                {
                    var targets = channels.Where(delivery.Subscribes).ToList();
                    if (targets.Count == 0) continue;

                    try
                    {
                        await _channelDispatcher.SendToChannelsAsync(targets, delivery.Alert, Notifications.NotificationScope.Tenant(config.TenantId));
                        delivery.Tenants++;
                        delivery.Channels += targets.Count;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "What's new notifier: {EventType} dispatch failed for tenant {TenantId}", delivery.Alert.EventType, config.TenantId);
                    }
                }
            }
        }
    }
}
