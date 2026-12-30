using System;
using System.Collections.Generic;

namespace AutopilotMonitor.Shared.Models
{
    // Declaration order == wire order.

    /// <summary>
    /// Response of <c>GET global/metrics/offboarded-tenants</c>: every completed tenant offboarding, from the audit
    /// trail that outlives the tenant's data. Whether a tenant signed up again is not part of it: the caller tells
    /// that from the tenants that exist. Operator-only (Global Admin and Global Reader).
    /// </summary>
    public class GetOffboardedTenantsResponse : IApiResponse
    {
        /// <summary>One entry per offboarding, oldest first; a tenant that left twice has two.</summary>
        public IReadOnlyList<OffboardedTenantItem> Offboardings { get; set; } = default!;
    }

    /// <summary>One completed offboarding.</summary>
    public class OffboardedTenantItem
    {
        public string TenantId { get; set; } = string.Empty;
        /// <summary>The tenant's domain when it left; empty when its configuration held none.</summary>
        public string DomainName { get; set; } = string.Empty;
        /// <summary>When the offboarding was started (UTC).</summary>
        public DateTime OffboardedAt { get; set; }
        /// <summary>Sessions the tenant still had when it left. Sessions its retention had deleted before are not counted.</summary>
        public int Sessions { get; set; }
        /// <summary>Whether the tenant ever enrolled a device; true with 0 sessions when all of them had aged out.</summary>
        public bool Enrolled { get; set; }
    }
}
