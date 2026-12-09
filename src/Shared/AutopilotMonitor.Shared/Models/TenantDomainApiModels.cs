using System.Collections.Generic;

namespace AutopilotMonitor.Shared.Models
{
    // Declaration order == wire order.

    /// <summary>Where the platform saw a domain of a tenant (<see cref="TenantDomainItem.Sources"/>).</summary>
    public static class TenantDomainSources
    {
        /// <summary>The domain stored when the tenant signed up (<c>TenantConfiguration.DomainName</c>).</summary>
        public const string SignUp = "sign_up";

        /// <summary>The domain of a portal user's sign-in name: a sign-in of the retained history or a member row.</summary>
        public const string PortalUser = "portal_user";

        /// <summary>The tenant domain of the Autopilot profile a device of the tenant reported.</summary>
        public const string AutopilotProfile = "autopilot_profile";

        public static readonly string[] All = { SignUp, PortalUser, AutopilotProfile };
    }

    /// <summary>What Microsoft Entra answered when asked which tenant a domain belongs to (<see cref="TenantDomainItem.Entra"/>).</summary>
    public static class TenantDomainEntraAnswers
    {
        /// <summary>Entra names this tenant.</summary>
        public const string ThisTenant = "this_tenant";

        /// <summary>Entra names another tenant: the domain moved, or it never was this tenant's.</summary>
        public const string OtherTenant = "other_tenant";

        /// <summary>Entra knows no tenant for the domain: it was removed from every tenant.</summary>
        public const string NoTenant = "no_tenant";

        /// <summary>Entra gave no usable answer in time; the domain is unconfirmed.</summary>
        public const string NoAnswer = "no_answer";

        public static readonly string[] All = { ThisTenant, OtherTenant, NoTenant, NoAnswer };
    }

    /// <summary>
    /// Response of GET global/tenants/{tenantId}/domains: the domains the platform's own data shows for a tenant,
    /// each checked against Microsoft Entra. Never the tenant's complete list: a domain nobody signed in with and no
    /// device reported is missing.
    /// </summary>
    public class TenantDomainsResponse : IApiResponse
    {
        public string TenantId { get; set; } = default!;

        /// <summary>
        /// Domains Entra does not deny to this tenant first, the <c>onmicrosoft.com</c> ones at their top, then the
        /// rest alphabetically; domains Entra names another tenant or no tenant for come last.
        /// </summary>
        public IReadOnlyList<TenantDomainItem> Domains { get; set; } = default!;

        /// <summary>Device records (one per session) whose Autopilot profile was read.</summary>
        public int DeviceRecordsRead { get; set; }

        /// <summary>True when the read stopped at its limit, so a domain only older devices reported can be missing.</summary>
        public bool DeviceRecordsCapped { get; set; }
    }

    /// <summary>One domain of <see cref="TenantDomainsResponse"/>.</summary>
    public class TenantDomainItem
    {
        /// <summary>The domain, lowercase.</summary>
        public string Domain { get; set; } = default!;

        /// <summary>Where it was seen (<see cref="TenantDomainSources"/>), in that vocabulary's order.</summary>
        public IReadOnlyList<string> Sources { get; set; } = default!;

        /// <summary>Entra's answer for it (<see cref="TenantDomainEntraAnswers"/>).</summary>
        public string Entra { get; set; } = default!;
    }
}
