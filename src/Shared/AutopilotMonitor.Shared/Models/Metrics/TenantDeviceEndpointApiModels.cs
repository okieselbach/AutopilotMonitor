using System;
using System.Collections.Generic;

namespace AutopilotMonitor.Shared.Models
{
    // Declaration order == wire order.

    /// <summary>
    /// Response of <c>GET global/metrics/tenant-device-endpoints</c>: for every tenant, each backend address
    /// its devices reported to, when that last happened and when a device last arrived there because its
    /// preferred address did not work. Operator-only (Global Admin and Global Reader).
    /// </summary>
    public class GetTenantDeviceEndpointsResponse : IApiResponse
    {
        /// <summary>One entry per tenant and address.</summary>
        public IReadOnlyList<TenantDeviceEndpointItem> Endpoints { get; set; } = default!;
    }

    /// <summary>
    /// One backend address the devices of a tenant reported to. The server keeps the entry from what it
    /// sees itself: the host a request arrived at. Only the agent version and the fallback reason are words
    /// of the device.
    /// </summary>
    public class TenantDeviceEndpointItem
    {
        public string TenantId { get; set; } = string.Empty;
        /// <summary>Host name of the address, lower case.</summary>
        public string Host { get; set; } = string.Empty;
        /// <summary>
        /// When a device of the tenant last registered a session at this address, or last uploaded the
        /// notice that it moved here (UTC).
        /// </summary>
        public DateTime LastSeenAt { get; set; }
        /// <summary>Agent version of that device; absent when it named none.</summary>
        public string? LastAgentVersion { get; set; }
        /// <summary>
        /// When a device last arrived at this address because its preferred address did not work (UTC).
        /// Absent when that never happened. A run in which no address answered at start is not counted:
        /// it says nothing about the preferred address.
        /// </summary>
        public DateTime? LastFallbackAt { get; set; }
        /// <summary>Why that device left its preferred address: a word of the EndpointFallbackReason class, open set.</summary>
        public string? LastFallbackReason { get; set; }
    }
}
