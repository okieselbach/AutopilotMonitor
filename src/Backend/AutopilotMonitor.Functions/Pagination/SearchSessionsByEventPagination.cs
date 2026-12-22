using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Text;
using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Shared.Pagination;

namespace AutopilotMonitor.Functions.Pagination
{
    /// <summary>
    /// Pure helpers for <c>/api/search/sessions-by-event</c> +
    /// <c>/api/global/search/sessions-by-event</c>. Same paged
    /// EventTypeIndex walk as <see cref="QueryRawEventsPagination"/>, but
    /// returns sessions (not events) — so it gets its own scope tag in the
    /// fingerprint to keep tokens non-fungible across the two endpoints.
    /// </summary>
    public static class SearchSessionsByEventPagination
    {
        public const int DefaultPageSize = 50;

        public static string Fingerprint(
            string scope,
            string callerTenantId,
            string? filterTenantId,
            string eventType,
            DateTime? startedAfter = null,
            DateTime? startedBefore = null)
        {
            return ContinuationToken.ComputeFingerprint(new[]
            {
                new KeyValuePair<string, string?>("scope", scope),
                new KeyValuePair<string, string?>("tenantId", callerTenantId),
                new KeyValuePair<string, string?>("filterTenantId", filterTenantId),
                new KeyValuePair<string, string?>("eventType", eventType),
                new KeyValuePair<string, string?>("startedAfter", startedAfter?.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string?>("startedBefore", startedBefore?.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)),
            });
        }

        public static PageQuery ParsePagination(NameValueCollection? query) => PageQuery.Parse(query, DefaultPageSize);

        /// <summary>
        /// True for a search without a tenant inside a start window. It merges the tenants' partitions newest first,
        /// so its continuation is a merge watermark, not a <see cref="ScanCursor"/>.
        /// </summary>
        public static bool MergesTenants(string? tenantId, DateTime? startedAfter, DateTime? startedBefore)
            => string.IsNullOrEmpty(tenantId) && (startedAfter.HasValue || startedBefore.HasValue);

        /// <summary>
        /// Verifies a wire continuation and hands back its store cursor: the <see cref="ScanCursor"/>, or the merge
        /// watermark of a search that <paramref name="mergesTenants"/>. Any other token is refused as <c>legacy_cursor</c>.
        /// </summary>
        public static bool TryAcceptContinuation(
            string raw,
            string scope,
            string callerTenantId,
            string? filterTenantId,
            string eventType,
            DateTime? startedAfter,
            DateTime? startedBefore,
            bool mergesTenants,
            out string azureToken,
            out string? rejectReason)
        {
            var fingerprint = Fingerprint(scope, callerTenantId, filterTenantId, eventType, startedAfter, startedBefore);
            if (!mergesTenants)
                return ScanCursor.TryAcceptContinuation(raw, callerTenantId, fingerprint, out azureToken, out rejectReason);

            if (!ContinuationToken.TryDecode(raw, callerTenantId, fingerprint, out azureToken, out rejectReason)) return false;
            if (PerPartitionFanOutMerge.DecodeWatermark(azureToken) != null) return true;
            azureToken = string.Empty;
            rejectReason = "legacy_cursor";
            return false;
        }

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

            // Echo every filter param the caller sent (eventType, start window, filter tenantId)
            // so the bookmark is self-contained. Drop pagination-owned + legacy keys.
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
