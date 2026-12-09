using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Services;

/// <summary>
/// The domains the platform's own data shows for a tenant, for the operator's tenant editor: the sign-up domain, the
/// domains of portal users' sign-in names and the tenant domains of the Autopilot profiles its devices reported, each
/// asked of Microsoft Entra. Never the tenant's complete list: that would need a read of the tenant's directory, which
/// the platform does not do.
/// </summary>
public sealed class TenantDomainListService
{
    /// <summary>Device records read at most per request, so a large tenant's partition stays one bounded read.</summary>
    internal const int MaxDeviceRecords = 2000;

    private const string InitialDomainSuffix = ".onmicrosoft.com";

    private readonly TenantConfigurationService _configs;
    private readonly IMetricsRepository _metrics;
    private readonly IAdminRepository _admins;
    private readonly ISessionRepository _sessions;
    private readonly IEntraDomainOwnerLookup _entra;

    public TenantDomainListService(
        TenantConfigurationService configs,
        IMetricsRepository metrics,
        IAdminRepository admins,
        ISessionRepository sessions,
        IEntraDomainOwnerLookup entra)
    {
        _configs = configs;
        _metrics = metrics;
        _admins = admins;
        _sessions = sessions;
        _entra = entra;
    }

    public async Task<TenantDomainsResponse> GetAsync(string tenantId, CancellationToken ct = default)
    {
        tenantId = tenantId.ToLowerInvariant();
        var config = _configs.GetConfigurationIfExistsAsync(tenantId);
        var signIns = _metrics.GetSignInUpnsAsync(tenantId);
        var members = _admins.GetTenantMembersAsync(tenantId);
        var devices = _sessions.GetAutopilotProfileTenantDomainsAsync(tenantId, MaxDeviceRecords, ct);
        await Task.WhenAll(config, signIns, members, devices).ConfigureAwait(false);

        var seen = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        Add(seen, EntraDomainOwnerLookup.DnsName((await config.ConfigureAwait(false))?.DomainName), TenantDomainSources.SignUp);
        foreach (var upn in (await signIns.ConfigureAwait(false)).Concat((await members.ConfigureAwait(false)).Select(m => m.Upn)))
            Add(seen, EntraDomainOwnerLookup.DomainOf(upn), TenantDomainSources.PortalUser);
        var (deviceDomains, recordsRead, capped) = await devices.ConfigureAwait(false);
        foreach (var domain in deviceDomains)
            Add(seen, EntraDomainOwnerLookup.DnsName(domain), TenantDomainSources.AutopilotProfile);

        var names = seen.Keys.ToList();
        var answers = await Task.WhenAll(names.Select(_entra.LookupDomainAsync)).ConfigureAwait(false);
        return new TenantDomainsResponse
        {
            TenantId = tenantId,
            Domains = Order(names.Select((name, i) => new TenantDomainItem
            {
                Domain = name,
                Sources = TenantDomainSources.All.Where(seen[name].Contains).ToList(),
                Entra = EntraAnswer(answers[i], tenantId),
            })),
            DeviceRecordsRead = recordsRead,
            DeviceRecordsCapped = capped,
        };
    }

    private static void Add(Dictionary<string, HashSet<string>> seen, string? domain, string source)
    {
        if (domain == null)
            return;
        if (!seen.TryGetValue(domain, out var sources))
            seen[domain] = sources = new HashSet<string>(StringComparer.Ordinal);
        sources.Add(source);
    }

    internal static string EntraAnswer(EntraDomainOwner owner, string tenantId) => owner.Answer switch
    {
        EntraDomainOwnerAnswer.Tenant => owner.Names(tenantId) ? TenantDomainEntraAnswers.ThisTenant : TenantDomainEntraAnswers.OtherTenant,
        EntraDomainOwnerAnswer.NoTenant => TenantDomainEntraAnswers.NoTenant,
        _ => TenantDomainEntraAnswers.NoAnswer,
    };

    /// <summary>
    /// Domains Entra does not deny to the tenant first, among them the <c>onmicrosoft.com</c> ones, then alphabetical;
    /// a domain Entra names another tenant or no tenant for last, in the same order.
    /// </summary>
    internal static List<TenantDomainItem> Order(IEnumerable<TenantDomainItem> items)
        => items
            .OrderBy(i => i.Entra is TenantDomainEntraAnswers.OtherTenant or TenantDomainEntraAnswers.NoTenant ? 1 : 0)
            .ThenBy(i => i.Domain.EndsWith(InitialDomainSuffix, StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(i => i.Domain, StringComparer.Ordinal)
            .ToList();
}
