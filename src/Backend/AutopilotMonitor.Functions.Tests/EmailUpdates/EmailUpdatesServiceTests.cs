using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.EmailUpdates;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using Moq;
using static AutopilotMonitor.Functions.Tests.EmailUpdates.EmailUpdatesHarness;

namespace AutopilotMonitor.Functions.Tests.EmailUpdates;

/// <summary>
/// The subscription lifecycle (plan email-updates-subscription): double opt-in through a one-shot code,
/// topics that change in place, an address change that needs a new confirmation and takes a new token,
/// the three-mails-a-day limit that survives a cancel, and the anonymous unsubscribe. Every mail is read
/// out of the provider stub, so the code a test confirms with is the code a person would click.
/// </summary>
public class EmailUpdatesServiceTests
{
    private static string Hash(string secret) => SecretHash.Of(secret);

    // ── Subscribe ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Subscribing_writes_a_pending_row_with_both_lookups_and_mails_the_confirmation_link()
    {
        var h = new EmailUpdatesHarness();

        var result = await h.Sut.SubscribeAsync(Anna, Request("Anna.Smith@Contoso.INVALID", whatsNew: true, announcements: false));

        Assert.True(result.Ok);
        Assert.Equal(Constants.EmailUpdates.Status.Pending, result.Value!.Status);
        Assert.Equal("Anna.Smith@contoso.invalid", result.Value.Email);   // the domain folds, the local part stays
        Assert.True(result.Value.WhatsNew);
        Assert.False(result.Value.Announcements);
        Assert.Null(result.Value.ConfirmedUtc);

        var mail = Assert.Single(h.Provider.Sent);
        Assert.Equal("Anna.Smith@contoso.invalid", mail.To);
        Assert.Equal(EmailTemplates.EmailUpdatesConfirmationSubject, mail.Subject);
        Assert.Equal(EmailUpdatesService.ConfirmationTag, mail.Tag);
        Assert.Equal("auto-generated", mail.Headers["Auto-Submitted"]);
        Assert.Contains(Constants.PortalBaseUrl + "/updates/confirm/#c=", mail.Text);
        Assert.Contains("What's new", mail.Text);
        Assert.DoesNotContain("Service announcements", mail.Text);

        var row = h.Repo.Row(HomeTenant, AnnaOid)!;
        Assert.Equal(Hash(mail.ConfirmCode), row.ConfirmCodeHash);
        Assert.Equal(h.Now.AddHours(48), row.ConfirmExpiresUtc);
        Assert.Equal(1, row.ConfirmMailsInWindow);
        Assert.Equal(h.Now, row.ConfirmWindowStartUtc);
        Assert.Equal(h.Now, row.RequestedUtc);
        Assert.Null(row.ConfirmedUtc);

        // Both secrets are found by hash and point back at the person; the code itself is stored nowhere.
        var confirm = h.Repo.Lookup(EmailUpdateLookupKind.Confirm, Hash(mail.ConfirmCode))!;
        var unsubscribe = h.Repo.Lookup(EmailUpdateLookupKind.Unsubscribe, Hash(row.UnsubscribeToken!))!;
        Assert.All(new[] { confirm, unsubscribe }, l => Assert.Equal((HomeTenant, AnnaOid), (l.TenantId, l.ObjectId)));
        Assert.Equal(2, h.Repo.Lookups.Count);
        Assert.DoesNotContain(h.Repo.Rows, r => r.ConfirmCodeHash == mail.ConfirmCode);
    }

    [Theory]
    [InlineData("not-an-address", true, true, "Enter a valid e-mail address.")]
    [InlineData("Anna <anna@contoso.invalid>", true, true, "Enter a valid e-mail address.")]
    [InlineData("anna@localhost", true, true, "Enter a valid e-mail address.")]
    [InlineData("   ", true, true, "Enter a valid e-mail address.")]
    [InlineData("anna@contoso.invalid", false, false, "Choose at least one topic.")]
    public async Task An_unusable_request_changes_nothing_and_says_why(string email, bool whatsNew, bool announcements, string message)
    {
        var h = new EmailUpdatesHarness();

        var result = await h.Sut.SubscribeAsync(Anna, Request(email, whatsNew, announcements));

        Assert.Equal(EmailUpdatesError.Invalid, result.Error);
        Assert.Equal(message, result.Message);
        Assert.Empty(h.Repo.Rows);
        Assert.Empty(h.Repo.Lookups);
        Assert.Empty(h.Provider.Sent);
    }

    [Fact]
    public async Task A_refused_mail_leaves_the_counted_request_so_the_limit_still_holds()
    {
        var h = new EmailUpdatesHarness();
        h.Provider.Status = "rejected";

        var result = await h.Sut.SubscribeAsync(Anna, Request());

        Assert.Equal(EmailUpdatesError.NotSent, result.Error);
        Assert.Single(h.Provider.Sent);
        var row = h.Repo.Row(HomeTenant, AnnaOid)!;
        Assert.Equal(Constants.EmailUpdates.Status.Pending, row.Status);
        Assert.Equal(1, row.ConfirmMailsInWindow);
    }

    // ── Confirm ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_mailed_code_confirms_once_and_answers_with_address_and_topics()
    {
        var h = new EmailUpdatesHarness();
        var code = await h.SubscribeAsync(Request(announcements: false));
        h.Clock.Advance(TimeSpan.FromMinutes(5));

        var confirmed = await h.Sut.ConfirmAsync(code);

        Assert.True(confirmed.Ok);
        Assert.Equal("anna@contoso.invalid", confirmed.Value!.Email);
        Assert.True(confirmed.Value.WhatsNew);
        Assert.False(confirmed.Value.Announcements);

        var row = h.Repo.Row(HomeTenant, AnnaOid)!;
        Assert.Equal(Constants.EmailUpdates.Status.Confirmed, row.Status);
        Assert.Equal(h.Now, row.ConfirmedUtc);
        Assert.Null(row.ConfirmCodeHash);
        Assert.Null(row.ConfirmExpiresUtc);
        Assert.Null(h.Repo.Lookup(EmailUpdateLookupKind.Confirm, Hash(code)));

        var status = await h.Sut.GetStatusAsync(Anna);
        Assert.Equal(Constants.EmailUpdates.Status.Confirmed, status.Status);
        Assert.Equal(h.Now, status.ConfirmedUtc);

        Assert.Equal(EmailUpdatesError.LinkUnusable, (await h.Sut.ConfirmAsync(code)).Error);
    }

    [Fact]
    public async Task A_code_past_48_hours_confirms_nothing_and_the_request_reads_as_none()
    {
        var h = new EmailUpdatesHarness();
        var code = await h.SubscribeAsync();
        h.Clock.Advance(TimeSpan.FromHours(48));

        Assert.Equal(EmailUpdatesError.LinkUnusable, (await h.Sut.ConfirmAsync(code)).Error);
        Assert.Equal(Constants.EmailUpdates.Status.Pending, h.Repo.Row(HomeTenant, AnnaOid)!.Status);
        Assert.Equal(Constants.EmailUpdates.Status.None, (await h.Sut.GetStatusAsync(Anna)).Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAA+")]      // 22 characters, one outside base64url
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAA")]     // 23 characters
    public async Task A_malformed_code_or_token_is_refused_before_any_storage_read(string? secret)
    {
        var h = new EmailUpdatesHarness();

        Assert.Equal(EmailUpdatesError.LinkUnusable, (await h.Sut.ConfirmAsync(secret)).Error);
        Assert.Equal(EmailUpdatesError.LinkUnusable, (await h.Sut.UnsubscribeAsync(secret)).Error);
        Assert.Equal(0, h.Repo.LookupReads);
    }

    [Fact]
    public async Task An_unknown_code_and_an_unknown_token_get_the_same_answer()
    {
        var h = new EmailUpdatesHarness();
        await h.SubscribeConfirmedAsync();
        var unknown = new string('A', 22);

        var confirm = await h.Sut.ConfirmAsync(unknown);
        var unsubscribe = await h.Sut.UnsubscribeAsync(unknown);

        Assert.Equal(EmailUpdatesError.LinkUnusable, confirm.Error);
        Assert.Equal(EmailUpdatesError.LinkUnusable, unsubscribe.Error);
        Assert.Null(confirm.Message);
        Assert.Null(unsubscribe.Message);
    }

    [Fact]
    public async Task A_confirmation_that_loses_a_race_reads_again_and_lands()
    {
        var h = new EmailUpdatesHarness();
        var code = await h.SubscribeAsync();
        // Another request changes the row (here: the topics) between the confirmation's read and write.
        h.Repo.BeforeWrite = repo =>
        {
            var row = repo.Row(HomeTenant, AnnaOid)!;
            row.Announcements = false;
            repo.Seed(row);
        };

        var confirmed = await h.Sut.ConfirmAsync(code);

        Assert.True(confirmed.Ok);
        Assert.False(confirmed.Value!.Announcements);
        Assert.Equal(Constants.EmailUpdates.Status.Confirmed, h.Repo.Row(HomeTenant, AnnaOid)!.Status);
    }

    // ── Change ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Topics_of_a_confirmed_subscription_change_in_place_without_a_mail()
    {
        var h = new EmailUpdatesHarness();
        var token = await h.SubscribeConfirmedAsync();

        var result = await h.Sut.SubscribeAsync(Anna, Request(whatsNew: false, announcements: true, resend: true));

        Assert.True(result.Ok);
        Assert.Equal(Constants.EmailUpdates.Status.Confirmed, result.Value!.Status);
        Assert.False(result.Value.WhatsNew);
        Assert.True(result.Value.Announcements);
        Assert.Single(h.Provider.Sent);
        Assert.Equal(token, h.Repo.Row(HomeTenant, AnnaOid)!.UnsubscribeToken);
    }

    [Fact]
    public async Task Topics_of_a_pending_request_change_in_place_and_its_link_keeps_working()
    {
        var h = new EmailUpdatesHarness();
        var code = await h.SubscribeAsync();

        var result = await h.Sut.SubscribeAsync(Anna, Request(whatsNew: true, announcements: false));

        Assert.True(result.Ok);
        Assert.Equal(Constants.EmailUpdates.Status.Pending, result.Value!.Status);
        Assert.Single(h.Provider.Sent);
        Assert.True((await h.Sut.ConfirmAsync(code)).Ok);
    }

    [Fact]
    public async Task Sending_again_replaces_the_code_and_keeps_the_token()
    {
        var h = new EmailUpdatesHarness();
        var first = await h.SubscribeAsync();
        var token = h.Repo.Row(HomeTenant, AnnaOid)!.UnsubscribeToken;

        var second = await h.SubscribeAsync(Request(resend: true));

        Assert.NotEqual(first, second);
        Assert.Equal(EmailUpdatesError.LinkUnusable, (await h.Sut.ConfirmAsync(first)).Error);
        Assert.Null(h.Repo.Lookup(EmailUpdateLookupKind.Confirm, Hash(first)));
        var row = h.Repo.Row(HomeTenant, AnnaOid)!;
        Assert.Equal(token, row.UnsubscribeToken);
        Assert.Equal(2, row.ConfirmMailsInWindow);
        Assert.True((await h.Sut.ConfirmAsync(second)).Ok);
    }

    [Fact]
    public async Task A_lapsed_request_at_the_same_address_gets_a_new_link_and_keeps_its_token()
    {
        var h = new EmailUpdatesHarness();
        await h.SubscribeAsync();
        var token = h.Repo.Row(HomeTenant, AnnaOid)!.UnsubscribeToken;
        h.Clock.Advance(TimeSpan.FromHours(49));

        var code = await h.SubscribeAsync();

        var row = h.Repo.Row(HomeTenant, AnnaOid)!;
        Assert.Equal(token, row.UnsubscribeToken);
        Assert.Equal(1, row.ConfirmMailsInWindow);   // the old window closed: a new one starts
        Assert.Equal(h.Now, row.ConfirmWindowStartUtc);
        Assert.True((await h.Sut.ConfirmAsync(code)).Ok);
    }

    [Fact]
    public async Task A_new_address_needs_a_confirmation_and_the_old_address_loses_its_token()
    {
        var h = new EmailUpdatesHarness();
        var oldToken = await h.SubscribeConfirmedAsync();

        var result = await h.Sut.SubscribeAsync(Anna, Request("anna.private@example.invalid"));

        Assert.True(result.Ok);
        Assert.Equal(Constants.EmailUpdates.Status.Pending, result.Value!.Status);
        Assert.Equal("anna.private@example.invalid", result.Value.Email);
        Assert.Null(result.Value.ConfirmedUtc);
        Assert.Equal("anna.private@example.invalid", h.Provider.Sent[^1].To);

        // A mail at the old address can neither end the new subscription nor learn the new address.
        var row = h.Repo.Row(HomeTenant, AnnaOid)!;
        Assert.NotEqual(oldToken, row.UnsubscribeToken);
        Assert.Null(h.Repo.Lookup(EmailUpdateLookupKind.Unsubscribe, Hash(oldToken)));
        Assert.Equal(EmailUpdatesError.LinkUnusable, (await h.Sut.UnsubscribeAsync(oldToken)).Error);
        Assert.Equal(Constants.EmailUpdates.Status.Pending, h.Repo.Row(HomeTenant, AnnaOid)!.Status);
        Assert.Equal(2, h.Repo.Lookups.Count);
    }

    // ── A lookup row the quiet delete left behind ────────────────────────────
    // The row decides, never the lookup alone: a replaced code or a former address's token stays
    // unusable even while its lookup row still points at the person.

    private static EmailUpdateLookup StaleLookup(EmailUpdatesHarness h, EmailUpdateLookupKind kind, string secret) => new()
    {
        Kind = kind,
        SecretHash = Hash(secret),
        TenantId = HomeTenant,
        ObjectId = AnnaOid,
        CreatedUtc = h.Now,
    };

    [Fact]
    public async Task A_replaced_code_confirms_nothing_even_with_its_lookup_left_behind()
    {
        var h = new EmailUpdatesHarness();
        var first = await h.SubscribeAsync();
        var second = await h.SubscribeAsync(Request(resend: true));
        h.Repo.SeedLookup(StaleLookup(h, EmailUpdateLookupKind.Confirm, first));

        Assert.Equal(EmailUpdatesError.LinkUnusable, (await h.Sut.ConfirmAsync(first)).Error);
        Assert.Equal(Constants.EmailUpdates.Status.Pending, h.Repo.Row(HomeTenant, AnnaOid)!.Status);
        Assert.True((await h.Sut.ConfirmAsync(second)).Ok);
    }

    [Fact]
    public async Task A_former_address_token_ends_nothing_even_with_its_lookup_left_behind()
    {
        var h = new EmailUpdatesHarness();
        var oldToken = await h.SubscribeConfirmedAsync();
        await h.SubscribeAsync(Request("anna.private@example.invalid"));
        h.Repo.SeedLookup(StaleLookup(h, EmailUpdateLookupKind.Unsubscribe, oldToken));

        Assert.Equal(EmailUpdatesError.LinkUnusable, (await h.Sut.UnsubscribeAsync(oldToken)).Error);
        var row = h.Repo.Row(HomeTenant, AnnaOid)!;
        Assert.Equal(Constants.EmailUpdates.Status.Pending, row.Status);
        Assert.Equal("anna.private@example.invalid", row.Email);
    }

    [Fact]
    public async Task Only_the_domain_of_an_address_is_compared_without_case()
    {
        var h = new EmailUpdatesHarness();
        await h.SubscribeConfirmedAsync(Request("Anna@Contoso.invalid"));

        var sameDomainCase = await h.Sut.SubscribeAsync(Anna, Request("Anna@CONTOSO.INVALID"));
        Assert.Equal(Constants.EmailUpdates.Status.Confirmed, sameDomainCase.Value!.Status);
        Assert.Single(h.Provider.Sent);

        var otherLocalCase = await h.Sut.SubscribeAsync(Anna, Request("anna@contoso.invalid"));
        Assert.Equal(Constants.EmailUpdates.Status.Pending, otherLocalCase.Value!.Status);
        Assert.Equal(2, h.Provider.Sent.Count);
    }

    // ── Limit ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_fourth_confirmation_mail_in_24_hours_is_refused_with_the_wait_and_one_ops_event()
    {
        var h = new EmailUpdatesHarness();
        await h.SubscribeAsync();
        h.Clock.Advance(TimeSpan.FromHours(1));
        await h.SubscribeAsync(Request(resend: true));
        await h.SubscribeAsync(Request(resend: true));
        h.Clock.Advance(TimeSpan.FromMinutes(30));

        var refused = await h.Sut.SubscribeAsync(Anna, Request(resend: true));
        var again = await h.Sut.SubscribeAsync(Anna, Request("someone.else@example.invalid"));

        Assert.Equal(EmailUpdatesError.Limited, refused.Error);
        Assert.Equal((int)TimeSpan.FromHours(22.5).TotalSeconds, refused.RetryAfterSeconds);
        Assert.Equal(
            "You've asked for three confirmation e-mails in the last 24 hours. You can ask for another in about 23 hours; the last link we sent still works.",
            refused.Message);
        Assert.Equal(EmailUpdatesError.Limited, again.Error);
        Assert.Equal(3, h.Provider.Sent.Count);
        Assert.Equal("anna@contoso.invalid", h.Repo.Row(HomeTenant, AnnaOid)!.Email);   // nothing changed
        h.OpsEvents.Verify(o => o.RecordEmailUpdatesConfirmationLimitedAsync(HomeTenant, Anna.Upn, 3, 24), Times.Once);
    }

    [Fact]
    public async Task Cancelling_keeps_the_count_so_cancel_and_subscribe_cannot_send_a_fourth_mail()
    {
        var h = new EmailUpdatesHarness();
        for (var i = 0; i < Constants.EmailUpdates.MaxConfirmationMails; i++)
        {
            await h.SubscribeAsync(Request($"victim{i}@example.invalid"));
            var ended = await h.Sut.EndAsync(Anna);
            Assert.Equal(Constants.EmailUpdates.Status.None, ended.Value!.Status);
        }

        var refused = await h.Sut.SubscribeAsync(Anna, Request("victim9@example.invalid"));

        Assert.Equal(EmailUpdatesError.Limited, refused.Error);
        // The cancelled request's link is gone, so the refusal does not point at it.
        Assert.Equal("You've asked for three confirmation e-mails in the last 24 hours. You can ask for another in about 24 hours.",
            refused.Message);
        Assert.Equal(3, h.Provider.Sent.Count);
        // What stays is the counter alone: no address, no code, no token, no lookup.
        var rest = h.Repo.Row(HomeTenant, AnnaOid)!;
        Assert.Equal(Constants.EmailUpdates.Status.None, rest.Status);
        Assert.Equal(string.Empty, rest.Email);
        Assert.Null(rest.ConfirmCodeHash);
        Assert.Null(rest.UnsubscribeToken);
        Assert.Equal(3, rest.ConfirmMailsInWindow);
        Assert.Empty(h.Repo.Lookups);
        Assert.Equal(Constants.EmailUpdates.Status.None, (await h.Sut.GetStatusAsync(Anna)).Status);
    }

    [Fact]
    public async Task A_confirmed_subscription_with_a_full_window_is_refused_without_pointing_at_a_used_link()
    {
        var h = new EmailUpdatesHarness();
        await h.SubscribeAsync();
        await h.SubscribeAsync(Request(resend: true));
        var lastCode = await h.SubscribeAsync(Request(resend: true));
        Assert.True((await h.Sut.ConfirmAsync(lastCode)).Ok);
        h.Clock.Advance(TimeSpan.FromHours(2));

        var refused = await h.Sut.SubscribeAsync(Anna, Request("anna.new@contoso.invalid"));

        Assert.Equal(EmailUpdatesError.Limited, refused.Error);
        Assert.Equal("You've asked for three confirmation e-mails in the last 24 hours. You can ask for another in about 22 hours.",
            refused.Message);
        var row = h.Repo.Row(HomeTenant, AnnaOid)!;
        Assert.Equal((Constants.EmailUpdates.Status.Confirmed, "anna@contoso.invalid"), (row.Status, row.Email));
    }

    [Fact]
    public async Task Once_the_window_closes_a_new_mail_starts_a_new_count()
    {
        var h = new EmailUpdatesHarness();
        await h.SubscribeAsync();
        await h.SubscribeAsync(Request(resend: true));
        await h.SubscribeAsync(Request(resend: true));
        h.Clock.Advance(TimeSpan.FromHours(24));

        await h.SubscribeAsync(Request(resend: true));

        var row = h.Repo.Row(HomeTenant, AnnaOid)!;
        Assert.Equal(1, row.ConfirmMailsInWindow);
        Assert.Equal(h.Now, row.ConfirmWindowStartUtc);
    }

    [Fact]
    public async Task The_limit_event_goes_out_once_per_hour_and_instance()
    {
        var h = new EmailUpdatesHarness();
        var bob = new EmailUpdatesCaller(HomeTenant, "bbbbbbbb-0000-0000-0000-000000000002", "bob@contoso.invalid");
        foreach (var caller in new[] { Anna, bob })
            for (var i = 0; i < 3; i++)
                await h.SubscribeAsync(Request(resend: true), caller);

        await h.Sut.SubscribeAsync(Anna, Request(resend: true));
        await h.Sut.SubscribeAsync(bob, Request(resend: true));
        h.Cache.Remove(EmailUpdatesService.LimitedEventCacheKey);   // the hour is over
        await h.Sut.SubscribeAsync(bob, Request(resend: true));

        h.OpsEvents.Verify(o => o.RecordEmailUpdatesConfirmationLimitedAsync(HomeTenant, Anna.Upn, 3, 24), Times.Once);
        h.OpsEvents.Verify(o => o.RecordEmailUpdatesConfirmationLimitedAsync(HomeTenant, bob.Upn, 3, 24), Times.Once);
    }

    // ── End ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_unsubscribe_link_ends_the_subscription_and_answers_with_the_address()
    {
        var h = new EmailUpdatesHarness();
        var token = await h.SubscribeConfirmedAsync();
        h.Clock.Advance(TimeSpan.FromDays(3));

        var result = await h.Sut.UnsubscribeAsync(token);

        Assert.True(result.Ok);
        Assert.Equal("anna@contoso.invalid", result.Value!.Email);
        Assert.Null(h.Repo.Row(HomeTenant, AnnaOid));   // the window closed long ago: nothing stays
        Assert.Empty(h.Repo.Lookups);
        Assert.Equal(EmailUpdatesError.LinkUnusable, (await h.Sut.UnsubscribeAsync(token)).Error);
    }

    [Fact]
    public async Task Unsubscribing_within_the_window_leaves_only_the_counter()
    {
        var h = new EmailUpdatesHarness();
        var token = await h.SubscribeConfirmedAsync();

        Assert.True((await h.Sut.UnsubscribeAsync(token)).Ok);

        var rest = h.Repo.Row(HomeTenant, AnnaOid)!;
        Assert.Equal(Constants.EmailUpdates.Status.None, rest.Status);
        Assert.Equal(string.Empty, rest.Email);
        Assert.Null(rest.UnsubscribeToken);
        Assert.Equal(1, rest.ConfirmMailsInWindow);
        Assert.Empty(h.Repo.Lookups);
    }

    [Fact]
    public async Task Ending_from_the_portal_removes_a_confirmed_subscription_and_ending_nothing_is_fine()
    {
        var h = new EmailUpdatesHarness();
        Assert.Equal(Constants.EmailUpdates.Status.None, (await h.Sut.EndAsync(Anna)).Value!.Status);

        var token = await h.SubscribeConfirmedAsync();
        h.Clock.Advance(TimeSpan.FromDays(1));

        var ended = await h.Sut.EndAsync(Anna);

        Assert.True(ended.Ok);
        Assert.Equal(Constants.EmailUpdates.Status.None, ended.Value!.Status);
        Assert.Null(h.Repo.Row(HomeTenant, AnnaOid));
        Assert.Equal(EmailUpdatesError.LinkUnusable, (await h.Sut.UnsubscribeAsync(token)).Error);
    }

    [Fact]
    public async Task Cancelling_a_pending_request_kills_its_link()
    {
        var h = new EmailUpdatesHarness();
        var code = await h.SubscribeAsync();

        await h.Sut.EndAsync(Anna);

        Assert.Equal(EmailUpdatesError.LinkUnusable, (await h.Sut.ConfirmAsync(code)).Error);
        Assert.Empty(h.Repo.Lookups);
    }

    // ── Status ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_person_without_a_row_reads_as_none()
    {
        var h = new EmailUpdatesHarness();

        var status = await h.Sut.GetStatusAsync(Anna);

        Assert.Equal(Constants.EmailUpdates.Status.None, status.Status);
        Assert.Null(status.Email);
        Assert.False(status.WhatsNew);
        Assert.False(status.Announcements);
    }

    [Theory]
    [InlineData("anna@contoso.invalid", "anna@contoso.invalid")]
    [InlineData("  Anna@Contoso.Invalid ", "Anna@contoso.invalid")]
    [InlineData("first.last+tag@Sub.Example.INVALID", "first.last+tag@sub.example.invalid")]
    [InlineData("Anna <anna@contoso.invalid>", null)]
    [InlineData("anna@contoso", null)]
    [InlineData(null, null)]
    public void Addresses_are_trimmed_and_their_domain_folded(string? raw, string? expected)
        => Assert.Equal(expected, EmailUpdatesService.NormalizeEmail(raw));
}
