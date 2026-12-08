using System.Net;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services.EmailUpdates;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models.WhatsNew;
using Microsoft.Extensions.Logging.Abstractions;
using static AutopilotMonitor.Functions.Tests.EmailUpdates.EmailUpdatesHarness;
using Status = AutopilotMonitor.Shared.Constants.EmailUpdates.Status;

namespace AutopilotMonitor.Functions.Tests.EmailUpdates;

/// <summary>
/// The update mails of a What's new run (plan email-updates-subscription, S5), against the provider stub:
/// only confirmed subscribers, only the entries of their topics, one-click unsubscribe headers that carry
/// the row's token, and an address the provider refuses for good ends its subscription, while a failure
/// that says nothing about the address keeps it.
/// </summary>
public class EmailUpdatesSendTests
{
    private static readonly EmailUpdatesCaller Bob = new(HomeTenant, "bbbbbbbb-0000-0000-0000-000000000002", "bob@contoso.invalid");
    private static readonly EmailUpdatesCaller Carol = new("22222222-2222-2222-2222-222222222222", "cccccccc-0000-0000-0000-000000000003", "carol@contoso.invalid");

    private static readonly WhatsNewFeedEntry PlatformEntry = new()
    {
        Channel = WhatsNewFeed.PlatformChannel, Id = "p1", AddedUtc = new DateTime(2026, 12, 7, 9, 0, 0, DateTimeKind.Utc),
        Period = "December 2026", Title = "Platform news", Body = "Something changed in the portal.",
    };

    private static readonly WhatsNewFeedEntry AnnouncementEntry = new()
    {
        Channel = WhatsNewFeed.AnnouncementsChannel, Id = "n1", AddedUtc = new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc),
        Kind = "Change", Title = "Notice", Body = "Something changed for everyone.",
        Link = Constants.DocsBaseUrl + "/troubleshooting-and-support/service-announcements#id-n1",
    };

    private static EmailUpdateBatch Batch(bool whatsNew = true, bool announcements = true) => new(
        whatsNew ? new[] { PlatformEntry } : Array.Empty<WhatsNewFeedEntry>(),
        announcements ? new[] { AnnouncementEntry } : Array.Empty<WhatsNewFeedEntry>(),
        new Dictionary<string, string> { [WhatsNewFeed.PlatformChannel] = Constants.DocsBaseUrl + "/changelog/platform-changelog" });

    /// <summary>Subscribes and confirms someone; returns the row's unsubscribe token.</summary>
    private static async Task<string> ConfirmedAsync(EmailUpdatesHarness h, EmailUpdatesCaller caller, bool whatsNew = true, bool announcements = true)
    {
        var code = await h.SubscribeAsync(Request(caller.Upn, whatsNew, announcements), caller);
        Assert.True((await h.Sut.ConfirmAsync(code)).Ok);
        return h.Repo.Row(caller.HomeTenantId, caller.ObjectId)!.UnsubscribeToken!;
    }

    private static List<SentMail> Updates(EmailUpdatesHarness h) => h.Provider.Sent.Where(m => m.Tag == EmailUpdatesService.UpdatesTag).ToList();

    // ── Who gets a mail ─────────────────────────────────────────────────────

    [Fact]
    public async Task A_confirmed_subscriber_gets_one_mail_with_the_headers_for_one_click_unsubscribe()
    {
        var h = new EmailUpdatesHarness();
        var token = await ConfirmedAsync(h, Anna);

        var result = await h.Sut.SendUpdatesAsync(Batch());

        Assert.Equal(new EmailUpdatesSendResult(1, 1, 0, 0), result);
        var mail = Assert.Single(Updates(h));
        Assert.Equal(Anna.Upn, mail.To);
        Assert.Equal("Service announcement: Notice", mail.Subject);
        Assert.Equal(new Dictionary<string, string>
        {
            ["Auto-Submitted"] = "auto-generated",
            ["X-Auto-Response-Suppress"] = "All",
            ["List-Unsubscribe"] = $"<{Constants.ApiEmailUpdatesUnsubscribeUrl(token)}>",
            ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click",
        }, mail.Headers);
        Assert.Equal(token, mail.HeaderToken);
        Assert.Equal(token, mail.FooterToken);
        Assert.Contains("Notice", mail.Text);
        Assert.Contains("Platform news", mail.Text);
    }

    [Fact]
    public async Task The_one_click_header_ends_the_subscription_and_the_next_run_skips_it()
    {
        var h = new EmailUpdatesHarness();
        await ConfirmedAsync(h, Anna);
        await h.Sut.SendUpdatesAsync(Batch());

        var unsubscribed = await h.Sut.UnsubscribeAsync(Updates(h)[0].HeaderToken);
        var next = await h.Sut.SendUpdatesAsync(Batch());

        Assert.True(unsubscribed.Ok);
        Assert.Equal(new EmailUpdatesSendResult(0, 0, 0, 0), next);
        Assert.Single(Updates(h));
    }

    [Fact]
    public async Task Pending_requests_ended_subscriptions_and_rows_without_address_or_token_get_nothing()
    {
        var h = new EmailUpdatesHarness();
        await h.SubscribeAsync(Request(Anna.Upn), Anna);                // pending
        await ConfirmedAsync(h, Bob);
        Assert.True((await h.Sut.EndAsync(Bob)).Ok);                     // a rest row with the counter (status none)
        h.Repo.Seed(new EmailUpdateSubscription
        {
            TenantId = Carol.HomeTenantId, ObjectId = Carol.ObjectId, Status = Status.Confirmed, Email = Carol.Upn,
            WhatsNew = true, Announcements = true, UnsubscribeToken = null,
        });
        h.Repo.Seed(new EmailUpdateSubscription
        {
            TenantId = Carol.HomeTenantId, ObjectId = "dddddddd-0000-0000-0000-000000000004", Status = Status.Confirmed, Email = string.Empty,
            WhatsNew = true, Announcements = true, UnsubscribeToken = "Tok-Tok-Tok-Tok-Tok_22",
        });

        var result = await h.Sut.SendUpdatesAsync(Batch());

        Assert.Equal(new EmailUpdatesSendResult(0, 0, 0, 0), result);
        Assert.Empty(Updates(h));
    }

    [Fact]
    public async Task Each_subscriber_gets_only_the_entries_of_their_topics()
    {
        var h = new EmailUpdatesHarness();
        await ConfirmedAsync(h, Anna, whatsNew: true, announcements: true);
        await ConfirmedAsync(h, Bob, whatsNew: false, announcements: true);
        await ConfirmedAsync(h, Carol, whatsNew: true, announcements: false);

        var onlyWhatsNew = await h.Sut.SendUpdatesAsync(Batch(announcements: false));

        Assert.Equal(new EmailUpdatesSendResult(2, 2, 0, 0), onlyWhatsNew);
        Assert.Equal(new[] { Anna.Upn, Carol.Upn }, Updates(h).Select(m => m.To).OrderBy(a => a));

        h.Provider.Sent.Clear();
        var both = await h.Sut.SendUpdatesAsync(Batch());

        Assert.Equal(new EmailUpdatesSendResult(3, 3, 0, 0), both);
        var byAddress = Updates(h).ToDictionary(m => m.To);
        Assert.Contains("Notice", byAddress[Anna.Upn].Text);
        Assert.Contains("Platform news", byAddress[Anna.Upn].Text);
        Assert.Contains("Notice", byAddress[Bob.Upn].Text);
        Assert.DoesNotContain("Platform news", byAddress[Bob.Upn].Text);
        Assert.DoesNotContain("What's new", byAddress[Bob.Upn].Text[..byAddress[Bob.Upn].Text.IndexOf("--\n", StringComparison.Ordinal)]);
        Assert.Contains("subscribed to Service announcements in", byAddress[Bob.Upn].Text);
        Assert.DoesNotContain("Notice", byAddress[Carol.Upn].Text);
        Assert.Contains("Platform news", byAddress[Carol.Upn].Text);
        Assert.Contains("subscribed to What's new in", byAddress[Carol.Upn].Text);
    }

    [Fact]
    public async Task An_empty_batch_reads_no_subscription()
    {
        var h = new EmailUpdatesHarness();
        h.Repo.FailRowScan = true;

        var result = await h.Sut.SendUpdatesAsync(Batch(whatsNew: false, announcements: false));

        Assert.Equal(new EmailUpdatesSendResult(0, 0, 0, 0), result);
    }

    [Fact]
    public async Task A_failed_read_of_the_subscriptions_throws_to_the_run()
    {
        var h = new EmailUpdatesHarness();
        h.Repo.FailRowScan = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Sut.SendUpdatesAsync(Batch()));
    }

    [Fact]
    public async Task Without_a_configured_provider_nothing_is_sent_and_every_mail_counts_as_failed()
    {
        var h = new EmailUpdatesHarness();
        await ConfirmedAsync(h, Anna);
        await ConfirmedAsync(h, Bob);
        var unconfigured = new EmailUpdatesService(h.Repo, h.Provider.CreateEmailService(apiKey: ""), h.OpsEvents.Object, h.Cache,
            NullLogger<EmailUpdatesService>.Instance, h.Clock);

        var result = await unconfigured.SendUpdatesAsync(Batch());

        Assert.Equal(new EmailUpdatesSendResult(2, 0, 0, 2), result);
        Assert.Empty(Updates(h));
        Assert.Equal(Status.Confirmed, h.Repo.Row(HomeTenant, AnnaOid)!.Status);
    }

    [Fact]
    public async Task A_cancelled_run_sends_no_further_mail()
    {
        var h = new EmailUpdatesHarness();
        await ConfirmedAsync(h, Anna);
        await ConfirmedAsync(h, Bob);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var result = await h.Sut.SendUpdatesAsync(Batch(), cancelled.Token);

        Assert.Equal(new EmailUpdatesSendResult(2, 0, 0, 0), result);
        Assert.Empty(Updates(h));
    }

    // ── What the provider says ──────────────────────────────────────────────

    [Theory]
    [InlineData("rejected", "hard-bounce")]
    [InlineData("rejected", "invalid")]
    [InlineData("rejected", "spam")]
    [InlineData("rejected", "unsub")]
    [InlineData("invalid", null)]
    public async Task An_address_the_provider_refuses_for_good_ends_its_subscription(string status, string? reason)
    {
        var h = new EmailUpdatesHarness();
        var token = await ConfirmedAsync(h, Anna);
        h.Provider.Answers[Anna.Upn] = (status, reason);

        var result = await h.Sut.SendUpdatesAsync(Batch());

        Assert.Equal(new EmailUpdatesSendResult(1, 0, 1, 0), result);
        // The confirmation window of the subscribe is still open: only the counter stays, as after an unsubscribe.
        var rest = h.Repo.Row(HomeTenant, AnnaOid)!;
        Assert.Equal(Status.None, rest.Status);
        Assert.Equal(string.Empty, rest.Email);
        Assert.Null(rest.UnsubscribeToken);
        Assert.Equal(1, rest.ConfirmMailsInWindow);
        Assert.Null(h.Repo.Lookup(EmailUpdateLookupKind.Unsubscribe, SecretHash.Of(token)));
        Assert.Equal(EmailUpdatesError.LinkUnusable, (await h.Sut.UnsubscribeAsync(token)).Error);
        Assert.Equal(Status.None, (await h.Sut.GetStatusAsync(Anna)).Status);
    }

    [Fact]
    public async Task After_the_confirmation_window_a_refused_subscription_leaves_no_row()
    {
        var h = new EmailUpdatesHarness();
        await ConfirmedAsync(h, Anna);
        h.Clock.Advance(TimeSpan.FromHours(Constants.EmailUpdates.ConfirmationWindowHours + 1));
        h.Provider.Answers[Anna.Upn] = ("rejected", "hard-bounce");

        var result = await h.Sut.SendUpdatesAsync(Batch());

        Assert.Equal(new EmailUpdatesSendResult(1, 0, 1, 0), result);
        Assert.Empty(h.Repo.Rows);
        Assert.Empty(h.Repo.Lookups);
    }

    [Theory]
    [InlineData("rejected", "soft-bounce")]
    [InlineData("rejected", "custom")]
    [InlineData("rejected", "invalid-sender")]
    [InlineData("rejected", "rule")]
    [InlineData("rejected", null)]
    public async Task A_failure_that_says_nothing_about_the_address_keeps_the_subscription(string status, string? reason)
    {
        var h = new EmailUpdatesHarness();
        await ConfirmedAsync(h, Anna);
        h.Provider.Answers[Anna.Upn] = (status, reason);

        var result = await h.Sut.SendUpdatesAsync(Batch());

        Assert.Equal(new EmailUpdatesSendResult(1, 0, 0, 1), result);
        Assert.Equal(Status.Confirmed, h.Repo.Row(HomeTenant, AnnaOid)!.Status);
    }

    [Fact]
    public async Task A_provider_outage_keeps_every_subscription()
    {
        var h = new EmailUpdatesHarness();
        await ConfirmedAsync(h, Anna);
        await ConfirmedAsync(h, Bob);
        h.Provider.HttpStatus = HttpStatusCode.InternalServerError;

        var result = await h.Sut.SendUpdatesAsync(Batch());

        Assert.Equal(new EmailUpdatesSendResult(2, 0, 0, 2), result);
        Assert.All(h.Repo.Rows, r => Assert.Equal(Status.Confirmed, r.Status));
    }

    [Fact]
    public async Task One_refused_address_ends_only_its_own_subscription_and_the_others_still_get_their_mail()
    {
        var h = new EmailUpdatesHarness();
        await ConfirmedAsync(h, Anna);
        await ConfirmedAsync(h, Bob);
        h.Provider.Answers[Anna.Upn] = ("rejected", "hard-bounce");

        var result = await h.Sut.SendUpdatesAsync(Batch());

        Assert.Equal(new EmailUpdatesSendResult(2, 1, 1, 0), result);
        Assert.Equal(Status.None, h.Repo.Row(HomeTenant, AnnaOid)!.Status);
        Assert.Equal(Status.Confirmed, h.Repo.Row(Bob.HomeTenantId, Bob.ObjectId)!.Status);
        Assert.Equal(new[] { Anna.Upn, Bob.Upn }, Updates(h).Select(m => m.To).OrderBy(a => a));
    }

    /// <summary>
    /// The person acted between the send and the end: a new address (pending or already confirmed) is not
    /// the refused one, and a request asked again for the same address waits for its own confirmation.
    /// </summary>
    [Theory]
    [InlineData(Status.Pending, "anna.new@contoso.invalid")]
    [InlineData(Status.Confirmed, "anna.new@contoso.invalid")]
    [InlineData(Status.Pending, "anna@contoso.invalid")]
    public async Task What_the_person_changed_while_the_address_was_refused_stays(string status, string email)
    {
        var h = new EmailUpdatesHarness();
        await ConfirmedAsync(h, Anna);
        h.Provider.Answers[Anna.Upn] = ("rejected", "hard-bounce");
        var changed = h.Repo.Row(HomeTenant, AnnaOid)!;
        changed.Status = status;
        changed.Email = email;
        changed.ConfirmExpiresUtc = h.Now.AddHours(Constants.EmailUpdates.ConfirmationHours);
        h.Repo.BeforeWrite = repo => repo.Seed(changed);

        var result = await h.Sut.SendUpdatesAsync(Batch());

        Assert.Equal(new EmailUpdatesSendResult(1, 0, 0, 1), result);
        var row = h.Repo.Row(HomeTenant, AnnaOid)!;
        Assert.Equal((status, email), (row.Status, row.Email));
    }

    [Fact]
    public async Task Topics_changed_while_the_address_was_refused_still_end_the_subscription()
    {
        var h = new EmailUpdatesHarness();
        await ConfirmedAsync(h, Anna);
        h.Provider.Answers[Anna.Upn] = ("rejected", "hard-bounce");
        var retopic = h.Repo.Row(HomeTenant, AnnaOid)!;
        retopic.WhatsNew = false;
        h.Repo.BeforeWrite = repo => repo.Seed(retopic);

        var result = await h.Sut.SendUpdatesAsync(Batch());

        Assert.Equal(new EmailUpdatesSendResult(1, 0, 1, 0), result);
        Assert.Equal(Status.None, h.Repo.Row(HomeTenant, AnnaOid)!.Status);
    }
}
