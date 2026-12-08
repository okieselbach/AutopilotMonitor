using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.WhatsNew;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Status = AutopilotMonitor.Shared.Constants.EmailUpdates.Status;

namespace AutopilotMonitor.Functions.Services.EmailUpdates;

/// <summary>
/// The person behind a portal call: home tenant and object id key the subscription; the UPN names
/// them in the limit's ops event.
/// </summary>
public sealed record EmailUpdatesCaller(string HomeTenantId, string ObjectId, string Upn);

/// <summary>Outcome of an e-mail updates operation; the function maps it to a status and error code.</summary>
public enum EmailUpdatesError
{
    None,
    /// <summary>The request is not acceptable (address, topics); the message says why.</summary>
    Invalid,
    /// <summary>An unknown, expired, used or replaced link, or an ended subscription: one answer for all.</summary>
    LinkUnusable,
    /// <summary>The confirmation-mail limit; RetryAfterSeconds says when the next mail may go.</summary>
    Limited,
    /// <summary>The provider did not take the confirmation mail.</summary>
    NotSent,
    /// <summary>The row changed underneath on every attempt.</summary>
    Conflict,
}

public sealed record EmailUpdatesResult<T>(T? Value, EmailUpdatesError Error, string? Message = null, int? RetryAfterSeconds = null)
{
    public bool Ok => Error == EmailUpdatesError.None;
    public static EmailUpdatesResult<T> Success(T value) => new(value, EmailUpdatesError.None);
    public static EmailUpdatesResult<T> Fail(EmailUpdatesError error, string? message = null, int? retryAfterSeconds = null)
        => new(default, error, message, retryAfterSeconds);
}

/// <summary>
/// The new entries of one What's new run that the update mails carry: changelog entries (platform and
/// agent), service announcements, and the docs pages of the feed's channels (<see cref="WhatsNewFeed.DocsUrls"/>).
/// </summary>
public sealed record EmailUpdateBatch(
    IReadOnlyList<WhatsNewFeedEntry> WhatsNew,
    IReadOnlyList<WhatsNewFeedEntry> Announcements,
    IReadOnlyDictionary<string, string> DocsUrls)
{
    public bool IsEmpty => WhatsNew.Count + Announcements.Count == 0;

    /// <summary>The part a subscriber with these topics gets.</summary>
    public EmailUpdateBatch For(bool whatsNew, bool announcements) => this with
    {
        WhatsNew = whatsNew ? WhatsNew : Array.Empty<WhatsNewFeedEntry>(),
        Announcements = announcements ? Announcements : Array.Empty<WhatsNewFeedEntry>(),
    };
}

/// <summary>
/// The update mails of one run: confirmed subscribers the batch had entries for, mails the provider
/// accepted, subscriptions ended because the provider refuses the address for good, and the mails that
/// failed otherwise (those subscriptions stay).
/// </summary>
public sealed record EmailUpdatesSendResult(int Recipients, int Accepted, int Removed, int Failed);

/// <summary>
/// A portal user's subscription to What's new and Service announcements by e-mail (plan
/// email-updates-subscription), double opt-in: subscribing sends a confirmation link, and only a
/// confirmed address gets updates. The code is stored as its hash. The unsubscribe token belongs to
/// the row and its address: a new address gets a new token, so a mail that went to the old address
/// can neither end the new subscription nor learn the new address.
/// <para>
/// Lookup rows are written before the subscription row and deleted after it, so an orphan only ever
/// points at a row that does not name it (the maintenance sweep removes those).
/// </para>
/// <para>
/// At most <see cref="Constants.EmailUpdates.MaxConfirmationMails"/> confirmation mails per person in
/// <see cref="Constants.EmailUpdates.ConfirmationWindowHours"/> hours. The counter lives on the row,
/// because an in-process counter holds per instance only, and ending a subscription keeps it until
/// its window closes: cancelling and asking again never resets the limit.
/// </para>
/// <para>
/// The What's new run sends the update mails through <see cref="SendUpdatesAsync"/>.
/// </para>
/// </summary>
public class EmailUpdatesService
{
    /// <summary>The provider tag of the confirmation mail.</summary>
    public const string ConfirmationTag = "updates-confirm";

    /// <summary>The provider tag of the update mails.</summary>
    public const string UpdatesTag = "updates";

    internal const string LimitedEventCacheKey = "email-updates:limited-event";
    internal static readonly TimeSpan LimitedEventWindow = TimeSpan.FromHours(1);
    private const int CasAttempts = 4;

    private readonly IEmailUpdateSubscriptionRepository _repo;
    private readonly EmailService _email;
    private readonly OpsEventService _opsEvents;
    private readonly IMemoryCache _cache;
    private readonly ILogger<EmailUpdatesService> _logger;
    private readonly TimeProvider _clock;

    public EmailUpdatesService(
        IEmailUpdateSubscriptionRepository repo,
        EmailService email,
        OpsEventService opsEvents,
        IMemoryCache cache,
        ILogger<EmailUpdatesService> logger,
        TimeProvider? clock = null)
    {
        _repo = repo;
        _email = email;
        _opsEvents = opsEvents;
        _cache = cache;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    private DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;

    // ── Portal ───────────────────────────────────────────────────────────────

    public async Task<EmailUpdatesStatusResponse> GetStatusAsync(EmailUpdatesCaller caller)
        => ToStatus(await _repo.GetAsync(caller.HomeTenantId, caller.ObjectId).ConfigureAwait(false), UtcNow);

    /// <summary>
    /// Subscribe, change topics or address, or send the confirmation again. Topics alone change in place;
    /// a new subscription, a new address, a resend and a request whose link ran out send a confirmation
    /// mail, written before it goes out (a crash never sends past the limit).
    /// </summary>
    public async Task<EmailUpdatesResult<EmailUpdatesStatusResponse>> SubscribeAsync(EmailUpdatesCaller caller, EmailUpdatesSubscribeRequest request)
    {
        var email = NormalizeEmail(request.Email);
        if (email == null)
            return EmailUpdatesResult<EmailUpdatesStatusResponse>.Fail(EmailUpdatesError.Invalid, "Enter a valid e-mail address.");
        if (!request.WhatsNew && !request.Announcements)
            return EmailUpdatesResult<EmailUpdatesStatusResponse>.Fail(EmailUpdatesError.Invalid, "Choose at least one topic.");

        for (var attempt = 0; attempt < CasAttempts; attempt++)
        {
            var now = UtcNow;
            var row = await _repo.GetAsync(caller.HomeTenantId, caller.ObjectId).ConfigureAwait(false);

            if (row != null && EmailUpdateRules.IsLive(row, now) && row.Email == email
                && (row.Status == Status.Confirmed || !request.Resend))
            {
                if (row.WhatsNew == request.WhatsNew && row.Announcements == request.Announcements)
                    return EmailUpdatesResult<EmailUpdatesStatusResponse>.Success(ToStatus(row, now));
                row.WhatsNew = request.WhatsNew;
                row.Announcements = request.Announcements;
                if (await _repo.TryReplaceAsync(row).ConfigureAwait(false))
                    return EmailUpdatesResult<EmailUpdatesStatusResponse>.Success(ToStatus(row, now));
                continue;
            }

            var window = EmailUpdateRules.Window(row, now);
            if (window.Count >= Constants.EmailUpdates.MaxConfirmationMails)
                return await LimitedAsync(caller, window.StartUtc, now,
                    linkOut: row is { Status: Status.Pending } && EmailUpdateRules.IsLive(row, now)).ConfigureAwait(false);

            var keepsToken = row?.UnsubscribeToken != null && row.Email == email;
            var code = EmailUpdateRules.NewSecret();
            var token = keepsToken ? row!.UnsubscribeToken! : EmailUpdateRules.NewSecret();
            var next = new EmailUpdateSubscription
            {
                TenantId = caller.HomeTenantId.ToLowerInvariant(),
                ObjectId = caller.ObjectId.ToLowerInvariant(),
                Status = Status.Pending,
                Email = email,
                WhatsNew = request.WhatsNew,
                Announcements = request.Announcements,
                ConfirmCodeHash = SecretHash.Of(code),
                ConfirmExpiresUtc = now.AddHours(Constants.EmailUpdates.ConfirmationHours),
                ConfirmMailsInWindow = window.Count + 1,
                ConfirmWindowStartUtc = window.StartUtc,
                RequestedUtc = now,
                UnsubscribeToken = token,
                ETag = row?.ETag,
            };

            await _repo.PutLookupAsync(Lookup(EmailUpdateLookupKind.Confirm, next.ConfirmCodeHash, next, now)).ConfigureAwait(false);
            if (!keepsToken)
                await _repo.PutLookupAsync(Lookup(EmailUpdateLookupKind.Unsubscribe, SecretHash.Of(token), next, now)).ConfigureAwait(false);

            var written = row == null
                ? await _repo.TryAddAsync(next).ConfigureAwait(false)
                : await _repo.TryReplaceAsync(next).ConfigureAwait(false);
            if (!written)
            {
                await DeleteLookupQuietlyAsync(EmailUpdateLookupKind.Confirm, next.ConfirmCodeHash).ConfigureAwait(false);
                if (!keepsToken)
                    await DeleteLookupQuietlyAsync(EmailUpdateLookupKind.Unsubscribe, SecretHash.Of(token)).ConfigureAwait(false);
                continue;
            }

            // What the replaced row pointed at stops working: the previous link, and the old address's token.
            if (row?.ConfirmCodeHash != null)
                await DeleteLookupQuietlyAsync(EmailUpdateLookupKind.Confirm, row.ConfirmCodeHash).ConfigureAwait(false);
            if (!keepsToken && row?.UnsubscribeToken != null)
                await DeleteLookupQuietlyAsync(EmailUpdateLookupKind.Unsubscribe, SecretHash.Of(row.UnsubscribeToken)).ConfigureAwait(false);

            var (html, text) = EmailTemplates.GetEmailUpdatesConfirmation(next.WhatsNew, next.Announcements,
                Constants.PortalEmailUpdatesConfirmUrl(code));
            var outcome = await _email.SendMessageAsync(email, EmailTemplates.EmailUpdatesConfirmationSubject, html,
                ConfirmationTag, text, EmailService.AutomatedHeaders).ConfigureAwait(false);
            if (!outcome.Accepted)
                return EmailUpdatesResult<EmailUpdatesStatusResponse>.Fail(EmailUpdatesError.NotSent,
                    "We couldn't send the confirmation e-mail. Check the address, or try again in a few minutes.");

            return EmailUpdatesResult<EmailUpdatesStatusResponse>.Success(ToStatus(next, now));
        }

        return EmailUpdatesResult<EmailUpdatesStatusResponse>.Fail(EmailUpdatesError.Conflict, ChangedMessage);
    }

    /// <summary>Cancel a pending request or unsubscribe, from the portal. Ending nothing is not an error.</summary>
    public async Task<EmailUpdatesResult<EmailUpdatesStatusResponse>> EndAsync(EmailUpdatesCaller caller)
    {
        for (var attempt = 0; attempt < CasAttempts; attempt++)
        {
            var row = await _repo.GetAsync(caller.HomeTenantId, caller.ObjectId).ConfigureAwait(false);
            if (row == null || row.Status is not (Status.Pending or Status.Confirmed)
                || await TryEndAsync(row, UtcNow).ConfigureAwait(false))
                return EmailUpdatesResult<EmailUpdatesStatusResponse>.Success(ToStatus(null, UtcNow));
        }

        return EmailUpdatesResult<EmailUpdatesStatusResponse>.Fail(EmailUpdatesError.Conflict, ChangedMessage);
    }

    // ── Anonymous: the links in the mails ────────────────────────────────────

    /// <summary>Redeem the code of a confirmation link: the subscription is confirmed, and updates go out from now on.</summary>
    public async Task<EmailUpdatesResult<EmailUpdatesConfirmResponse>> ConfirmAsync(string? code)
    {
        if (!EmailUpdateRules.IsPlausibleSecret(code))
            return EmailUpdatesResult<EmailUpdatesConfirmResponse>.Fail(EmailUpdatesError.LinkUnusable);

        var hash = SecretHash.Of(code!);
        var lookup = await _repo.GetLookupAsync(EmailUpdateLookupKind.Confirm, hash).ConfigureAwait(false);
        if (lookup == null)
            return EmailUpdatesResult<EmailUpdatesConfirmResponse>.Fail(EmailUpdatesError.LinkUnusable);

        for (var attempt = 0; attempt < CasAttempts; attempt++)
        {
            var now = UtcNow;
            var row = await _repo.GetAsync(lookup.TenantId, lookup.ObjectId).ConfigureAwait(false);
            if (row == null || row.Status != Status.Pending || row.ConfirmCodeHash != hash || !(row.ConfirmExpiresUtc > now))
                return EmailUpdatesResult<EmailUpdatesConfirmResponse>.Fail(EmailUpdatesError.LinkUnusable);

            row.Status = Status.Confirmed;
            row.ConfirmedUtc = now;
            row.ConfirmCodeHash = null;
            row.ConfirmExpiresUtc = null;
            if (!await _repo.TryReplaceAsync(row).ConfigureAwait(false))
                continue;

            await DeleteLookupQuietlyAsync(EmailUpdateLookupKind.Confirm, hash).ConfigureAwait(false);
            return EmailUpdatesResult<EmailUpdatesConfirmResponse>.Success(new EmailUpdatesConfirmResponse
            {
                Email = row.Email,
                WhatsNew = row.WhatsNew,
                Announcements = row.Announcements,
            });
        }

        return EmailUpdatesResult<EmailUpdatesConfirmResponse>.Fail(EmailUpdatesError.Conflict, ChangedMessage);
    }

    /// <summary>
    /// The unsubscribe link and the one-click <c>List-Unsubscribe</c> POST (RFC 8058): ends the
    /// subscription the token belongs to.
    /// </summary>
    public async Task<EmailUpdatesResult<EmailUpdatesUnsubscribeResponse>> UnsubscribeAsync(string? token)
    {
        if (!EmailUpdateRules.IsPlausibleSecret(token))
            return EmailUpdatesResult<EmailUpdatesUnsubscribeResponse>.Fail(EmailUpdatesError.LinkUnusable);

        var hash = SecretHash.Of(token!);
        var lookup = await _repo.GetLookupAsync(EmailUpdateLookupKind.Unsubscribe, hash).ConfigureAwait(false);
        if (lookup == null)
            return EmailUpdatesResult<EmailUpdatesUnsubscribeResponse>.Fail(EmailUpdatesError.LinkUnusable);

        for (var attempt = 0; attempt < CasAttempts; attempt++)
        {
            var row = await _repo.GetAsync(lookup.TenantId, lookup.ObjectId).ConfigureAwait(false);
            if (row?.UnsubscribeToken == null || SecretHash.Of(row.UnsubscribeToken) != hash)
                return EmailUpdatesResult<EmailUpdatesUnsubscribeResponse>.Fail(EmailUpdatesError.LinkUnusable);

            if (await TryEndAsync(row, UtcNow).ConfigureAwait(false))
                return EmailUpdatesResult<EmailUpdatesUnsubscribeResponse>.Success(new EmailUpdatesUnsubscribeResponse { Email = row.Email });
        }

        return EmailUpdatesResult<EmailUpdatesUnsubscribeResponse>.Fail(EmailUpdatesError.Conflict, ChangedMessage);
    }

    // ── What's new runs: the update mails ────────────────────────────────────

    /// <summary>
    /// One update mail per confirmed subscriber with the entries of their topics, one subscriber after
    /// the other. The caller has claimed the batch before (the What's new watermark), so a crash loses
    /// the rest of the run's mails and none goes twice. An address the provider refuses for good ends
    /// its subscription, as its unsubscribe link would. A failed mail never stops the others; a failed
    /// read of the subscriptions throws.
    /// </summary>
    public async Task<EmailUpdatesSendResult> SendUpdatesAsync(EmailUpdateBatch batch, CancellationToken ct = default)
    {
        if (batch.IsEmpty)
            return new EmailUpdatesSendResult(0, 0, 0, 0);

        var recipients = (await _repo.GetAllAsync().ConfigureAwait(false))
            .Where(r => r.Status == Status.Confirmed && r.Email.Length > 0 && r.UnsubscribeToken != null
                        && !batch.For(r.WhatsNew, r.Announcements).IsEmpty)
            .ToList();

        int accepted = 0, removed = 0, failed = 0;
        foreach (var row in recipients)
        {
            if (ct.IsCancellationRequested)
                break;

            var token = row.UnsubscribeToken!;
            var mail = EmailTemplates.GetEmailUpdate(batch.For(row.WhatsNew, row.Announcements), row.Email,
                row.WhatsNew, row.Announcements, Constants.PortalEmailUpdatesUnsubscribeUrl(token));
            var outcome = await _email.SendMessageAsync(row.Email, mail.Subject, mail.Html, UpdatesTag, mail.Text,
                UpdateHeaders(token), ct).ConfigureAwait(false);

            if (outcome.Accepted)
                accepted++;
            else if (outcome.AddressRefused && await EndRefusedAsync(row, outcome).ConfigureAwait(false))
                removed++;
            else
                failed++;
        }

        return new EmailUpdatesSendResult(recipients.Count, accepted, removed, failed);
    }

    /// <summary>
    /// The automated-mail headers plus one-click unsubscribe (RFC 8058): mail clients show their own
    /// unsubscribe button and POST to the API with the token, without opening a page.
    /// </summary>
    private static IReadOnlyDictionary<string, string> UpdateHeaders(string token)
        => new Dictionary<string, string>(EmailService.AutomatedHeaders)
        {
            ["List-Unsubscribe"] = $"<{Constants.ApiEmailUpdatesUnsubscribeUrl(token)}>",
            ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click",
        };

    /// <summary>
    /// Ends the subscription of an address the provider refused. A row that changed since it was read is
    /// ended only while it is still confirmed for that address: a new address the person entered stays.
    /// </summary>
    private async Task<bool> EndRefusedAsync(EmailUpdateSubscription sent, EmailSendOutcome outcome)
    {
        try
        {
            var row = sent;
            for (var attempt = 0; attempt < CasAttempts; attempt++)
            {
                if (await TryEndAsync(row, UtcNow).ConfigureAwait(false))
                {
                    _logger.LogWarning("E-mail updates: the provider refuses the address of {ObjectId} in tenant {TenantId} ({Status}, {Reason}); subscription ended",
                        sent.ObjectId, sent.TenantId, outcome.Status, outcome.RejectReason ?? "n/a");
                    return true;
                }

                var current = await _repo.GetAsync(sent.TenantId, sent.ObjectId).ConfigureAwait(false);
                if (current is not { Status: Status.Confirmed } || current.Email != sent.Email)
                    return false;
                row = current;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "E-mail updates: ending the subscription of a refused address failed; the next update mail tries again");
        }
        return false;
    }

    // ── Shared ───────────────────────────────────────────────────────────────

    private const string ChangedMessage = "The subscription changed at the same time. Try again.";

    internal static EmailUpdatesStatusResponse ToStatus(EmailUpdateSubscription? row, DateTime nowUtc)
        => row == null || !EmailUpdateRules.IsLive(row, nowUtc)
            ? new EmailUpdatesStatusResponse { Status = Status.None }
            : new EmailUpdatesStatusResponse
            {
                Status = row.Status,
                Email = row.Email,
                WhatsNew = row.WhatsNew,
                Announcements = row.Announcements,
                ConfirmedUtc = row.Status == Status.Confirmed ? row.ConfirmedUtc : null,
            };

    /// <summary>
    /// The address as stored and compared: trimmed, the domain in lower case (DNS ignores case; the
    /// local part stays as typed). Null unless it is one plain address the platform may send to.
    /// </summary>
    internal static string? NormalizeEmail(string? raw)
    {
        var trimmed = raw?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || TenantConfigValidation.ValidateEmailAddress(trimmed) != null)
            return null;
        var at = trimmed.LastIndexOf('@');
        return trimmed[..(at + 1)] + trimmed[(at + 1)..].ToLowerInvariant();
    }

    /// <summary>
    /// Takes address, code and token off the row. While its confirmation-mail window is open a rest
    /// with only the counter stays (status none), else the row goes; the lookup rows go after it.
    /// </summary>
    private async Task<bool> TryEndAsync(EmailUpdateSubscription row, DateTime nowUtc)
    {
        var window = EmailUpdateRules.Window(row, nowUtc);
        var written = window.Count > 0
            ? await _repo.TryReplaceAsync(new EmailUpdateSubscription
            {
                TenantId = row.TenantId,
                ObjectId = row.ObjectId,
                Status = Status.None,
                ConfirmMailsInWindow = window.Count,
                ConfirmWindowStartUtc = window.StartUtc,
                ETag = row.ETag,
            }).ConfigureAwait(false)
            : await _repo.TryDeleteAsync(row).ConfigureAwait(false);
        if (!written)
            return false;

        if (row.ConfirmCodeHash != null)
            await DeleteLookupQuietlyAsync(EmailUpdateLookupKind.Confirm, row.ConfirmCodeHash).ConfigureAwait(false);
        if (row.UnsubscribeToken != null)
            await DeleteLookupQuietlyAsync(EmailUpdateLookupKind.Unsubscribe, SecretHash.Of(row.UnsubscribeToken)).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// The refusal names the wait; it says the last link still works only while one does (a pending request whose
    /// link has not run out), never after a cancel, an expiry or a confirmation used it up.
    /// </summary>
    private async Task<EmailUpdatesResult<EmailUpdatesStatusResponse>> LimitedAsync(EmailUpdatesCaller caller, DateTime windowStartUtc, DateTime nowUtc, bool linkOut)
    {
        var wait = windowStartUtc.AddHours(Constants.EmailUpdates.ConfirmationWindowHours) - nowUtc;
        var hours = Math.Max(1, (int)Math.Ceiling(wait.TotalHours));
        _logger.LogWarning("E-mail updates: confirmation-mail limit reached for {Upn} (tenant {TenantId})", caller.Upn, caller.HomeTenantId);

        // The first refusal per instance and hour becomes an ops event; the rest stay in the Warning trace.
        if (!_cache.TryGetValue(LimitedEventCacheKey, out _))
        {
            _cache.Set(LimitedEventCacheKey, true, LimitedEventWindow);
            try
            {
                await _opsEvents.RecordEmailUpdatesConfirmationLimitedAsync(caller.HomeTenantId, caller.Upn,
                    Constants.EmailUpdates.MaxConfirmationMails, Constants.EmailUpdates.ConfirmationWindowHours).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Recording the EmailUpdatesConfirmationLimited ops event failed");
            }
        }

        return EmailUpdatesResult<EmailUpdatesStatusResponse>.Fail(EmailUpdatesError.Limited,
            $"You've asked for three confirmation e-mails in the last 24 hours. You can ask for another in about {hours} {(hours == 1 ? "hour" : "hours")}"
                + (linkOut ? "; the last link we sent still works." : "."),
            retryAfterSeconds: Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)));
    }

    private static EmailUpdateLookup Lookup(EmailUpdateLookupKind kind, string secretHash, EmailUpdateSubscription row, DateTime nowUtc)
        => new() { Kind = kind, SecretHash = secretHash, TenantId = row.TenantId, ObjectId = row.ObjectId, CreatedUtc = nowUtc };

    /// <summary>After the row is written a lookup that stays behind points at nothing; the maintenance sweep removes it.</summary>
    private async Task DeleteLookupQuietlyAsync(EmailUpdateLookupKind kind, string secretHash)
    {
        try
        {
            await _repo.DeleteLookupAsync(kind, secretHash).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "E-mail updates: deleting a {Kind} lookup row failed; the maintenance sweep removes it", kind);
        }
    }
}
