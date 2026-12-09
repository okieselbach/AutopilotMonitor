using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Shared;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services;

/// <summary>What Microsoft Entra says when asked which tenant the domain of a sign-in name belongs to.</summary>
public enum EntraDomainOwnerAnswer
{
    /// <summary>No usable answer. The default value, so a result nobody filled in never binds.</summary>
    NoAnswer = 0,

    /// <summary>Entra names the tenant.</summary>
    Tenant,

    /// <summary>Entra knows no tenant for the domain, or the name has no domain it could be asked about.</summary>
    NoTenant,
}

/// <summary>
/// The answer of <see cref="IEntraDomainOwnerLookup"/>. Only the three factories build one, so a tenant id is
/// present exactly when Entra named a tenant.
/// </summary>
public readonly record struct EntraDomainOwner
{
    private EntraDomainOwner(EntraDomainOwnerAnswer answer, string? tenantId, string? reason)
    {
        Answer = answer;
        TenantId = tenantId;
        Reason = reason;
    }

    public EntraDomainOwnerAnswer Answer { get; }

    /// <summary>The tenant id as a lowercase GUID; set exactly when <see cref="Answer"/> is <see cref="EntraDomainOwnerAnswer.Tenant"/>.</summary>
    public string? TenantId { get; }

    /// <summary>Why there is no tenant or no answer, for the log.</summary>
    public string? Reason { get; }

    public static EntraDomainOwner Of(Guid tenantId) => new(EntraDomainOwnerAnswer.Tenant, tenantId.ToString("D"), null);

    public static EntraDomainOwner None(string reason) => new(EntraDomainOwnerAnswer.NoTenant, null, reason);

    public static EntraDomainOwner Unanswered(string reason) => new(EntraDomainOwnerAnswer.NoAnswer, null, reason);

    /// <summary>True only when Entra names exactly this tenant.</summary>
    public bool Names(string? tenantId)
        => Answer == EntraDomainOwnerAnswer.Tenant && string.Equals(TenantId, tenantId, StringComparison.OrdinalIgnoreCase);
}

public interface IEntraDomainOwnerLookup
{
    /// <summary>
    /// The tenant Microsoft Entra names for the domain of <paramref name="upn"/>. Never throws: a timeout, an
    /// error status or an unusable document come back as <see cref="EntraDomainOwnerAnswer.NoAnswer"/>.
    /// </summary>
    Task<EntraDomainOwner> LookupAsync(string? upn);

    /// <summary>
    /// The tenant Microsoft Entra names for <paramref name="domain"/> itself, with the rules and the answers of
    /// <see cref="LookupAsync"/>.
    /// </summary>
    Task<EntraDomainOwner> LookupDomainAsync(string? domain);
}

/// <summary>
/// Asks Microsoft Entra which tenant a sign-in name belongs to. A member's sign-in name ends in a domain
/// verified in its tenant, a domain is verified in one tenant only, and the discovery document Entra publishes
/// for a domain carries that tenant's id in its <c>issuer</c>. This is the one source for the home tenant of an
/// identity binding: a name in a token never says whose name it is.
/// </summary>
public sealed class EntraDomainOwnerLookup : IEntraDomainOwnerLookup
{
    /// <summary>One attempt within this budget; a slow answer is no answer.</summary>
    internal static readonly TimeSpan DefaultBudget = TimeSpan.FromSeconds(3);

    private const int MaxDomainLength = 253;
    private const int MaxLabelLength = 63;
    private const int GuidLength = 36;
    private const string IssuerSuffix = "/v2.0";
    private static readonly string IssuerPrefix = Constants.EntraLoginBaseUrl + "/";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<EntraDomainOwnerLookup> _logger;
    private readonly TimeSpan _budget;

    public EntraDomainOwnerLookup(IHttpClientFactory httpClientFactory, ILogger<EntraDomainOwnerLookup> logger)
        : this(httpClientFactory, logger, DefaultBudget)
    {
    }

    internal EntraDomainOwnerLookup(IHttpClientFactory httpClientFactory, ILogger<EntraDomainOwnerLookup> logger, TimeSpan budget)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _budget = budget;
    }

    public Task<EntraDomainOwner> LookupAsync(string? upn)
        => DomainOf(upn) is { } domain
            ? AskAsync(domain)
            : Task.FromResult(EntraDomainOwner.None("the name has no DNS domain"));

    public Task<EntraDomainOwner> LookupDomainAsync(string? domain)
        => DnsName(domain) is { } name
            ? AskAsync(name)
            : Task.FromResult(EntraDomainOwner.None("the name is no DNS domain"));

    // The domain lands in the URL path: only a name that passed DnsName gets here.
    private async Task<EntraDomainOwner> AskAsync(string domain)
    {
        using var budget = new CancellationTokenSource(_budget);
        var owner = await EntraDiscoveryDocument
            .ReadAsync(_httpClientFactory, domain, Read, EntraDomainOwner.Unanswered, budget.Token).ConfigureAwait(false);

        if (owner.Answer == EntraDomainOwnerAnswer.NoAnswer)
            _logger.LogWarning("[EntraDomainOwner] No answer for the domain {Domain}: {Reason}", domain, owner.Reason);
        return owner;
    }

    /// <summary>
    /// The lowercase domain of a sign-in name when it is a DNS name (<see cref="DnsName"/>), else null: exactly one
    /// <c>@</c> with text before it.
    /// </summary>
    internal static string? DomainOf(string? upn)
    {
        if (upn == null)
            return null;

        var at = upn.IndexOf('@');
        return at > 0 && at == upn.LastIndexOf('@') ? DnsName(upn[(at + 1)..]) : null;
    }

    /// <summary>
    /// <paramref name="domain"/> lowercase when it is a DNS name, else null: at least two labels of ASCII letters,
    /// digits and hyphens, each 1 to 63 characters, 253 in all. The two-label rule also keeps <c>common</c>,
    /// <c>organizations</c>, <c>consumers</c> and a bare tenant id out of the request path.
    /// </summary>
    internal static string? DnsName(string? domain)
    {
        if (domain == null || domain.Length > MaxDomainLength)
            return null;

        var labels = domain.Split('.');
        return labels.Length >= 2 && labels.All(IsLabel) ? domain.ToLowerInvariant() : null;
    }

    private static bool IsLabel(string label)
        => label.Length is >= 1 and <= MaxLabelLength && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    /// <summary>
    /// Entra's answer for a domain. A 400 naming AADSTS90002 or AADSTS900023 says there is no such tenant; any
    /// other error status says nothing. Throws <see cref="System.Text.Json.JsonException"/> for a document that
    /// is no readable JSON object.
    /// </summary>
    internal static EntraDomainOwner Read(int statusCode, string? body)
    {
        if (!EntraDiscoveryDocument.IsDocument(statusCode))
        {
            var refusal = EntraTokenRejection.Parse(statusCode, body);
            return statusCode == 400 && (refusal.IsTenantNotFound || refusal.IsTenantNameInvalid)
                ? EntraDomainOwner.None(refusal.Summary)
                : EntraDomainOwner.Unanswered(refusal.Summary);
        }

        return UpstreamJson.ParseObjectOrNull(body) is { } document
            ? ReadIssuer(UpstreamJson.GetString(document, "issuer"))
            : EntraDomainOwner.Unanswered("the metadata is empty");
    }

    /// <summary>
    /// Only <c>https://login.microsoftonline.com/{tenant id}/v2.0</c>, to the letter, names a tenant. The same
    /// shape on another host is a tenant of a national cloud, whose tokens this API does not accept: no tenant.
    /// Anything else is no answer, the <c>{tenantid}</c> placeholder of the multi-tenant endpoints included.
    /// </summary>
    internal static EntraDomainOwner ReadIssuer(string? issuer)
    {
        if (issuer == null)
            return EntraDomainOwner.Unanswered("the metadata carries no issuer");
        if (TenantOf(issuer, IssuerPrefix) is { } tenantId)
            return EntraDomainOwner.Of(tenantId);

        return Uri.TryCreate(issuer, UriKind.Absolute, out var uri) && TenantOf(issuer, $"https://{uri.Host}/") != null
            ? EntraDomainOwner.None("the tenant lives in another Microsoft cloud")
            : EntraDomainOwner.Unanswered("the issuer names no tenant");
    }

    private static Guid? TenantOf(string issuer, string prefix)
        => issuer.Length == prefix.Length + GuidLength + IssuerSuffix.Length
           && issuer.StartsWith(prefix, StringComparison.Ordinal)
           && issuer.EndsWith(IssuerSuffix, StringComparison.Ordinal)
           && Guid.TryParseExact(issuer.AsSpan(prefix.Length, GuidLength), "D", out var tenantId)
            ? tenantId
            : null;
}
