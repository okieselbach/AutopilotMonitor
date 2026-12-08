using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services.EmailUpdates;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models.WhatsNew;

namespace AutopilotMonitor.Functions.Services;

/// <summary>A rendered update mail: subject, the preview line an inbox shows after it (hidden in the HTML), HTML and text part.</summary>
public sealed record EmailUpdateMail(string Subject, string Preheader, string Html, string Text);

/// <summary>
/// The two mails of the e-mail updates (plan email-updates-subscription): the confirmation of a
/// subscription and the update mail. Both end in the provider footer.
/// </summary>
public static partial class EmailTemplates
{
    /// <summary>Who provides the service, with imprint and privacy policy: the last footer line of the e-mail updates mails.</summary>
    internal static readonly string ProviderFooterHtml =
        @"<p style=""color:#6b7280; font-size:12px; line-height:1.6; margin:0;"">Autopilot Monitor is provided by glueckkanja AG, Kaiserstra&szlig;e 39, 63069 Offenbach am Main, Germany. "
        + $@"<a href=""{Constants.ProviderImprintUrl}"" target=""_blank"" style=""color:#6b7280; text-decoration:underline;"">Imprint</a> &middot; "
        + $@"<a href=""{Constants.PrivacyPolicyUrl}"" target=""_blank"" style=""color:#6b7280; text-decoration:underline;"">Privacy Policy</a></p>";

    /// <summary>The plain-text form of <see cref="ProviderFooterHtml"/>.</summary>
    internal static readonly string ProviderFooterText =
        "Autopilot Monitor is provided by glueckkanja AG, Kaiserstraße 39, 63069 Offenbach am Main, Germany.\n"
        + $"Imprint: {Constants.ProviderImprintUrl}\nPrivacy Policy: {Constants.PrivacyPolicyUrl}\n";

    // ── E-mail updates: confirmation ──────────────────────────────────────────
    //
    // Sent to the address a portal user entered, before anything else goes there (double
    // opt-in). It names no requester and carries no free text: the only variable parts are the
    // chosen topics and the link, so the form cannot be used to send someone a message.

    public const string EmailUpdatesConfirmationSubject = "Confirm your Autopilot Monitor e-mail updates";

    /// <summary>"What's new", "Service announcements" or both, as the mails and the portal name the topics.</summary>
    internal static string EmailUpdatesTopics(bool whatsNew, bool announcements) => (whatsNew, announcements) switch
    {
        (true, true) => "What's new and Service announcements",
        (true, false) => "What's new",
        _ => "Service announcements",
    };

    private static readonly (string Name, string Description) WhatsNewTopic =
        ("What's new", "new features and fixes in the portal and the agent");

    private static readonly (string Name, string Description) AnnouncementsTopic =
        ("Service announcements", "incidents, maintenance and changes that may need action, including advance notice of changes to the data processing agreement");

    /// <summary>The confirmation mail; <paramref name="confirmUrl"/> is <see cref="Constants.PortalEmailUpdatesConfirmUrl"/>.</summary>
    public static (string Html, string Text) GetEmailUpdatesConfirmation(bool whatsNew, bool announcements, string confirmUrl)
    {
        var topics = new List<(string Name, string Description)>(2);
        if (whatsNew) topics.Add(WhatsNewTopic);
        if (announcements) topics.Add(AnnouncementsTopic);

        var items = new StringBuilder();
        for (var i = 0; i < topics.Count; i++)
        {
            var margin = i < topics.Count - 1 ? @" style=""margin:0 0 6px;""" : string.Empty;
            items.Append($@"<li{margin}><strong>{WebUtility.HtmlEncode(topics[i].Name)}</strong>: {WebUtility.HtmlEncode(topics[i].Description)}</li>");
        }

        var url = WebUtility.HtmlEncode(confirmUrl);
        var html = Frame($@"
            <h2 style=""color:#111827; margin:0 0 16px; font-size:20px;"">Confirm your e-mail updates</h2>
            <p style=""color:#374151; font-size:15px; line-height:1.6; margin:0 0 12px;"">Please confirm that you want these Autopilot Monitor updates at this address:</p>
            <ul style=""color:#374151; font-size:15px; line-height:1.6; margin:0 0 24px; padding-left:20px;"">{items}</ul>
            <table cellpadding=""0"" cellspacing=""0"" style=""margin:0 auto 28px;""><tr>
              <td style=""background-color:#1e8a4c; border-radius:8px;"">
                <a href=""{url}"" target=""_blank"" style=""display:inline-block; padding:14px 32px; color:#ffffff; font-size:15px; font-weight:600; text-decoration:none;"">Confirm subscription</a>
              </td></tr></table>
            <p style=""color:#6b7280; font-size:13px; line-height:1.6; margin:0 0 8px;"">The link works once and for 48 hours.</p>
            <p style=""color:#6b7280; font-size:13px; line-height:1.6; margin:0;"">Didn't ask for this? Then ignore this e-mail. Without confirmation you won't get any updates, and the request is deleted after 48 hours.</p>",
            ProviderFooterHtml,
            $"One click to start getting {EmailUpdatesTopics(whatsNew, announcements)}.");

        var text = new StringBuilder()
            .Append("Confirm your e-mail updates\n\n")
            .Append("Please confirm that you want these Autopilot Monitor updates at this address:\n");
        foreach (var (name, description) in topics)
            text.Append("- ").Append(name).Append(": ").Append(description).Append('\n');
        text.Append("\nConfirm subscription: ").Append(confirmUrl).Append("\n\n")
            .Append("The link works once and for 48 hours.\n")
            .Append("Didn't ask for this? Then ignore this e-mail. Without confirmation you won't get any updates, and the request is deleted after 48 hours.\n\n")
            .Append("--\n")
            .Append(ProviderFooterText);

        return (html, text.ToString());
    }

    // ── E-mail updates: the update mail ───────────────────────────────────────
    //
    // One mail per subscriber and What's new run, with the run's new entries of the subscriber's
    // topics: every service announcement in a box of its own (newest first), then What's new by
    // channel. It carries the public feed only, never tenant data; the footer says why it came,
    // how to stop it and who sends it.

    /// <summary>
    /// What's new entries per channel the mail shows; the rest is counted and left to the changelog.
    /// Gmail cuts a mail past about 100 KB, and the footer with the unsubscribe link would go with it.
    /// </summary>
    internal const int EmailUpdateMaxEntriesPerChannel = 10;

    /// <summary>Characters of the title in the subject; a longer one is cut at a word.</summary>
    internal const int EmailUpdateSubjectTitleMax = 80;

    private const string LabelStyle = "color:#6b7280; font-size:11px; font-weight:600; letter-spacing:1.2px; text-transform:uppercase; margin:0 0 6px;";
    private const string AnnouncementTextStyle = "color:#374151; font-size:15px; line-height:1.6;";
    private const string LinkStyle = "color:#1e8a4c; text-decoration:underline;";
    private const string CodeStyle = "font-family:Consolas, Menlo, monospace; font-size:13px; color:#1f2937; background-color:#f3f4f6; padding:1px 4px; border-radius:4px;";
    private const string FooterStyle = "color:#6b7280; font-size:12px; line-height:1.6; margin:0 0 8px;";
    private const string FooterLinkStyle = "color:#374151; font-weight:600; text-decoration:underline;";

    /// <summary>
    /// The update mail for one subscriber. <paramref name="batch"/> holds the entries of their topics
    /// (<see cref="EmailUpdateBatch.For"/>) and at least one; <paramref name="whatsNewTopic"/> and
    /// <paramref name="announcementsTopic"/> are what they subscribed to; <paramref name="unsubscribeUrl"/>
    /// is <see cref="Constants.PortalEmailUpdatesUnsubscribeUrl"/> of their token.
    /// </summary>
    public static EmailUpdateMail GetEmailUpdate(EmailUpdateBatch batch, string address, bool whatsNewTopic, bool announcementsTopic, string unsubscribeUrl)
    {
        var notices = batch.Announcements.OrderByDescending(e => e.AddedUtc).ToList();
        var platform = NewestFirst(batch.WhatsNew, WhatsNewFeed.PlatformChannel);
        var agent = NewestFirst(batch.WhatsNew, WhatsNewFeed.AgentChannel);
        var lead = notices.FirstOrDefault() ?? platform.FirstOrDefault() ?? agent.FirstOrDefault()
            ?? throw new ArgumentException("An update mail needs at least one entry.", nameof(batch));

        var sections = new List<(string Name, string Channel, List<WhatsNewFeedEntry> Entries)>(2);
        if (platform.Count > 0) sections.Add(("Platform", WhatsNewFeed.PlatformChannel, platform));
        if (agent.Count > 0) sections.Add(("Agent", WhatsNewFeed.AgentChannel, agent));

        var html = new StringBuilder();
        var text = new StringBuilder();
        var page = DocsUrl(batch, WhatsNewFeed.AnnouncementsChannel);
        for (var i = 0; i < notices.Count; i++)
            AppendAnnouncement(html, text, notices[i], page, i < notices.Count - 1 ? 16 : sections.Count > 0 ? 28 : 0);
        foreach (var (name, channel, entries) in sections)
            AppendWhatsNew(html, text, name, entries, DocsUrl(batch, channel));
        if (sections.Count > 0)
            AppendChangelogs(html, text, batch);

        var subject = notices.Count > 0
            ? $"Service announcement: {SubjectTitle(lead)}{More(notices.Count - 1)}"
            : $"What's new: {SubjectTitle(lead)}{More(platform.Count + agent.Count - 1)}";

        var others = new List<string>(3);
        AddCount(others, notices.Count, lead, WhatsNewFeed.AnnouncementsChannel, "service announcement");
        AddCount(others, platform.Count, lead, WhatsNewFeed.PlatformChannel, "platform update");
        AddCount(others, agent.Count, lead, WhatsNewFeed.AgentChannel, "agent update");
        var sentence = FirstSentence(LeadText(lead.Body));
        if (sentence.Length == 0)
            sentence = Inline(lead.Title, InlineTarget.Plain);
        sentence = Sentence(sentence);
        var preheader = others.Count == 0 ? sentence : $"{sentence} Also: {JoinAnd(others)}.";

        var topics = EmailUpdatesTopics(whatsNewTopic, announcementsTopic);
        var footer =
            $@"<p style=""{FooterStyle}"">You get this e-mail because {WebUtility.HtmlEncode(address)} subscribed to {WebUtility.HtmlEncode(topics)} in the Autopilot Monitor portal.</p>"
            + $@"<p style=""{FooterStyle}""><a href=""{WebUtility.HtmlEncode(unsubscribeUrl)}"" target=""_blank"" style=""{FooterLinkStyle}"">Unsubscribe</a> &middot; "
            + $@"<a href=""{WebUtility.HtmlEncode(Constants.PortalEmailUpdatesManageUrl)}"" target=""_blank"" style=""{FooterLinkStyle}"">Manage subscription</a></p>"
            + ProviderFooterHtml;

        text.Append("--\n")
            .Append("You get this e-mail because ").Append(address).Append(" subscribed to ").Append(topics).Append(" in the Autopilot Monitor portal.\n")
            .Append("Unsubscribe: ").Append(unsubscribeUrl).Append('\n')
            .Append("Manage subscription: ").Append(Constants.PortalEmailUpdatesManageUrl).Append("\n\n")
            .Append(ProviderFooterText);

        return new EmailUpdateMail(subject, preheader, Frame(html.ToString(), footer, preheader), text.ToString());
    }

    private static void AppendAnnouncement(StringBuilder html, StringBuilder text, WhatsNewFeedEntry entry, string? page, int spaceBelow)
    {
        var kind = Inline(entry.Kind, InlineTarget.Plain);
        var date = entry.AddedUtc.ToString("MMM d, yyyy", CultureInfo.InvariantCulture);
        var label = kind.Length > 0 ? $"Service announcement · {kind} · {date}" : $"Service announcement · {date}";
        var link = WebLink.IsHttps(entry.Link) ? entry.Link : page;
        var blocks = Blocks(entry.Body);

        // A table, not a div: Outlook on Windows keeps the padding and the background only on a cell.
        html.Append($@"<table role=""presentation"" width=""100%"" cellpadding=""0"" cellspacing=""0"" style=""margin:0 0 {spaceBelow}px;""><tr>")
            .Append(@"<td bgcolor=""#f9fafb"" style=""background-color:#f9fafb; border:1px solid #e5e7eb; border-radius:10px; padding:20px 22px;"">")
            .Append($@"<p style=""{LabelStyle}"">{WebUtility.HtmlEncode(label)}</p>");
        text.Append(label).Append('\n');

        var title = Inline(entry.Title, InlineTarget.Html);
        if (title.Length > 0)
        {
            html.Append($@"<h2 style=""color:#111827; margin:0 0 12px; font-size:19px; line-height:1.35;"">{title}</h2>");
            text.Append(Inline(entry.Title, InlineTarget.Text)).Append('\n');
        }
        text.Append('\n');

        for (var i = 0; i < blocks.Count; i++)
            AppendBlock(html, text, blocks[i], i < blocks.Count - 1 ? 12 : link != null ? 14 : 0);

        if (link != null)
        {
            html.Append($@"<a href=""{WebUtility.HtmlEncode(link)}"" target=""_blank"" style=""color:#1e8a4c; font-size:14px; font-weight:600; text-decoration:none;"">Read the announcement &rarr;</a>");
            text.Append("Read the announcement: ").Append(link).Append("\n\n");
        }
        html.Append("</td></tr></table>");
    }

    private static void AppendBlock(StringBuilder html, StringBuilder text, Block block, int spaceBelow)
    {
        if (!block.IsList)
        {
            var paragraph = string.Join(" ", block.Lines);
            html.Append($@"<p style=""{AnnouncementTextStyle} margin:0 0 {spaceBelow}px;"">{Inline(paragraph, InlineTarget.Html)}</p>");
            text.Append(Inline(paragraph, InlineTarget.Text)).Append("\n\n");
            return;
        }

        html.Append($@"<ul style=""{AnnouncementTextStyle} margin:0 0 {spaceBelow}px; padding-left:20px;"">");
        for (var i = 0; i < block.Lines.Count; i++)
        {
            html.Append(i < block.Lines.Count - 1 ? @"<li style=""margin:0 0 6px;"">" : "<li>")
                .Append(Inline(block.Lines[i], InlineTarget.Html)).Append("</li>");
            text.Append("- ").Append(Inline(block.Lines[i], InlineTarget.Text)).Append('\n');
        }
        html.Append("</ul>");
        text.Append('\n');
    }

    private static void AppendWhatsNew(StringBuilder html, StringBuilder text, string name, List<WhatsNewFeedEntry> entries, string? changelog)
    {
        var shown = Math.Min(entries.Count, EmailUpdateMaxEntriesPerChannel);
        var more = entries.Count - shown;
        html.Append($@"<p style=""{LabelStyle}"">What&#39;s new &middot; {name}</p>");
        text.Append("What's new · ").Append(name).Append("\n\n");

        for (var i = 0; i < shown; i++)
        {
            var entry = entries[i];
            var title = Inline(entry.Title, InlineTarget.Html);
            if (title.Length > 0)
            {
                html.Append($@"<p style=""color:#111827; font-size:15px; font-weight:600; line-height:1.4; margin:0 0 4px;"">{title}</p>");
                text.Append(Inline(entry.Title, InlineTarget.Text)).Append('\n');
            }
            // Agent bullets end without a period in the changelog; in a mail they read as sentences.
            var body = Sentence(entry.Body.Trim());
            var spaceBelow = i < shown - 1 || more > 0 ? 18 : 26;
            html.Append($@"<p style=""color:#374151; font-size:14px; line-height:1.6; margin:0 0 {spaceBelow}px;"">{Inline(body, InlineTarget.Html)}</p>");
            text.Append(Inline(body, InlineTarget.Text)).Append("\n\n");
        }

        if (more == 0)
            return;
        html.Append(@"<p style=""color:#374151; font-size:14px; line-height:1.6; margin:0 0 26px;"">")
            .Append(changelog == null
                ? $"And {more} more in the full changelog."
                : $@"And {more} more in the <a href=""{WebUtility.HtmlEncode(changelog)}"" target=""_blank"" style=""{LinkStyle}"">full changelog</a>.")
            .Append("</p>");
        text.Append($"And {more} more in the full changelog").Append(changelog == null ? "." : $": {changelog}").Append("\n\n");
    }

    private static void AppendChangelogs(StringBuilder html, StringBuilder text, EmailUpdateBatch batch)
    {
        var links = new[] { ("Platform", DocsUrl(batch, WhatsNewFeed.PlatformChannel)), ("Agent", DocsUrl(batch, WhatsNewFeed.AgentChannel)) }
            .Where(l => l.Item2 != null)
            .Select(l => (Name: l.Item1, Url: l.Item2!))
            .ToList();
        if (links.Count == 0)
            return;

        html.Append(@"<p style=""color:#6b7280; font-size:13px; line-height:1.6; margin:0;"">Full changelogs: ")
            .AppendJoin(" &middot; ", links.Select(l => $@"<a href=""{WebUtility.HtmlEncode(l.Url)}"" target=""_blank"" style=""{LinkStyle}"">{l.Name}</a>"))
            .Append("</p>");
        text.Append("Full changelogs:\n");
        foreach (var (name, url) in links)
            text.Append(name).Append(": ").Append(url).Append('\n');
        text.Append('\n');
    }

    private static List<WhatsNewFeedEntry> NewestFirst(IEnumerable<WhatsNewFeedEntry> entries, string channel)
        => entries.Where(e => e.Channel == channel).OrderByDescending(e => e.AddedUtc).ToList();

    /// <summary>The feed's docs page of a channel, when it is an https URL; anything else is no link.</summary>
    private static string? DocsUrl(EmailUpdateBatch batch, string channel)
        => batch.DocsUrls.TryGetValue(channel, out var url) && WebLink.IsHttps(url) ? url : null;

    private static string More(int count) => count > 0 ? $", and {count} more" : string.Empty;

    /// <summary>"3 platform updates" beside the lead entry, or "2 more platform updates" for the channel the lead entry is from.</summary>
    private static void AddCount(List<string> parts, int count, WhatsNewFeedEntry lead, string channel, string noun)
    {
        var leads = lead.Channel == channel;
        var n = leads ? count - 1 : count;
        if (n > 0)
            parts.Add($"{n} {(leads ? "more " : string.Empty)}{noun}{(n == 1 ? string.Empty : "s")}");
    }

    private static string JoinAnd(List<string> parts)
        => parts.Count == 1 ? parts[0] : string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1];

    /// <summary>The entry's title, or for an entry without one (agent bullets) its first sentence, as plain text.</summary>
    private static string SubjectTitle(WhatsNewFeedEntry entry)
    {
        var title = Inline(entry.Title, InlineTarget.Plain);
        if (title.Length == 0)
            title = FirstSentence(LeadText(entry.Body)).TrimEnd('.');
        if (title.Length <= EmailUpdateSubjectTitleMax)
            return title;
        var cut = title.LastIndexOf(' ', EmailUpdateSubjectTitleMax - 1);
        return (cut > EmailUpdateSubjectTitleMax / 2 ? title[..cut] : title[..(EmailUpdateSubjectTitleMax - 1)]).TrimEnd(' ', ',', ';', ':', '.') + "…";
    }

    /// <summary>The first paragraph (or list) of a body as plain text.</summary>
    private static string LeadText(string body)
        => Blocks(body) is { Count: > 0 } blocks ? Inline(string.Join(" ", blocks[0].Lines), InlineTarget.Plain) : string.Empty;

    /// <summary>A sentence ends at . ! or ? before a capital letter or the end; "e.g. the" goes on.</summary>
    private static readonly Regex SentenceEnd = new(@"[.!?](?=\s+\p{Lu}|\s*$)", RegexOptions.Compiled);

    private static string FirstSentence(string plain)
        => SentenceEnd.Match(plain) is { Success: true } end ? plain[..(end.Index + 1)] : plain;

    /// <summary>The text with a closing period unless it ends in . ! or ? already.</summary>
    private static string Sentence(string text)
        => text.Length == 0 || text[^1] is '.' or '!' or '?' ? text : text + ".";

    // ── Announcement bodies and the feed's inline markdown ────────────────────

    /// <summary>A paragraph (its lines) or a list (its items) of an announcement body.</summary>
    private sealed record Block(bool IsList, List<string> Lines);

    private static readonly Regex ListItemLine = new(@"^\s*\* (.*)$", RegexOptions.Compiled);

    /// <summary>
    /// A body as the feed carries it: paragraphs apart by a blank line, list items on lines of their
    /// own ("* item"). A paragraph that mixes lines of text and items splits where they change.
    /// </summary>
    private static List<Block> Blocks(string body)
    {
        var blocks = new List<Block>();
        foreach (var paragraph in body.Replace("\r\n", "\n").Split("\n\n"))
        {
            Block? current = null;
            foreach (var line in paragraph.Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                var item = ListItemLine.Match(line);
                if (current == null || current.IsList != item.Success)
                    blocks.Add(current = new Block(item.Success, new List<string>()));
                current.Lines.Add(item.Success ? item.Groups[1].Value : line.Trim());
            }
        }
        return blocks;
    }

    private enum InlineTarget { Html, Text, Plain }

    /// <summary>
    /// The feed's inline markdown as the portal's What's new panel reads it (formatInlineMarkdown with
    /// links and emphasis): **bold**, `code`, [label](url) and *emphasis*; everything else is text.
    /// </summary>
    private static readonly Regex InlineToken = new(@"\*\*[^*]+\*\*|`[^`]+`|\[[^\]]+\]\([^)\s]+\)|(?<!\*)\*[^*\s][^*]*\*(?!\*)", RegexOptions.Compiled);

    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    /// <summary>
    /// Inline markdown as HTML (encoded; only https links become anchors), as text (a link keeps its URL
    /// in parentheses) or as plain text (labels only). Whitespace runs collapse to one space.
    /// </summary>
    private static string Inline(string? markdown, InlineTarget target)
    {
        var source = Whitespace.Replace(markdown ?? string.Empty, " ").Trim();
        var output = new StringBuilder(source.Length + 32);
        var position = 0;
        foreach (Match token in InlineToken.Matches(source))
        {
            output.Append(Literal(source[position..token.Index], target)).Append(Token(token.Value, target));
            position = token.Index + token.Length;
        }
        return output.Append(Literal(source[position..], target)).ToString();
    }

    private static string Literal(string text, InlineTarget target)
        => target == InlineTarget.Html ? WebUtility.HtmlEncode(text) : text;

    private static string Token(string token, InlineTarget target)
    {
        if (token[0] == '[')
        {
            var split = token.IndexOf("](", StringComparison.Ordinal);
            var label = token[1..split];
            var url = token[(split + 2)..^1];
            if (!WebLink.IsHttps(url))
                return Literal(label, target);
            return target switch
            {
                InlineTarget.Html => $@"<a href=""{WebUtility.HtmlEncode(url)}"" target=""_blank"" style=""{LinkStyle}"">{WebUtility.HtmlEncode(label)}</a>",
                InlineTarget.Text => $"{label} ({url})",
                _ => label,
            };
        }

        var (inner, open, close) = token[0] == '`'
            ? (token[1..^1], $@"<code style=""{CodeStyle}"">", "</code>")
            : token.StartsWith("**", StringComparison.Ordinal)
                ? (token[2..^2], "<strong>", "</strong>")
                : (token[1..^1], "<em>", "</em>");
        return target == InlineTarget.Html ? open + WebUtility.HtmlEncode(inner) + close : inner;
    }
}
