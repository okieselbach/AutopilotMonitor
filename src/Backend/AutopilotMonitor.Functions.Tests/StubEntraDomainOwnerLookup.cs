using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Scripted answers of Microsoft Entra to "which tenant does the domain of this name belong to". A domain nobody
/// scripted is one Entra knows no tenant for, as for a name without a DNS domain; the rule under test is the real
/// one in <see cref="AdminIdentityResolver"/>.
/// </summary>
internal sealed class StubEntraDomainOwnerLookup : IEntraDomainOwnerLookup
{
    private readonly Dictionary<string, EntraDomainOwner> _answers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The names asked about, in call order.</summary>
    public List<string?> Asked { get; } = new();

    /// <summary>Entra names <paramref name="tenantId"/> for <paramref name="domain"/>.</summary>
    public StubEntraDomainOwnerLookup Owns(string domain, string tenantId)
        => Answers(domain, EntraDomainOwner.Of(Guid.Parse(tenantId)));

    public StubEntraDomainOwnerLookup Answers(string domain, EntraDomainOwner owner)
    {
        _answers[domain] = owner;
        return this;
    }

    /// <summary>Entra gives no answer for <paramref name="domain"/>.</summary>
    public StubEntraDomainOwnerLookup Unanswered(string domain) => Answers(domain, EntraDomainOwner.Unanswered("timed out"));

    public Task<EntraDomainOwner> LookupAsync(string? upn)
    {
        lock (Asked)
            Asked.Add(upn);
        return Answer(EntraDomainOwnerLookup.DomainOf(upn));
    }

    public Task<EntraDomainOwner> LookupDomainAsync(string? domain)
    {
        lock (Asked)
            Asked.Add(domain);
        return Answer(EntraDomainOwnerLookup.DnsName(domain));
    }

    private Task<EntraDomainOwner> Answer(string? domain)
        => Task.FromResult(domain != null && _answers.TryGetValue(domain, out var owner)
            ? owner
            : EntraDomainOwner.None("HTTP 400 AADSTS90002"));

    /// <summary>The real resolver over these answers, with the given sign-in history (none by default).</summary>
    public AdminIdentityResolver Resolver(IEnumerable<UserSignInIdentity>? signIns = null, ILogger<AdminIdentityResolver>? logger = null)
    {
        var metrics = new Mock<IMetricsRepository>();
        metrics.Setup(m => m.GetSignInIdentitiesByUpnAsync(It.IsAny<string>()))
            .ReturnsAsync((signIns ?? Array.Empty<UserSignInIdentity>()).ToList());
        return new AdminIdentityResolver(metrics.Object, this, logger ?? NullLogger<AdminIdentityResolver>.Instance);
    }
}
