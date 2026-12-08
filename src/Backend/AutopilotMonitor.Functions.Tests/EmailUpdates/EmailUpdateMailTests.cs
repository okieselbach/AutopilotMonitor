using System.Net;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.EmailUpdates;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models.WhatsNew;

namespace AutopilotMonitor.Functions.Tests.EmailUpdates;

/// <summary>
/// The update mail (plan email-updates-subscription, S5): subject and preview line by the approved rule,
/// announcements first and newest first, What's new by channel, the feed's inline markdown as the portal
/// panel reads it (encoded, https links only), the cap per channel, and the footer with address, topics,
/// unsubscribe and manage links and the provider.
/// </summary>
public class EmailUpdateMailTests
{
    private const string Address = "anna@contoso.invalid";
    private static readonly string Page = Constants.DocsBaseUrl + "/troubleshooting-and-support/service-announcements";
    private static readonly string PlatformLog = Constants.DocsBaseUrl + "/changelog/platform-changelog";
    private static readonly string AgentLog = Constants.DocsBaseUrl + "/changelog/agent-changelog";
    private static readonly string UnsubscribeUrl = Constants.PortalEmailUpdatesUnsubscribeUrl("Tok-Tok-Tok-Tok-Tok_22");

    private static readonly IReadOnlyDictionary<string, string> Docs = new Dictionary<string, string>
    {
        [WhatsNewFeed.PlatformChannel] = PlatformLog,
        [WhatsNewFeed.AgentChannel] = AgentLog,
        [WhatsNewFeed.AnnouncementsChannel] = Page,
    };

    private static WhatsNewFeedEntry Platform(string id, string title, string body = "Body.", int day = 7) => new()
    {
        Channel = WhatsNewFeed.PlatformChannel, Id = id, AddedUtc = new DateTime(2026, 12, day, 9, 0, 0, DateTimeKind.Utc),
        Period = "December 2026", Title = title, Body = body,
    };

    private static WhatsNewFeedEntry Agent(string id, string body, int day = 7) => new()
    {
        Channel = WhatsNewFeed.AgentChannel, Id = id, AddedUtc = new DateTime(2026, 12, day, 9, 0, 0, DateTimeKind.Utc),
        Period = "December 2026", Title = null, Body = body,
    };

    private static WhatsNewFeedEntry Announcement(string id, string title, string body = "Lead.", string? kind = "Change",
        int month = 11, int day = 30, string? link = "anchor") => new()
    {
        Channel = WhatsNewFeed.AnnouncementsChannel, Id = id, AddedUtc = new DateTime(2026, month, day, 0, 0, 0, DateTimeKind.Utc),
        Period = string.Empty, Kind = kind, Title = title, Body = body, Link = link == "anchor" ? $"{Page}#id-{id}" : link,
    };

    private static EmailUpdateMail Render(IEnumerable<WhatsNewFeedEntry>? whatsNew = null, IEnumerable<WhatsNewFeedEntry>? announcements = null,
        bool whatsNewTopic = true, bool announcementsTopic = true, IReadOnlyDictionary<string, string>? docs = null, string address = Address)
        => EmailTemplates.GetEmailUpdate(
            new EmailUpdateBatch((whatsNew ?? Array.Empty<WhatsNewFeedEntry>()).ToList(), (announcements ?? Array.Empty<WhatsNewFeedEntry>()).ToList(), docs ?? Docs),
            address, whatsNewTopic, announcementsTopic, UnsubscribeUrl);

    /// <summary>What a reader sees in the HTML part: the visible text with link targets in parentheses.</summary>
    private static string Visible(EmailUpdateMail mail) => HtmlToText.Convert(mail.Html.Replace(Hidden(mail), string.Empty));

    private static string Hidden(EmailUpdateMail mail)
        => $@"<div style=""display:none; max-height:0; overflow:hidden; mso-hide:all;"">{WebUtility.HtmlEncode(mail.Preheader)}</div>";

    // ── Subject and preview line ──────────────────────────────────────────

    [Fact]
    public void The_mock_mail_gets_the_approved_subject_and_preview_line()
    {
        var mail = Render(
            new[]
            {
                Platform("p1", "Delegated access is for your own accounts", day: 7),
                Platform("p2", "Microsoft 365 Copilot", day: 6),
                Platform("p3", "Confirm before an AI assistant connects", day: 5),
                Agent("a1", "When it removes itself at the end of enrollment, the agent keeps its protected folder until Windows confirms that its startup task is gone"),
            },
            new[]
            {
                Announcement("5ba9e486", "Backups Kept 90 Days, Community Rules Only When Submitted",
                    "Backups of platform configuration are now deleted after 90 days. Your custom rules reach the community rule pool only when a Tenant Admin submits them.\n\nThere is nothing to do on your side."),
            });

        Assert.Equal("Service announcement: Backups Kept 90 Days, Community Rules Only When Submitted", mail.Subject);
        Assert.Equal("Backups of platform configuration are now deleted after 90 days. Also: 3 platform updates and 1 agent update.", mail.Preheader);
        Assert.Contains(Hidden(mail), mail.Html);
    }

    [Fact]
    public void The_subject_names_the_newest_announcement_and_counts_the_others()
    {
        var mail = Render(
            new[] { Platform("p1", "Platform news") },
            new[] { Announcement("old", "Older one", day: 2), Announcement("new", "Newest one", day: 29), Announcement("mid", "Middle one", day: 10) });

        Assert.Equal("Service announcement: Newest one, and 2 more", mail.Subject);
        Assert.Equal("Lead. Also: 2 more service announcements and 1 platform update.", mail.Preheader);
    }

    [Fact]
    public void Without_announcements_the_subject_names_the_newest_platform_entry_and_counts_every_other_entry()
    {
        var mail = Render(new[]
        {
            Platform("p1", "Older platform entry", "Older body.", day: 3),
            Platform("p2", "Newest **platform** entry", "First sentence. Second sentence.", day: 6),
            Agent("a1", "Agent body one", day: 7),
            Agent("a2", "Agent body two", day: 7),
        });

        Assert.Equal("What's new: Newest platform entry, and 3 more", mail.Subject);
        Assert.Equal("First sentence. Also: 1 more platform update and 2 agent updates.", mail.Preheader);
    }

    [Fact]
    public void An_agent_only_mail_takes_subject_and_preview_from_the_first_sentence()
    {
        var mail = Render(new[] { Agent("a1", "The `--disable-geolocation` parameter is removed. The tenant setting **Geo-Location Detection** is the control") });

        Assert.Equal("What's new: The --disable-geolocation parameter is removed", mail.Subject);
        Assert.Equal("The --disable-geolocation parameter is removed.", mail.Preheader);
    }

    [Fact]
    public void A_sentence_ends_only_before_a_capital_letter_or_the_end()
    {
        var mail = Render(new[] { Agent("a1", "Use e.g. the loader or v2.7. Then restart") });

        Assert.Equal("Use e.g. the loader or v2.7.", mail.Preheader);
    }

    [Fact]
    public void A_preview_line_without_a_closing_mark_gets_a_period()
    {
        Assert.Equal("Startup task is gone.", Render(new[] { Agent("a1", "Startup task is gone") }).Preheader);
        Assert.Equal("Is it gone?", Render(new[] { Agent("a1", "Is it gone?") }).Preheader);
    }

    [Fact]
    public void A_long_title_is_cut_at_a_word_in_the_subject()
    {
        var title = string.Join(' ', Enumerable.Range(1, 30).Select(i => $"word{i}"));
        var mail = Render(new[] { Platform("p1", title), Platform("p2", "Other", day: 1) });

        var part = mail.Subject["What's new: ".Length..^", and 1 more".Length];
        Assert.True(part.Length <= EmailTemplates.EmailUpdateSubjectTitleMax, part);
        Assert.EndsWith("…", part);
        Assert.StartsWith(part[..^1] + " ", title + " ");
        Assert.EndsWith(", and 1 more", mail.Subject);
    }

    [Fact]
    public void An_empty_batch_is_no_mail()
        => Assert.Throws<ArgumentException>(() => Render());

    // ── Body ──────────────────────────────────────────────────────────────

    [Fact]
    public void Announcements_come_first_newest_first_then_platform_then_agent_newest_first()
    {
        var mail = Render(
            new[]
            {
                Agent("a-old", "Agent older", day: 2), Platform("p-old", "Platform older", day: 1),
                Agent("a-new", "Agent newer", day: 6), Platform("p-new", "Platform newer", day: 5),
            },
            new[] { Announcement("n-old", "Notice older", day: 1), Announcement("n-new", "Notice newer", day: 20) });

        foreach (var text in new[] { Visible(mail), mail.Text })
        {
            var order = new[]
            {
                "Notice newer", "Notice older", "What's new · Platform", "Platform newer", "Platform older",
                "What's new · Agent", "Agent newer", "Agent older", "Full changelogs",
            }.Select(s => text.IndexOf(s, StringComparison.Ordinal)).ToList();
            Assert.DoesNotContain(-1, order);
            Assert.Equal(order.OrderBy(i => i), order);
        }
    }

    [Fact]
    public void An_announcement_shows_type_date_title_paragraphs_lists_and_its_link()
    {
        var mail = Render(announcements: new[]
        {
            Announcement("safe", "Safe Deletion Procedures in Place",
                "During the preview a cleanup went wrong.\n\n* **Admin-UI deletions** collect a manifest first.\n* Maintenance cleanups stop on a sample.\n\nNo action needed.",
                kind: "Resolved", month: 5, day: 19),
        });

        var visible = Visible(mail);
        Assert.Contains("Service announcement · Resolved · May 19, 2026", visible);
        Assert.Contains("Safe Deletion Procedures in Place", visible);
        Assert.Contains("During the preview a cleanup went wrong.", visible);
        Assert.Contains(@"<li style=""margin:0 0 6px;""><strong>Admin-UI deletions</strong> collect a manifest first.</li><li>Maintenance cleanups stop on a sample.</li></ul>", mail.Html);
        Assert.Contains("No action needed.", visible);
        Assert.Contains($@"<a href=""{Page}#id-safe""", mail.Html);
        Assert.Contains("Read the announcement", visible);

        Assert.Contains("Service announcement · Resolved · May 19, 2026\nSafe Deletion Procedures in Place\n\nDuring the preview a cleanup went wrong.\n\n"
            + "- Admin-UI deletions collect a manifest first.\n- Maintenance cleanups stop on a sample.\n\nNo action needed.\n\n"
            + $"Read the announcement: {Page}#id-safe\n\n", mail.Text);
    }

    [Fact]
    public void An_announcement_without_a_type_names_only_its_date()
        => Assert.Contains("Service announcement · Nov 30, 2026\n", Render(announcements: new[] { Announcement("x", "Title", kind: null) }).Text);

    [Theory]
    [InlineData("http://docs.example.invalid/x")]
    [InlineData("javascript:alert(1)")]
    [InlineData(null)]
    public void An_announcement_without_an_https_link_links_the_announcements_page(string? link)
    {
        var mail = Render(announcements: new[] { Announcement("x", "Title", link: link) });

        Assert.Contains($"Read the announcement: {Page}\n", mail.Text);
        Assert.Contains($@"<a href=""{Page}"" target=""_blank""", mail.Html);
        if (link != null)
            Assert.DoesNotContain(link, mail.Html);
    }

    [Fact]
    public void Without_any_https_link_an_announcement_has_no_read_link()
    {
        var mail = Render(announcements: new[] { Announcement("x", "Title", link: null) }, docs: new Dictionary<string, string>());

        Assert.DoesNotContain("Read the announcement", mail.Html);
        Assert.DoesNotContain("Read the announcement", mail.Text);
    }

    [Fact]
    public void Inline_markdown_renders_as_the_portal_panel_reads_it()
    {
        var mail = Render(new[]
        {
            Platform("p1", "Shortcuts", "Press **/** to search, `Esc` to clear; see *Session Details* and [Roles & Permissions](https://docs.autopilotmonitor.com/concepts/roles?a=1&b=2)."),
        });

        Assert.Contains("Press <strong>/</strong> to search, <code style=", mail.Html);
        Assert.Contains(">Esc</code> to clear; see <em>Session Details</em> and "
            + @"<a href=""https://docs.autopilotmonitor.com/concepts/roles?a=1&amp;b=2"" target=""_blank"" style=""color:#1e8a4c; text-decoration:underline;"">Roles &amp; Permissions</a>.", mail.Html);
        Assert.Contains("Press / to search, Esc to clear; see Session Details and Roles & Permissions (https://docs.autopilotmonitor.com/concepts/roles?a=1&b=2).", mail.Text);
    }

    [Fact]
    public void Only_https_links_become_anchors()
    {
        var mail = Render(new[] { Platform("p1", "Links", "See [plain](http://docs.example.invalid/x), [script](javascript:void) and [mail](mailto:x@contoso.invalid).") });

        Assert.Contains("See plain, script and mail.", Visible(mail));
        Assert.Contains("See plain, script and mail.", mail.Text);
        Assert.DoesNotContain("http://docs.example.invalid", mail.Html);
        Assert.DoesNotContain("javascript:", mail.Html);
        Assert.DoesNotContain("mailto:", mail.Html);
    }

    [Fact]
    public void Feed_text_and_the_address_are_html_encoded()
    {
        var mail = Render(
            new[] { Platform("p1", "<b>Title</b>", "Body with <script>alert(1)</script> & \"quotes\".") },
            new[] { Announcement("x", "Notice <i>", "Lead <img src=x>.", kind: "<Kind>") },
            address: "o'brien+<tag>@contoso.invalid");

        Assert.DoesNotContain("<script>", mail.Html);
        Assert.DoesNotContain("<b>Title", mail.Html);
        Assert.DoesNotContain("<img", mail.Html);
        Assert.DoesNotContain("<i>", mail.Html);
        Assert.DoesNotContain("<Kind>", mail.Html);
        Assert.DoesNotContain("<tag>", mail.Html);
        Assert.Contains("Body with &lt;script&gt;alert(1)&lt;/script&gt; &amp; &quot;quotes&quot;.", mail.Html);
        Assert.Contains("o&#39;brien+&lt;tag&gt;@contoso.invalid", mail.Html);
        Assert.Contains("Body with <script>alert(1)</script> & \"quotes\".", mail.Text);
    }

    [Fact]
    public void Text_inside_bold_code_and_emphasis_is_html_encoded()
    {
        var mail = Render(new[] { Platform("p1", "Markup", "Type **<b>** or `<x>&y`, never *a<b*.") });

        Assert.Contains("Type <strong>&lt;b&gt;</strong> or <code style=", mail.Html);
        Assert.Contains(">&lt;x&gt;&amp;y</code>, never <em>a&lt;b</em>.", mail.Html);
        Assert.DoesNotContain("<x>", mail.Html);
        Assert.Contains("Type <b> or <x>&y, never a<b.", mail.Text);
    }

    [Fact]
    public void Whats_new_bodies_end_as_sentences()
    {
        var mail = Render(new[] { Agent("a1", "The startup task is gone", day: 7), Agent("a2", "Does it work?", day: 6) });

        Assert.Contains(">The startup task is gone.</p>", mail.Html);
        Assert.Contains("\nThe startup task is gone.\n", mail.Text);
        Assert.Contains(">Does it work?</p>", mail.Html);
    }

    [Fact]
    public void A_channel_shows_ten_entries_and_counts_the_rest()
    {
        var entries = Enumerable.Range(1, 12).Select(i => Platform($"p{i}", $"Entry {i:00}", day: i)).ToList();

        var mail = Render(entries);

        var visible = Visible(mail);
        Assert.Contains("Entry 12", visible);
        Assert.Contains("Entry 03", visible);
        Assert.DoesNotContain("Entry 02", visible);
        Assert.DoesNotContain("Entry 01", visible);
        Assert.Contains($@"And 2 more in the <a href=""{PlatformLog}"" target=""_blank""", mail.Html);
        Assert.Contains($"And 2 more in the full changelog: {PlatformLog}\n", mail.Text);
        Assert.Equal("What's new: Entry 12, and 11 more", mail.Subject);
    }

    /// <summary>
    /// Every entry new at once (every id changed) with bodies longer than any in the docs today (What's new
    /// up to ~800 characters, announcements up to ~1,000, at most ten in the feed): the cap per channel keeps
    /// the mail below the ~102 KB at which Gmail cuts it, and the unsubscribe link with it.
    /// </summary>
    [Fact]
    public void Every_entry_at_once_stays_below_the_size_gmail_cuts()
    {
        static string Sentences(int n) => string.Concat(Enumerable.Repeat("A sentence with a [link](https://docs.autopilotmonitor.com/x) and **bold** words. ", n));
        var mail = Render(
            Enumerable.Range(1, 60).Select(i => Platform($"p{i}", $"Title {i}", Sentences(10), day: 1 + i % 28))
                .Concat(Enumerable.Range(1, 60).Select(i => Agent($"a{i}", Sentences(10), day: 1 + i % 28))),
            Enumerable.Range(1, 10).Select(i => Announcement($"n{i}", $"Notice {i}", $"{Sentences(6)}\n\n{Sentences(4)}\n\n* {Sentences(1)}\n* {Sentences(1)}", day: i)));

        var bytes = System.Text.Encoding.UTF8.GetByteCount(mail.Html);
        Assert.True(bytes < 100_000, $"{bytes} bytes");
        Assert.Contains("Manage subscription", mail.Html);
    }

    [Fact]
    public void Full_changelogs_follow_only_whats_new_and_link_only_https_pages()
    {
        Assert.Contains("Full changelogs:\nPlatform: " + PlatformLog + "\nAgent: " + AgentLog + "\n", Render(new[] { Agent("a1", "Body") }).Text);
        Assert.DoesNotContain("Full changelogs", Render(announcements: new[] { Announcement("x", "Title") }).Html);

        var platformOnly = Render(new[] { Platform("p1", "Title") },
            docs: new Dictionary<string, string> { [WhatsNewFeed.PlatformChannel] = PlatformLog, [WhatsNewFeed.AgentChannel] = "http://docs.example.invalid/agent" });
        Assert.Contains("Full changelogs:\nPlatform: " + PlatformLog + "\n\n", platformOnly.Text);
        Assert.DoesNotContain("docs.example.invalid", platformOnly.Html);
    }

    // ── Footer ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true, true, "What's new and Service announcements")]
    [InlineData(true, false, "What's new")]
    [InlineData(false, true, "Service announcements")]
    public void The_footer_names_address_and_topics_and_links_unsubscribe_and_manage(bool whatsNew, bool announcements, string topics)
    {
        var mail = Render(new[] { Platform("p1", "Title") }, new[] { Announcement("x", "Notice") }, whatsNew, announcements);

        Assert.Contains($"You get this e-mail because {Address} subscribed to {topics} in the Autopilot Monitor portal.", Visible(mail));
        Assert.Contains($@"<a href=""{UnsubscribeUrl}"" target=""_blank"" style=""color:#374151; font-weight:600; text-decoration:underline;"">Unsubscribe</a>", mail.Html);
        Assert.Contains($@"<a href=""{Constants.PortalEmailUpdatesManageUrl}"" target=""_blank"" style=""color:#374151; font-weight:600; text-decoration:underline;"">Manage subscription</a>", mail.Html);
        Assert.Contains(EmailTemplates.ProviderFooterHtml, mail.Html);

        Assert.EndsWith("--\n"
            + $"You get this e-mail because {Address} subscribed to {topics} in the Autopilot Monitor portal.\n"
            + $"Unsubscribe: {UnsubscribeUrl}\n"
            + $"Manage subscription: {Constants.PortalEmailUpdatesManageUrl}\n\n"
            + EmailTemplates.ProviderFooterText, mail.Text);
    }

    [Fact]
    public void The_manage_link_opens_the_portal_dialog_and_the_unsubscribe_link_carries_the_token_in_the_fragment()
    {
        Assert.Equal("https://portal.autopilotmonitor.com/dashboard?email-updates=1", Constants.PortalEmailUpdatesManageUrl);
        Assert.Equal("https://portal.autopilotmonitor.com/updates/unsubscribe/#t=Tok-Tok-Tok-Tok-Tok_22", UnsubscribeUrl);
    }

    [Fact]
    public void The_text_part_carries_no_markup()
    {
        var mail = Render(new[] { Platform("p1", "**Bold** title", "Body with `code` and [a link](https://docs.autopilotmonitor.com/x).") },
            new[] { Announcement("x", "Notice", "Lead with *emphasis*.\n\n* item") });

        Assert.DoesNotContain("<", mail.Text);
        Assert.DoesNotContain("**", mail.Text);
        Assert.DoesNotContain("`", mail.Text);
        Assert.DoesNotContain("*emphasis*", mail.Text);
        Assert.DoesNotContain("](", mail.Text);
        Assert.Contains("Bold title\nBody with code and a link (https://docs.autopilotmonitor.com/x).\n", mail.Text);
    }
}
