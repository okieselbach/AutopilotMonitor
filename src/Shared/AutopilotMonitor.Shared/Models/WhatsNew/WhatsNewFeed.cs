using System;
using System.Collections.Generic;
using System.Text.Json;

namespace AutopilotMonitor.Shared.Models.WhatsNew
{
    /// <summary>
    /// The portal's <c>/whats-new.json</c> as the backend reads it — the same payload the What's new
    /// panel renders (generated at web-deploy time from the docs changelogs by
    /// <c>scripts/whats-new/build-whats-new.js</c>). Entries carry a content-hash id and the docs
    /// commit date; the backend only needs ids (to diff against the last run) plus the display
    /// fields for the digest message. The payload also carries the newest service announcements
    /// (<see cref="AnnouncementsChannel"/>), which the panel does not show.
    /// </summary>
    public sealed class WhatsNewFeed
    {
        public const string PlatformChannel = "platform";
        public const string AgentChannel = "agent";

        /// <summary>
        /// The newest blocks of the docs' Service Announcements page. Optional: a payload generated
        /// before the channel existed is still whole, so backend and web deploy in either order.
        /// </summary>
        public const string AnnouncementsChannel = "announcements";

        /// <summary>The changelog channels: every payload carries both, and they form the What's new digest.</summary>
        public static readonly string[] Channels = { PlatformChannel, AgentChannel };

        public string? GeneratedUtc { get; set; }
        public string? DocsCommit { get; set; }
        public IReadOnlyList<WhatsNewFeedEntry> Entries { get; set; } = Array.Empty<WhatsNewFeedEntry>();

        /// <summary>
        /// The channels this payload carries, entries or not: the changelog channels plus
        /// <see cref="AnnouncementsChannel"/> when present.
        /// </summary>
        public IReadOnlyCollection<string> PresentChannels { get; set; } = Channels;

        /// <summary>Channel → docs URL of the full changelog ("View all updates" target) or of the announcements page.</summary>
        public IReadOnlyDictionary<string, string> DocsUrls { get; set; } =
            new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>
        /// Parses the payload. Returns null for anything off-shape (wrong schema version, missing
        /// changelog channel, malformed channel or entry) — the caller then skips the run rather than
        /// diffing against a half-read list, which would look like "everything was removed" or
        /// "everything is new". A missing <see cref="AnnouncementsChannel"/> is not off-shape.
        /// </summary>
        public static WhatsNewFeed? Parse(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return null;

            try
            {
                using var doc = JsonDocument.Parse(json!);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return null;
                if (!root.TryGetProperty("schemaVersion", out var schema) || schema.ValueKind != JsonValueKind.Number || schema.GetInt32() != 1)
                    return null;
                if (!root.TryGetProperty("channels", out var channels) || channels.ValueKind != JsonValueKind.Object)
                    return null;

                var entries = new List<WhatsNewFeedEntry>();
                var docsUrls = new Dictionary<string, string>(StringComparer.Ordinal);
                var present = new List<string>(Channels.Length + 1);

                foreach (var channelName in new[] { PlatformChannel, AgentChannel, AnnouncementsChannel })
                {
                    if (!channels.TryGetProperty(channelName, out var channel))
                    {
                        if (channelName == AnnouncementsChannel)
                            continue;
                        return null;
                    }
                    if (channel.ValueKind != JsonValueKind.Object)
                        return null;
                    if (!channel.TryGetProperty("entries", out var list) || list.ValueKind != JsonValueKind.Array)
                        return null;
                    present.Add(channelName);

                    if (channel.TryGetProperty("docsUrl", out var docsUrl) && docsUrl.ValueKind == JsonValueKind.String)
                        docsUrls[channelName] = docsUrl.GetString()!;

                    foreach (var item in list.EnumerateArray())
                    {
                        var entry = ParseEntry(channelName, item);
                        if (entry == null)
                            return null;
                        entries.Add(entry);
                    }
                }

                return new WhatsNewFeed
                {
                    GeneratedUtc = GetString(root, "generatedUtc"),
                    DocsCommit = GetString(root, "docsCommit"),
                    Entries = entries,
                    PresentChannels = present,
                    DocsUrls = docsUrls,
                };
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static WhatsNewFeedEntry? ParseEntry(string channel, JsonElement item)
        {
            if (item.ValueKind != JsonValueKind.Object)
                return null;

            var id = GetString(item, "id");
            var addedUtc = GetString(item, "addedUtc");
            var body = GetString(item, "body");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(addedUtc) || body == null)
                return null;
            if (!DateTime.TryParse(addedUtc, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var added))
                return null;

            return new WhatsNewFeedEntry
            {
                Channel = channel,
                Id = id!,
                AddedUtc = added,
                Period = GetString(item, "period") ?? string.Empty,
                Kind = GetString(item, "kind"),
                Title = GetString(item, "title"),
                Body = body,
                Link = GetString(item, "link"),
            };
        }

        private static string? GetString(JsonElement element, string name)
            => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
    }

    /// <summary>One changelog bullet or service announcement as published in <c>/whats-new.json</c>.</summary>
    public sealed class WhatsNewFeedEntry
    {
        /// <summary>
        /// <see cref="WhatsNewFeed.PlatformChannel"/>, <see cref="WhatsNewFeed.AgentChannel"/> or
        /// <see cref="WhatsNewFeed.AnnouncementsChannel"/>.
        /// </summary>
        public string Channel { get; set; } = default!;

        /// <summary>
        /// Content-hash id: of the bullet text for changelog entries, of date and title for an
        /// announcement (so a corrected sentence or an addendum never makes it look new).
        /// </summary>
        public string Id { get; set; } = default!;

        /// <summary>When the bullet was committed to the docs repo; for an announcement, the date in its heading.</summary>
        public DateTime AddedUtc { get; set; }

        /// <summary>The changelog period heading, e.g. "September 2026"; empty for an announcement.</summary>
        public string Period { get; set; } = string.Empty;

        /// <summary>Announcement type from its heading ("Change", "Breaking", "Known Issue", …); null for changelog bullets.</summary>
        public string? Kind { get; set; }

        /// <summary>Bold lead of platform bullets, or the announcement's title; agent bullets have none.</summary>
        public string? Title { get; set; }

        /// <summary>
        /// Inline markdown (**bold**, `code`, [label](url)). An announcement keeps its paragraphs
        /// apart with a blank line and its list items on lines of their own ("* item").
        /// </summary>
        public string Body { get; set; } = string.Empty;

        /// <summary>First docs link of the bullet, if any; for an announcement, its anchor on the Service Announcements page.</summary>
        public string? Link { get; set; }

        /// <summary>Channel-qualified key used for the "already announced" set — ids are per-channel hashes.</summary>
        public string Key => $"{Channel}:{Id}";
    }
}
