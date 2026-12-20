using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Text;
using AutopilotMonitor.Shared.Pagination;
using AutopilotMonitor.Functions.Helpers;

namespace AutopilotMonitor.Functions.Pagination
{
    /// <summary>
    /// Pure helpers for the <c>GET /api/sessions/{sessionId}/events</c> pagination
    /// surface. Kept pure so they can be unit-tested without standing up the
    /// Functions HTTP runtime.
    /// </summary>
    public static class SessionEventsPagination
    {
        public const int DefaultPageSize = 200;

        /// <summary>
        /// Fingerprint binding tokens to <c>(tenantId, sessionId)</c> and the filters. Unset filters add nothing,
        /// so an unfiltered walk keeps the fingerprint it always had.
        /// </summary>
        public static string Fingerprint(
            string tenantId, string sessionId, string? eventType = null, string? severity = null, string? source = null) =>
            ContinuationToken.ComputeFingerprint(new[]
            {
                new KeyValuePair<string, string?>("tenantId", tenantId),
                new KeyValuePair<string, string?>("sessionId", sessionId),
                new KeyValuePair<string, string?>("eventType", eventType),
                new KeyValuePair<string, string?>("severity", severity),
                new KeyValuePair<string, string?>("source", source),
            });

        /// <summary>
        /// Result of <see cref="ParseQuery"/>. <c>PageSize</c> is null when the
        /// request did not opt in to pagination — the function then returns the
        /// full event list, no <c>nextLink</c> (legacy behavior).
        /// </summary>
        public sealed class Parsed
        {
            public int? PageSize { get; init; }
            public string? Continuation { get; init; }
            public string? Error { get; init; }
        }

        /// <summary>
        /// Parses <c>pageSize</c> + <c>continuation</c> from the URL query.
        /// Tolerant: missing pageSize means "unpaginated"; invalid pageSize is
        /// surfaced as <see cref="Parsed.Error"/> for the caller to 400 on.
        /// </summary>
        public static Parsed ParseQuery(NameValueCollection? query)
        {
            if (query == null)
            {
                return new Parsed { PageSize = null, Continuation = null };
            }

            var rawPageSize = query["pageSize"];
            var rawContinuation = query["continuation"];

            if (!QueryParams.TryPageSize(rawPageSize, out var pageSize, out var pageSizeError))
                return new Parsed { Error = pageSizeError };

            // continuation without pageSize is meaningless — silently drop it
            // rather than 400, so a caller that toggles pageSize off does not get
            // a confusing rejection on the leftover token.
            var continuation = pageSize.HasValue && !string.IsNullOrEmpty(rawContinuation)
                ? rawContinuation
                : null;

            return new Parsed { PageSize = pageSize, Continuation = continuation };
        }

        /// <summary>
        /// Validates a wire token and decodes its inner token: the store token of an unfiltered walk, the
        /// <see cref="ScanCursor"/> of a filtered one (whose pages are filled by a scan; a filtered token of the
        /// pagination before is refused as <c>legacy_cursor</c>).
        /// </summary>
        public static bool TryAcceptContinuation(
            string raw,
            string tenantId,
            string sessionId,
            string? eventType,
            string? severity,
            string? source,
            out string azureToken,
            out string? rejectReason)
        {
            var fp = Fingerprint(tenantId, sessionId, eventType, severity, source);
            return IsFiltered(eventType, severity, source)
                ? ScanCursor.TryAcceptContinuation(raw, tenantId, fp, out azureToken, out rejectReason)
                : ContinuationToken.TryDecode(raw, tenantId, fp, out azureToken, out rejectReason);
        }

        public static bool IsFiltered(string? eventType, string? severity, string? source)
            => !string.IsNullOrEmpty(eventType) || !string.IsNullOrEmpty(severity) || !string.IsNullOrEmpty(source);

        /// <summary>
        /// Builds the absolute(-on-host) <c>nextLink</c> URL the AI/UI should
        /// follow. Caller passes the tenantId the continuation was bound to so
        /// follow-up pages can re-bind to the same tenant — critical for GA
        /// cross-tenant reads where the JWT tenant differs from the session's
        /// actual tenant.
        /// </summary>
        public static string BuildNextLink(
            string sessionId,
            int pageSize,
            string wireContinuation,
            string? tenantId,
            IEnumerable<KeyValuePair<string, string?>>? extras = null)
        {
            var sb = new StringBuilder();
            sb.Append("/api/sessions/").Append(sessionId).Append("/events");
            sb.Append("?pageSize=").Append(pageSize.ToString(CultureInfo.InvariantCulture));
            sb.Append("&continuation=").Append(System.Uri.EscapeDataString(wireContinuation));
            if (!string.IsNullOrEmpty(tenantId))
            {
                sb.Append("&tenantId=").Append(System.Uri.EscapeDataString(tenantId));
            }
            if (extras != null)
            {
                foreach (var kv in extras)
                {
                    if (string.IsNullOrEmpty(kv.Key) || string.IsNullOrEmpty(kv.Value)) continue;
                    sb.Append('&').Append(System.Uri.EscapeDataString(kv.Key))
                      .Append('=').Append(System.Uri.EscapeDataString(kv.Value!));
                }
            }
            return sb.ToString();
        }
    }
}
