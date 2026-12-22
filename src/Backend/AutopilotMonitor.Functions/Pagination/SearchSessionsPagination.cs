using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Text;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Pagination;

namespace AutopilotMonitor.Functions.Pagination
{
    /// <summary>
    /// Pure helpers for <c>/api/search/sessions</c> + <c>/api/global/search/sessions</c>.
    /// Continuation tokens bind the caller's tenantId, the endpoint scope, and a
    /// canonical fingerprint of the full filter — flipping any filter param
    /// (status, manufacturer, hardware filters, ...) invalidates the token, so a
    /// cursor produced by the scan path can't be replayed into the device-snapshot
    /// path or vice-versa.
    /// </summary>
    public static class SearchSessionsPagination
    {
        public const int DefaultPageSize = 50;

        public static string Fingerprint(string scope, string callerTenantId, string? filterTenantId, SessionSearchFilter filter)
        {
            // Canonicalize the filter into a flat KV set the shared
            // ContinuationToken hasher already understands. "path" is derived
            // from filter.HasDeviceSnapshotFilters so a token can't bleed
            // between the two query backends.
            var pairs = new List<KeyValuePair<string, string?>>
            {
                new KeyValuePair<string, string?>("scope", scope),
                new KeyValuePair<string, string?>("tenantId", callerTenantId),
                new KeyValuePair<string, string?>("filterTenantId", filterTenantId),
                new KeyValuePair<string, string?>("path", filter.HasDeviceSnapshotFilters ? "snapshot" : "scan"),
                new KeyValuePair<string, string?>("status", filter.Status),
                new KeyValuePair<string, string?>("serialNumber", filter.SerialNumber),
                new KeyValuePair<string, string?>("agentVersion", filter.AgentVersion),
                new KeyValuePair<string, string?>("imeAgentVersion", filter.ImeAgentVersion),
                new KeyValuePair<string, string?>("agentVersionPrefix", filter.AgentVersionPrefix),
                new KeyValuePair<string, string?>("imeAgentVersionPrefix", filter.ImeAgentVersionPrefix),
                new KeyValuePair<string, string?>("deviceName", filter.DeviceName),
                new KeyValuePair<string, string?>("manufacturer", filter.Manufacturer),
                new KeyValuePair<string, string?>("model", filter.Model),
                new KeyValuePair<string, string?>("osBuild", filter.OsBuild),
                new KeyValuePair<string, string?>("enrollmentType", filter.EnrollmentType),
                new KeyValuePair<string, string?>("isPreProvisioned", filter.IsPreProvisioned?.ToString()),
                new KeyValuePair<string, string?>("isHybridJoin", filter.IsHybridJoin?.ToString()),
                new KeyValuePair<string, string?>("isSelfDeployingProfile", filter.IsSelfDeployingProfile?.ToString()),
                new KeyValuePair<string, string?>("isCloudPc", filter.IsCloudPc?.ToString()),
                new KeyValuePair<string, string?>("geoCountry", filter.GeoCountry),
                new KeyValuePair<string, string?>("startedAfter", filter.StartedAfter?.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string?>("startedBefore", filter.StartedBefore?.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string?>("rebootCountMin", filter.RebootCountMin?.ToString(CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string?>("rebootCountMax", filter.RebootCountMax?.ToString(CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string?>("connectionType", filter.ConnectionType),
                new KeyValuePair<string, string?>("groupTag", filter.GroupTag),
                new KeyValuePair<string, string?>("deviceEndpoint", filter.DeviceEndpoint),
                new KeyValuePair<string, string?>("q", filter.Q),
            };
            if (filter.DeviceProperties != null)
            {
                foreach (var kv in filter.DeviceProperties.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    pairs.Add(new KeyValuePair<string, string?>($"prop.{kv.Key}", kv.Value));
                }
            }
            return ContinuationToken.ComputeFingerprint(pairs);
        }

        public static PageQuery ParsePagination(NameValueCollection? query) => PageQuery.Parse(query, DefaultPageSize);

        /// <summary>
        /// True for a search that merges the tenants newest first: without a tenant, over the session index. The
        /// device-snapshot rows carry no start time to merge by, and free text matches so few rows that merging
        /// would ask every tenant again for each thousand rows of a walk through all of them.
        /// </summary>
        public static bool MergesTenants(string? tenantId, SessionSearchFilter filter)
            => string.IsNullOrEmpty(tenantId) && !filter.HasDeviceSnapshotFilters && string.IsNullOrEmpty(filter.Q);

        /// <summary>
        /// Verifies a wire continuation and hands back its <see cref="ScanCursor"/> (every search path fills
        /// its pages by a scan); a token of the pagination before is refused as <c>legacy_cursor</c>.
        /// </summary>
        public static bool TryAcceptContinuation(
            string raw,
            string scope,
            string callerTenantId,
            string? filterTenantId,
            SessionSearchFilter filter,
            bool mergesTenants,
            out string azureToken,
            out string? rejectReason)
            => ScanCursor.TryAcceptContinuation(
                raw, callerTenantId, Fingerprint(scope, callerTenantId, filterTenantId, filter), out azureToken, out rejectReason, mergesTenants);

        public static string BuildNextLink(
            string basePath,
            int pageSize,
            string wireContinuation,
            NameValueCollection originalQuery)
        {
            var sb = new StringBuilder(basePath);
            sb.Append('?');
            sb.Append("pageSize=").Append(pageSize.ToString(CultureInfo.InvariantCulture));
            sb.Append("&continuation=").Append(System.Uri.EscapeDataString(wireContinuation));

            // Echo back every filter param the caller sent so they don't have
            // to track it in their bookmark — drop pageSize/continuation/limit
            // (the new contract owns these).
            foreach (string? key in originalQuery.AllKeys)
            {
                if (string.IsNullOrEmpty(key)) continue;
                if (string.Equals(key, "pageSize", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(key, "continuation", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(key, "limit", StringComparison.OrdinalIgnoreCase)) continue;
                var value = originalQuery[key];
                if (string.IsNullOrEmpty(value)) continue;
                sb.Append('&').Append(System.Uri.EscapeDataString(key!)).Append('=').Append(System.Uri.EscapeDataString(value!));
            }
            return sb.ToString();
        }
    }
}
