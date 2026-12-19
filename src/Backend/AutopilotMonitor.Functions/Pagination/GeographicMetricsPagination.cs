using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Pagination;

namespace AutopilotMonitor.Functions.Pagination
{
    /// <summary>
    /// Opt-in paging for <c>GET /api/metrics/geographic</c> and <c>GET /api/global/metrics/geographic</c>.
    /// The location list is aggregated in memory on every call, so a page is an offset into its
    /// order (session count descending, then location key). The signed token carries that offset
    /// and <see cref="Cursor.AsOf"/>, the instant every page's window ends at. Without
    /// <c>pageSize</c> a route answers the whole list as before (the portal map).
    /// </summary>
    /// <remarks>
    /// A paged window is <c>[AsOf - days, AsOf)</c> on StartedAt, so a session that starts while
    /// the caller pages moves no location across a page boundary. Two cases stay outside that
    /// guarantee: a session registered late with an earlier start (the registration clamp allows
    /// up to 7 days back) can still shift a row, and a session whose agent clock runs ahead of
    /// AsOf is in no page, while the unpaged answer (window end now + 1 day) includes it.
    /// </remarks>
    public static class GeographicMetricsPagination
    {
        public const string TenantBasePath = "/api/metrics/geographic";
        public const string GlobalBasePath = "/api/global/metrics/geographic";

        public sealed class Parsed
        {
            public int Days { get; init; }

            /// <summary>country, region or city; any other value reads as city, as the aggregation always did.</summary>
            public string GroupBy { get; init; } = "city";

            /// <summary>Global route only: the tenant the caller narrows to (a filter, not a scope).</summary>
            public string? FilterTenantId { get; init; }

            /// <summary>Null on the unpaged request.</summary>
            public int? PageSize { get; init; }

            public string? Continuation { get; init; }
            public string? Error { get; init; }
        }

        /// <summary>Where a page starts: the offset into the ordered locations and the pinned window end.</summary>
        public readonly record struct Cursor(int Offset, DateTime AsOf);

        public static Parsed ParseQuery(NameValueCollection query, bool global)
        {
            if (!QueryParams.TryPageSize(query["pageSize"], out var pageSize, out var error))
                return new Parsed { Error = error };

            var tenantId = query["tenantId"];
            var continuation = query["continuation"];
            return new Parsed
            {
                Days = QueryParams.Int(query["days"], @default: 30, min: 1, max: 365),
                GroupBy = NormalizeGroupBy(query["groupBy"]),
                FilterTenantId = global && !string.IsNullOrWhiteSpace(tenantId) ? tenantId : null,
                PageSize = pageSize,
                // A continuation without pageSize is meaningless and dropped (DateWindowPagination does the same).
                Continuation = pageSize.HasValue && !string.IsNullOrEmpty(continuation) ? continuation : null,
            };
        }

        /// <summary>
        /// The cursor of this request: the first page starts at offset 0 and pins <paramref name="now"/>;
        /// a follow-up page decodes the token, which must match the caller's tenant and the request's filters.
        /// </summary>
        public static bool TryResolveCursor(
            Parsed parsed, string callerTenantId, bool global, DateTime now, out Cursor cursor, out string? rejectReason)
        {
            cursor = new Cursor(0, now);
            rejectReason = null;
            if (parsed.Continuation == null) return true;

            if (!ContinuationToken.TryDecode(parsed.Continuation, callerTenantId, Fingerprint(parsed, callerTenantId, global), out var raw, out rejectReason))
                return false;

            try
            {
                var payload = JsonSerializer.Deserialize<CursorPayload>(raw);
                if (payload != null && payload.O >= 0)
                {
                    cursor = new Cursor(payload.O, new DateTime(payload.A, DateTimeKind.Utc));
                    return true;
                }
            }
            catch (JsonException) { }
            catch (ArgumentOutOfRangeException) { }

            rejectReason = "malformed_cursor";
            return false;
        }

        /// <summary>
        /// The StartedAt window: a paged request ends at the pinned <see cref="Cursor.AsOf"/>; the
        /// unpaged request keeps its end one day ahead, for agent clocks that run ahead of the server.
        /// </summary>
        public static (DateTime Start, DateTime End) Window(Parsed parsed, Cursor cursor) =>
            (cursor.AsOf.AddDays(-parsed.Days), parsed.PageSize.HasValue ? cursor.AsOf : cursor.AsOf.AddDays(1));

        /// <summary>
        /// Cuts a paged answer to its page; the unpaged answer stays whole. Cloud PC rows (one per
        /// Azure region, few) ride on the first page only; every page keeps the totals and the global
        /// averages its rows are compared with.
        /// </summary>
        public static void ApplyPage(GeographicMetricsResponse result, Parsed parsed, string callerTenantId, bool global, Cursor cursor)
        {
            if (parsed.PageSize is not int pageSize) return;

            var total = result.Locations.Count;
            result.Locations = result.Locations.Skip(cursor.Offset).Take(pageSize).ToList();
            if (cursor.Offset > 0) result.CloudPcLocations = new List<LocationMetrics>();
            result.TotalLocations = total;

            var next = cursor.Offset + result.Locations.Count;
            result.NextLink = next < total
                ? BuildNextLink(parsed, global, EncodeContinuation(parsed, callerTenantId, global, new Cursor(next, cursor.AsOf)))
                : null;
        }

        public static string Fingerprint(Parsed parsed, string callerTenantId, bool global) =>
            ContinuationToken.ComputeFingerprint(new[]
            {
                new KeyValuePair<string, string?>("scope", global ? "global-geographic-metrics" : "geographic-metrics"),
                new KeyValuePair<string, string?>("tenantId", callerTenantId),
                new KeyValuePair<string, string?>("filterTenantId", parsed.FilterTenantId),
                new KeyValuePair<string, string?>("days", parsed.Days.ToString(CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string?>("groupBy", parsed.GroupBy),
            });

        internal static string EncodeContinuation(Parsed parsed, string callerTenantId, bool global, Cursor next) =>
            ContinuationToken.Encode(
                JsonSerializer.Serialize(new CursorPayload { O = next.Offset, A = next.AsOf.Ticks }),
                callerTenantId,
                Fingerprint(parsed, callerTenantId, global));

        internal static string BuildNextLink(Parsed parsed, bool global, string wireContinuation)
        {
            var sb = new StringBuilder(global ? GlobalBasePath : TenantBasePath);
            sb.Append("?pageSize=").Append(parsed.PageSize!.Value.ToString(CultureInfo.InvariantCulture));
            sb.Append("&continuation=").Append(Uri.EscapeDataString(wireContinuation));
            sb.Append("&days=").Append(parsed.Days.ToString(CultureInfo.InvariantCulture));
            sb.Append("&groupBy=").Append(parsed.GroupBy);
            if (parsed.FilterTenantId != null)
                sb.Append("&tenantId=").Append(Uri.EscapeDataString(parsed.FilterTenantId));
            return sb.ToString();
        }

        private static string NormalizeGroupBy(string? raw) => raw?.ToLowerInvariant() switch
        {
            "country" => "country",
            "region" => "region",
            _ => "city",
        };

        /// <summary>Token payload: O = offset, A = AsOf in UTC ticks (exact, so every page shares one window end).</summary>
        private sealed class CursorPayload
        {
            public int O { get; set; }
            public long A { get; set; }
        }
    }
}
