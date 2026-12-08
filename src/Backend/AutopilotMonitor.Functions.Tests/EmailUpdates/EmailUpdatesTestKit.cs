using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.EmailUpdates;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.EmailUpdates;

/// <summary>
/// The e-mail updates service over an in-memory repository with storage semantics (ETags, insert-only
/// add, conditional replace and delete) and a real <see cref="EmailService"/> posting to a stub of the
/// provider, so a test reads the code and token out of the mail exactly as a person would.
/// </summary>
internal sealed class EmailUpdatesHarness
{
    public const string HomeTenant = "11111111-1111-1111-1111-111111111111";
    public const string AnnaOid = "aaaaaaaa-0000-0000-0000-000000000001";
    public static readonly EmailUpdatesCaller Anna = new(HomeTenant, AnnaOid, "anna@contoso.invalid");
    public static readonly DateTimeOffset Start = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);

    public EmailUpdatesHarness()
    {
        Clock = new MutableClock(Start);
        OpsEvents.Setup(o => o.RecordEmailUpdatesConfirmationLimitedAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>()))
            .Returns(Task.CompletedTask);
        Sut = new EmailUpdatesService(Repo, Provider.CreateEmailService(), OpsEvents.Object, Cache,
            NullLogger<EmailUpdatesService>.Instance, Clock);
        Maintenance = new EmailUpdatesMaintenance(Repo, NullLogger<EmailUpdatesMaintenance>.Instance, Clock);
    }

    public FakeEmailUpdateRepository Repo { get; } = new();
    public MailProviderStub Provider { get; } = new();
    public Mock<OpsEventService> OpsEvents { get; } = new(null!, null!, null!) { CallBase = false };
    public MemoryCache Cache { get; } = new(new MemoryCacheOptions());
    public MutableClock Clock { get; }
    public EmailUpdatesService Sut { get; }
    public EmailUpdatesMaintenance Maintenance { get; }

    public DateTime Now => Clock.GetUtcNow().UtcDateTime;

    public static EmailUpdatesSubscribeRequest Request(string email = "anna@contoso.invalid", bool whatsNew = true,
        bool announcements = true, bool resend = false)
        => new() { Email = email, WhatsNew = whatsNew, Announcements = announcements, Resend = resend };

    /// <summary>Subscribe and return the code of the confirmation mail that went out.</summary>
    public async Task<string> SubscribeAsync(EmailUpdatesSubscribeRequest? request = null, EmailUpdatesCaller? caller = null)
    {
        var sent = Provider.Sent.Count;
        var result = await Sut.SubscribeAsync(caller ?? Anna, request ?? Request());
        Assert.True(result.Ok, $"subscribe failed: {result.Error} {result.Message}");
        Assert.Equal(sent + 1, Provider.Sent.Count);
        return Provider.Sent[^1].ConfirmCode;
    }

    /// <summary>Subscribe and confirm; returns the row's unsubscribe token, as an update mail would carry it.</summary>
    public async Task<string> SubscribeConfirmedAsync(EmailUpdatesSubscribeRequest? request = null)
    {
        var code = await SubscribeAsync(request);
        var confirmed = await Sut.ConfirmAsync(code);
        Assert.True(confirmed.Ok, $"confirm failed: {confirmed.Error}");
        return Repo.Row(HomeTenant, AnnaOid)!.UnsubscribeToken!;
    }
}

internal sealed class MutableClock : TimeProvider
{
    public MutableClock(DateTimeOffset now) => Now = now;
    public DateTimeOffset Now { get; set; }
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan by) => Now += by;
}

/// <summary>The provider's send endpoint: records every message and answers "sent" unless told to reject.</summary>
internal sealed class MailProviderStub : HttpMessageHandler
{
    public List<SentMail> Sent { get; } = new();

    /// <summary>The status the next messages get: "sent", or "rejected" (as a hard bounce).</summary>
    public string Status { get; set; } = "sent";

    /// <summary>The answer for one address, over <see cref="Status"/>: a status word and its reject reason.</summary>
    public Dictionary<string, (string Status, string? Reason)> Answers { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The HTTP status of the provider's reply; anything but 200 carries no result.</summary>
    public HttpStatusCode HttpStatus { get; set; } = HttpStatusCode.OK;

    public EmailService CreateEmailService(string apiKey = "test-key")
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [EmailService.ApiKeyConfigKey] = apiKey,
            ["Email:Endpoint"] = "https://mail.example.invalid/send",
        }).Build();
        var templates = new EmailTemplateService(Mock.Of<IConfigRepository>(), new MemoryCache(new MemoryCacheOptions()),
            NullLogger<EmailTemplateService>.Instance);
        return new EmailService(new HttpClient(this, disposeHandler: false), config, templates, NullLogger<EmailService>.Instance);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        var message = doc.RootElement.GetProperty("message");
        var to = message.GetProperty("to")[0].GetProperty("email").GetString()!;
        Sent.Add(new SentMail(
            to,
            message.GetProperty("subject").GetString()!,
            message.GetProperty("html").GetString()!,
            message.GetProperty("text").GetString()!,
            message.GetProperty("tags")[0].GetString()!,
            message.TryGetProperty("headers", out var headers)
                ? headers.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!)
                : new Dictionary<string, string>()));

        if (HttpStatus != HttpStatusCode.OK)
            return new HttpResponseMessage(HttpStatus) { Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json") };

        var (status, reason) = Answers.TryGetValue(to, out var answer) ? answer
            : Status == "sent" ? ("sent", null) : ("rejected", "hard-bounce");
        var body = JsonSerializer.Serialize(new[] { new Dictionary<string, string?>
        {
            ["email"] = to,
            ["status"] = status,
            ["reject_reason"] = reason,
            ["_id"] = $"id{Sent.Count}",
        } });
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
    }
}

internal sealed record SentMail(string To, string Subject, string Html, string Text, string Tag, IReadOnlyDictionary<string, string> Headers)
{
    /// <summary>The token of the one-click unsubscribe header (List-Unsubscribe: &lt;…/unsubscribe?t=&lt;token&gt;&gt;).</summary>
    public string HeaderToken => Regex.Match(Headers["List-Unsubscribe"], @"^<https://[^>]+/api/notifications/email-updates/unsubscribe\?t=([A-Za-z0-9_-]{22})>$") is { Success: true } m
        ? m.Groups[1].Value
        : throw new InvalidOperationException("The mail carries no one-click unsubscribe header: " + Headers["List-Unsubscribe"]);

    /// <summary>The token of the unsubscribe link in the text part (…/updates/unsubscribe/#t=&lt;token&gt;).</summary>
    public string FooterToken => Regex.Match(Text, @"\nUnsubscribe: https://[^\s]+/updates/unsubscribe/#t=([A-Za-z0-9_-]{22})\n") is { Success: true } m
        ? m.Groups[1].Value
        : throw new InvalidOperationException("The mail carries no unsubscribe link:\n" + Text);

    /// <summary>The code of the confirmation link in the text part (…/updates/confirm/#c=&lt;code&gt;).</summary>
    public string ConfirmCode => Regex.Match(Text, @"/updates/confirm/#c=([A-Za-z0-9_-]{22})\b") is { Success: true } m
        ? m.Groups[1].Value
        : throw new InvalidOperationException("The mail carries no confirmation link:\n" + Text);
}

/// <summary>
/// In-memory <see cref="IEmailUpdateSubscriptionRepository"/> with the table's semantics: every write
/// bumps the row's ETag, add is insert-only, replace and delete are conditional on the ETag read, and a
/// replace stores the whole row (cleared fields are gone). <see cref="BeforeWrite"/> lets a test change
/// the stored row between a read and a write, the way a concurrent request would.
/// </summary>
internal sealed class FakeEmailUpdateRepository : IEmailUpdateSubscriptionRepository
{
    private readonly Dictionary<(string, string), (EmailUpdateSubscription Row, int Version)> _rows = new();
    private readonly Dictionary<(EmailUpdateLookupKind, string), EmailUpdateLookup> _lookups = new();
    private int _version;

    /// <summary>Runs once before the next conditional write (add, replace, delete), then clears itself.</summary>
    public Action<FakeEmailUpdateRepository>? BeforeWrite { get; set; }

    public int LookupReads { get; private set; }
    public bool FailRowScan { get; set; }
    public bool FailLookupScan { get; set; }

    public IReadOnlyCollection<EmailUpdateLookup> Lookups => _lookups.Values;
    public IReadOnlyCollection<EmailUpdateSubscription> Rows => _rows.Values.Select(v => Copy(v.Row, v.Version)).ToList();

    public EmailUpdateSubscription? Row(string tenantId, string objectId)
        => _rows.TryGetValue(Key(tenantId, objectId), out var v) ? Copy(v.Row, v.Version) : null;

    public EmailUpdateLookup? Lookup(EmailUpdateLookupKind kind, string hash)
        => _lookups.TryGetValue((kind, hash), out var l) ? l : null;

    /// <summary>Puts a row as storage would hold it, bypassing the service (seeding and concurrent writers).</summary>
    public void Seed(EmailUpdateSubscription row) => _rows[Key(row.TenantId, row.ObjectId)] = (Copy(row, 0), ++_version);

    public void SeedLookup(EmailUpdateLookup lookup) => _lookups[(lookup.Kind, lookup.SecretHash)] = lookup;

    public Task<EmailUpdateSubscription?> GetAsync(string tenantId, string objectId) => Task.FromResult(Row(tenantId, objectId));

    public Task<bool> TryAddAsync(EmailUpdateSubscription subscription)
    {
        RunBeforeWrite();
        var key = Key(subscription.TenantId, subscription.ObjectId);
        if (_rows.ContainsKey(key))
            return Task.FromResult(false);
        _rows[key] = (Copy(subscription, 0), ++_version);
        return Task.FromResult(true);
    }

    public Task<bool> TryReplaceAsync(EmailUpdateSubscription subscription)
    {
        if (string.IsNullOrEmpty(subscription.ETag))
            throw new ArgumentException("A conditional write needs the ETag the row was read with.");
        RunBeforeWrite();
        var key = Key(subscription.TenantId, subscription.ObjectId);
        if (!_rows.TryGetValue(key, out var stored) || stored.Version.ToString() != subscription.ETag)
            return Task.FromResult(false);
        _rows[key] = (Copy(subscription, 0), ++_version);
        return Task.FromResult(true);
    }

    public Task<bool> TryDeleteAsync(EmailUpdateSubscription subscription)
    {
        if (string.IsNullOrEmpty(subscription.ETag))
            throw new ArgumentException("A conditional write needs the ETag the row was read with.");
        RunBeforeWrite();
        var key = Key(subscription.TenantId, subscription.ObjectId);
        if (!_rows.TryGetValue(key, out var stored) || stored.Version.ToString() != subscription.ETag)
            return Task.FromResult(false);
        _rows.Remove(key);
        return Task.FromResult(true);
    }

    public Task<EmailUpdateLookup?> GetLookupAsync(EmailUpdateLookupKind kind, string secretHash)
    {
        LookupReads++;
        return Task.FromResult(Lookup(kind, secretHash));
    }

    public Task PutLookupAsync(EmailUpdateLookup lookup)
    {
        _lookups[(lookup.Kind, lookup.SecretHash)] = lookup;
        return Task.CompletedTask;
    }

    public Task DeleteLookupAsync(EmailUpdateLookupKind kind, string secretHash)
    {
        _lookups.Remove((kind, secretHash));
        return Task.CompletedTask;
    }

    public Task<List<EmailUpdateSubscription>> GetAllAsync()
        => FailRowScan ? throw new InvalidOperationException("storage down") : Task.FromResult(Rows.ToList());

    public Task<List<EmailUpdateLookup>> GetAllLookupsAsync()
        => FailLookupScan ? throw new InvalidOperationException("storage down") : Task.FromResult(_lookups.Values.ToList());

    private void RunBeforeWrite()
    {
        var hook = BeforeWrite;
        BeforeWrite = null;
        hook?.Invoke(this);
    }

    private static (string, string) Key(string tenantId, string objectId) => (tenantId.ToLowerInvariant(), objectId.ToLowerInvariant());

    private static EmailUpdateSubscription Copy(EmailUpdateSubscription s, int version) => new()
    {
        TenantId = s.TenantId.ToLowerInvariant(),
        ObjectId = s.ObjectId.ToLowerInvariant(),
        Status = s.Status,
        Email = s.Email,
        WhatsNew = s.WhatsNew,
        Announcements = s.Announcements,
        ConfirmCodeHash = s.ConfirmCodeHash,
        ConfirmExpiresUtc = s.ConfirmExpiresUtc,
        ConfirmMailsInWindow = s.ConfirmMailsInWindow,
        ConfirmWindowStartUtc = s.ConfirmWindowStartUtc,
        RequestedUtc = s.RequestedUtc,
        ConfirmedUtc = s.ConfirmedUtc,
        UnsubscribeToken = s.UnsubscribeToken,
        ETag = version == 0 ? null : version.ToString(),
    };
}
