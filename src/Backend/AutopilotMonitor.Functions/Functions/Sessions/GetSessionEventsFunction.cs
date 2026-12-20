using System.Net;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Pagination;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Pagination;
using Microsoft.ApplicationInsights;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Sessions
{
    public class GetSessionEventsFunction
    {
        private readonly ILogger<GetSessionEventsFunction> _logger;
        private readonly ISessionRepository _sessionRepo;
        private readonly TelemetryClient _telemetry;

        public GetSessionEventsFunction(
            ILogger<GetSessionEventsFunction> logger,
            ISessionRepository sessionRepo,
            TelemetryClient telemetry)
        {
            _logger = logger;
            _sessionRepo = sessionRepo;
            _telemetry = telemetry;
        }

        /// <summary>
        /// The timeline filters as one predicate: event type exact (ignoring case), severity exact (an
        /// unparsable value filters nothing), source as a case-insensitive substring. Unset filters match all.
        /// </summary>
        internal static Func<EnrollmentEvent, bool> EventFilter(string? eventType, string? severity, string? source)
        {
            EventSeverity? wantSeverity = null;
            if (!string.IsNullOrEmpty(severity)
                && Enum.TryParse<EventSeverity>(severity, ignoreCase: true, out var parsed))
            {
                wantSeverity = parsed;
            }

            return e =>
                (string.IsNullOrEmpty(eventType) || string.Equals(e.EventType, eventType, StringComparison.OrdinalIgnoreCase))
                && (!wantSeverity.HasValue || e.Severity == wantSeverity.Value)
                && (string.IsNullOrEmpty(source)
                    || (e.Source != null && e.Source.IndexOf(source, StringComparison.OrdinalIgnoreCase) >= 0));
        }

        [Function("GetSessionEvents")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "sessions/{sessionId}/events")] HttpRequestData req,
            string sessionId)
        {
            if (string.IsNullOrEmpty(sessionId))
            {
                return await req.BadRequestAsync("SessionId is required");
            }

            var sessionPrefix = $"[Session: {sessionId.Substring(0, Math.Min(8, sessionId.Length))}]";
            var query = req.Query;
            var pagination = SessionEventsPagination.ParseQuery(query);
            if (pagination.Error != null)
            {
                return await req.BadRequestAsync(pagination.Error);
            }

            _logger.LogInformation(
                "{Prefix} GetSessionEvents: Fetching events (pageSize={PageSize}, hasContinuation={HasContinuation})",
                sessionPrefix, pagination.PageSize?.ToString() ?? "all", pagination.Continuation != null);

            try
            {
                // Authentication + MemberRead authorization enforced by PolicyEnforcementMiddleware
                // Cross-tenant access check handled by middleware (TargetTenantId)
                var requestCtx = req.GetRequestContext();
                var tenantIdQueryParam = query["tenantId"];

                // Optional server-side filters (post-fetch). Previously these lived in the MCP
                // tool layer, which made count and nextLink semantics inconsistent (filter →
                // count: 0 + nextLink "more ahead" was confusing). Centralizing here keeps
                // count and nextLink coherent for every consumer.
                var filterEventType = query["eventType"];
                var filterSeverity = query["severity"];
                var filterSource = query["source"];
                var filterFields = query["fields"];
                var hasFilters = SessionEventsPagination.IsFiltered(filterEventType, filterSeverity, filterSource);
                var keep = EventFilter(filterEventType, filterSeverity, filterSource);

                if (pagination.PageSize == null)
                {
                    // Legacy unpaginated path — full list, no nextLink. Global-scope callers
                    // resolve the session's owning tenant UPFRONT (point-read) — the former
                    // "events.Count == 0 → cross-partition scan" retry conflated "session lives
                    // elsewhere" with "session genuinely has no events" and paid a full
                    // SessionsIndex scan for every empty result.
                    var unpaginatedTenantId = await requestCtx.ResolveSessionScopeAsync(_sessionRepo, sessionId);
                    var events = await _sessionRepo.GetSessionEventsAsync(unpaginatedTenantId, sessionId);

                    var filtered = hasFilters ? events.Where(keep).ToList() : events;

                    // Skip error-code enrichment when the projection drops Data (enrichment only
                    // writes into Data) — pure work avoidance for lean fields= queries.
                    if (EventFieldProjection.WantsData(filterFields))
                        ErrorCodeEnricher.EnrichEvents(filtered, _logger);

                    return await req.OkAsync(new GetSessionEventsResponse
                    {
                        Success = true,
                        SessionId = sessionId,
                        Count = filtered.Count,
                        Events = EventFieldProjection.Project(filtered, filterFields),
                    });
                }

                // Paginated path. Continuation token binds (tenantId, sessionId), so the
                // tenantId on every page must match the tenant the token was issued for.
                //
                // For a global-scope caller (GA or read-only GlobalReader) cross-tenant, the nextLink we
                // emit echoes that tenant back as ?tenantId=, so follow-up pages can re-bind to it. On
                // page 1, if no tenantId was passed yet, we resolve it from the session lookup.
                //
                // For non-global callers, ?tenantId= in the URL is ignored — middleware-bound JWT
                // tenant is authoritative; we must never let a query param override it.
                var effectiveTenantId = requestCtx.TargetTenantId;

                if (requestCtx.HasGlobalScope)
                {
                    if (!string.IsNullOrEmpty(tenantIdQueryParam))
                    {
                        // Caller passed an explicit tenantId — including via the
                        // nextLink we emitted on a prior page. Cheap-path: trust it,
                        // skip the storage probe.
                        effectiveTenantId = tenantIdQueryParam;
                    }
                    else
                    {
                        // No tenantId in URL. Resolve it from the session lookup
                        // *on every page*, not just page 1, so external callers
                        // that strip nextLink down to the bare continuation token
                        // (older MCP clients, deployed agents) still validate.
                        // The lookup is one point-read on SessionTenantLookup —
                        // negligible compared to the events page fetch itself.
                        effectiveTenantId = await requestCtx.ResolveSessionScopeAsync(_sessionRepo, sessionId);
                    }
                }

                string? azureToken = null;
                if (pagination.Continuation != null)
                {
                    if (!SessionEventsPagination.TryAcceptContinuation(
                            pagination.Continuation, effectiveTenantId, sessionId,
                            filterEventType, filterSeverity, filterSource, out azureToken, out var reason))
                    {
                        _logger.LogWarning(
                            "{Prefix} GetSessionEvents: continuation rejected ({Reason})",
                            sessionPrefix, reason);
                        return await req.BadRequestAsync($"Invalid continuation token ({reason}). Restart pagination from the first page.");
                    }
                }

                // A filtered walk fills its page from as many store pages as it takes; an unfiltered
                // one is the store page itself.
                var page = hasFilters
                    ? await _sessionRepo.GetSessionEventsScanPageAsync(
                        effectiveTenantId, sessionId, keep, pagination.PageSize.Value, azureToken)
                    : await _sessionRepo.GetSessionEventsPageAsync(
                        effectiveTenantId, sessionId, pagination.PageSize.Value, azureToken);
                ScanPageTelemetry.TrackPartial(
                    _telemetry, "/api/sessions/{sessionId}/events", "session-events", pagination.PageSize.Value,
                    freeText: false, page);
                var pageItems = page.Items;

                if (EventFieldProjection.WantsData(filterFields))
                    ErrorCodeEnricher.EnrichEvents(pageItems, _logger);

                string? nextLink = null;
                if (!string.IsNullOrEmpty(page.NextRawToken))
                {
                    // Filters are echoed onto the nextLink so the client doesn't have to
                    // re-supply them when continuing pagination. Both BuildNextLink and the
                    // client (MCP, UI) round-trip these via the continuation URL verbatim.
                    var extras = new List<KeyValuePair<string, string?>>(4);
                    if (!string.IsNullOrEmpty(filterEventType))
                        extras.Add(new KeyValuePair<string, string?>("eventType", filterEventType));
                    if (!string.IsNullOrEmpty(filterSeverity))
                        extras.Add(new KeyValuePair<string, string?>("severity", filterSeverity));
                    if (!string.IsNullOrEmpty(filterSource))
                        extras.Add(new KeyValuePair<string, string?>("source", filterSource));
                    if (!string.IsNullOrEmpty(filterFields))
                        extras.Add(new KeyValuePair<string, string?>("fields", filterFields));

                    var fp = SessionEventsPagination.Fingerprint(
                        effectiveTenantId, sessionId, filterEventType, filterSeverity, filterSource);
                    var wireToken = ContinuationToken.Encode(page.NextRawToken!, effectiveTenantId, fp);
                    nextLink = SessionEventsPagination.BuildNextLink(
                        sessionId, pagination.PageSize.Value, wireToken, effectiveTenantId,
                        extras: extras.Count > 0 ? extras : null);
                }

                return await req.OkAsync(new GetSessionEventsResponse
                {
                    Success = true,
                    SessionId = sessionId,
                    Count = pageItems.Count,
                    Events = EventFieldProjection.Project(pageItems, filterFields),
                    NextLink = nextLink,
                    Partial = page.Partial ? true : null,
                });
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, $"Get events for session '{sessionId}'");
            }
        }
    }
}
