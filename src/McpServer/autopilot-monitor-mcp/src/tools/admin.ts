import { McpServer } from '@modelcontextprotocol/server';
import { z } from 'zod';
import { ApiError, apiFetch, buildQuery, DEFAULT_FIRST_PAGE_SIZE, effectivePageSize, enforceDelegatedTenant, enforceDelegatedTenantForPage, followNextLink, getCallerUpnDomain, getDelegatedTenantIds, getHomeTenantId, pageSizeForCall, pickGlobalOrTenantPath, scanWithTimeoutFallback, jsonBody } from '../client.js';
import { withToolTelemetry } from '../telemetry.js';
import { getResourceContent, withEventTypeNote, RESOURCE_NAMES } from '../resource-catalog.js';
import { READ_ONLY, READ_ONLY_OPEN, MUTATING, MAX_RESULT_SIZE_CHARS, LEAN_RAW_EVENT_FIELDS, LEAN_RAW_EVENT_OMISSION, leanFieldSelection, toolResultText, SessionIdSchema, TenantGuidSchema, ObjectIdSchema, tenantIdDescription, pageSizeDescription, CONTINUATION_DESCRIPTION, ContinuationSchema, daysDescription } from './shared.js';
import { toolError } from './error-handler.js';
import { API_BASE_URL } from '../config.js';
import { collectDeploymentState } from '../deployment-state.js';

/**
 * The tools registered ONLY for a real Global Admin (`strictGa`), by name. Static on purpose: the
 * per-request registration below only runs for callers who pass the gate, so a non-GA request could
 * never discover the set at runtime — yet that request is exactly the one the assume-breach probe
 * (ga-tool-probe.ts) must classify. tools-catalog-order.test.ts pins this set against the registered
 * catalog difference (GA minus Global Reader), so a new `if (strictGa)` site cannot drift from it.
 */
export const GA_STRICT_TOOL_NAMES: ReadonlySet<string> = new Set([
  'annotate_session',
  'list_tables',
  'query_table',
  'query_backend_logs',
  'get_tenant_config',
  'get_tenant_config_schema',
  'update_tenant_config',
  'list_tenant_config_backups',
  'revert_tenant_config',
  'review_rule_submission',
  'reseed_rules_from_github',
  'delete_rule_submission',
  'run_maintenance',
  'session_data',
]);

/** session_data actions; export and import are to follow under the same tool. */
const SESSION_DATA_ACTIONS = ['copy'] as const;

/**
 * Backend deadline of session_data: the copy reads the whole source session, writes it and reads it back. The largest
 * sessions run to about 9,000 rows, written in batches; the 30 s default leaves no headroom for a cold instance.
 */
const SESSION_DATA_TIMEOUT_MS = 120_000;

/** Default first-page size of get_fleet_overview's session list (a fleet snapshot, not a sweep). */
const FLEET_OVERVIEW_PAGE_SIZE = 25;

/**
 * query_raw_events rows per page when the projection carries DataJson. Measured over 30 days of
 * tool telemetry: with the payload a row is p50 0.6 KB, p90 3.3 KB, outliers 21-29 KB. Against the
 * tool's 250 KB cap (MAX_RESULT_SIZE_CHARS.events) the default keeps a p90 page (165 KB) under it
 * and the ceiling keeps a p50 page (60 KB; live 2026-09-10: 100 app_install_failed rows = 193 KB)
 * under it; a p90 page at the ceiling (330 KB) and the outliers are the hard cap's job
 * (toolResultText names the exact pageSize that fits). Without DataJson the schema's 1000 stands.
 */
export const RAW_EVENTS_PAYLOAD_PAGE_DEFAULT = 50;
export const RAW_EVENTS_PAYLOAD_PAGE_MAX = 100;

/**
 * Whether the EFFECTIVE projection of a query_raw_events call includes DataJson: an explicit
 * `fields` naming it; a filtered first page without `fields` (full rows by default, see
 * leanFieldSelection); or a nextLink whose echoed `fields` names it — or carries none, which is
 * what a filtered page 1 leaves behind and means full rows on the follow-up as well.
 */
export function rawEventsPayloadIncluded(explicitFields: string | undefined, continuation: string | undefined, targeted: boolean): boolean {
  const names = (list: string) => list.split(',').map((f) => f.trim().toLowerCase());
  if (explicitFields !== undefined) return names(explicitFields).includes('datajson');
  if (continuation?.startsWith('/api/')) {
    const q = continuation.indexOf('?');
    const echoed = q === -1 ? null : new URLSearchParams(continuation.slice(q + 1)).get('fields');
    return echoed === null || names(echoed).includes('datajson');
  }
  return targeted;
}

function assertPayloadPageSize(pageSize: number): void {
  if (pageSize <= RAW_EVENTS_PAYLOAD_PAGE_MAX) return;
  throw new Error(
    `pageSize ${pageSize} exceeds the maximum of ${RAW_EVENTS_PAYLOAD_PAGE_MAX} for a read that includes DataJson: ` +
    'the raw payload carries kilobytes per row, so such a page is bounded by rows × payload, not rows. ' +
    `Re-send with pageSize ≤ ${RAW_EVENTS_PAYLOAD_PAGE_MAX} (an explicit pageSize overrides the value embedded in a ` +
    'nextLink; the cursor stays valid), or pass a fields= projection without DataJson to keep the larger page.',
  );
}

/**
 * Pure: the get_fleet_overview result — the session page plus (first page only) the stats, merged from the
 * two backend responses. Absent keys stay absent (WhenWritingNull on the wire; undefined here) so the
 * payload stays lean. Every managed tenant is always included: the call is charged to the caller's own
 * organization (the budget follows the delegating tenant), so no managed tenant's budget can drop it.
 */
export function buildFleetOverview(
  sessions: SessionListResponse,
  stats: SessionStatsResponse | undefined,
  days: number,
  managedTenants: string[] | undefined,
): Record<string, unknown> {
  return {
    days,
    ...(managedTenants ? { managedTenants } : {}),
    ...(stats ? { stats: stats.stats } : {}),
    count: sessions.count,
    sessions: sessions.sessions,
    ...(sessions.nextLink ? { nextLink: sessions.nextLink } : {}),
  };
}
import { shapeVerdictCalibration } from '../verdict-calibration-shape.js';
import { OVERVIEW_VIEWS, shapeAccount, shapeOrganization, shapeOverview, usageWindow } from '../api-usage-shape.js';
import { TENANT_ACTIVITY_CAPS, TENANT_ACTIVITY_VIEWS, shapeTenantActivity } from '../tenant-activity-shape.js';
import type {
  AgentEfficiencyMetricsResponse,
  AppMetricsResponse,
  AuditLogListResponse,
  CveExposureSummary,
  DeviceJourneyMetricsResponse,
  DiagnosticsDownloadTicketResponse,
  DownloadTicketRequest,
  GeographicLocationSessionsLeanResponse,
  GeographicMetricsResponse,
  GetAllTenantConfigurationsResponse,
  GetDeviceHistoryResponse,
  GetGlobalMcpUsageOverviewResponse,
  GetMcpOrganizationUsageResponse,
  GetMcpUserUsageResponse,
  GetSessionTimeAttributionResponse,
  GetTenantActivityResponse,
  GetTenantConfigFieldsSchemaResponse,
  GetUnmatchedSoftwareResponse,
  GrowthMetricsResponse,
  IngestHealthCheckResponse,
  ListRawTablesResponse,
  ListTenantConfigBackupsResponse,
  LogQueryRequest,
  MaintenanceTasksResponse,
  OpsEventListResponse,
  PatchTenantConfigurationFieldsRequest,
  PeerBenchmarkResponse,
  PlatformAgentMetricsResponse,
  PlatformUsageMetrics,
  QueryBackendLogsResponse,
  QueryRawSessionsResponse,
  QueryRawTableResponse,
  ReseedFromGitHubResponse,
  RevertTenantConfigurationRequest,
  ReviewRuleSubmissionRequest,
  ReviewRuleSubmissionResponse,
  RuleSubmissionDetailResponse,
  RuleSubmissionListResponse,
  SuccessMessageResponse,
  RuleStatsResponse,
  RuleStatsRuleAggregate,
  SessionAnnotationListResponse,
  SessionCopyRequest,
  SessionCopyResponse,
  SessionListResponse,
  SessionReportListResponse,
  SessionStatsResponse,
  SoftwareInventoryResponse,
  TenantConfigPatchOutcomeResponse,
  TenantConfiguration,
  TimeAttributionMetricsResponse,
  TriggerMaintenanceRequest,
  TriggerMaintenanceResponse,
  UpsertSessionAnnotationDeletedResponse,
  UpsertSessionAnnotationRequest,
  UpsertSessionAnnotationResponse,
  VerdictCalibrationResponse,
} from '../generated/wire-types.generated.js';
// Vocabularies as VALUES, generated from the C# constants (see wire-vocabularies.generated.ts).
// Tool enums derive from these — a hand-typed list is what let get_ops_events advertise a
// category vocabulary the backend had outgrown.
import {
  ANNOTATION_LANES,
  ANNOTATION_VERDICTS,
  EVENT_SEVERITIES,
  LOG_SOURCES,
  MAINTENANCE_TASK_NAMES,
  MAINTENANCE_TASK_OUTCOMES,
  OPS_EVENT_CATEGORIES,
  OPS_EVENT_SEVERITIES,
  RULE_SUBMISSION_DECISIONS,
  RULE_SUBMISSION_KINDS,
  RULE_SUBMISSION_STATUSES,
  SESSION_STATUSES,
  TENANT_ACTIVITY_STAGES,
  type ApiErrorCode,
} from '../generated/wire-vocabularies.generated.js';

/** The backend's answer for a caller who does not see the peer benchmark of the tenant. */
const PEER_BENCHMARK_NOT_AVAILABLE: ApiErrorCode = 'PeerBenchmarkNotAvailable';

/**
 * Non-sensitive tenant fields safe to surface to the model. Keep-list (not
 * deny-list) on purpose: /api/config/all returns FULL tenant configs including
 * secrets (Teams/webhook URLs, the diagnostics blob SAS URL, branding image
 * URLs). A keep-list means any future config field — including a new secret —
 * is dropped by default rather than leaking by omission.
 */
export const TENANT_SAFE_FIELDS: ReadonlySet<string> = new Set([
  'tenantId', 'domainName', 'planTier', 'trialExpiresUtc', 'trialConsumed',
  'disabled', 'disabledReason',
  // Withdrew detection-improvement analysis: platform scope leaves the tenant out (DPA purpose 4).
  'detectionImprovementOptOut',
  // Taken out of the peer benchmark: sees no comparison and counts in no other organization's figures.
  'peerBenchmarkExcluded',
  // View only in the peer benchmark: sees its comparison and counts in no other organization's figures.
  'peerBenchmarkViewOnly',
  'onboardedAt', 'onboardedBy', 'dpaVersion', 'lastUpdated', 'dataRetentionDays',
  'dpaAcceptancePending', 'dpaAcceptedBy', 'dpaAcceptedAt',
  'tenantRegionScope', 'tenantRegionSubScope', 'entraTenantNotFoundSince',
]);

/**
 * Normalize the /api/config/all payload (bare array or common envelope) into a
 * list of tenants projected down to TENANT_SAFE_FIELDS. Exported for unit tests
 * — this is the security boundary that keeps tenant secrets out of model context.
 */
export function extractTenantList(data: unknown): Record<string, unknown>[] {
  const rows: unknown[] = Array.isArray(data)
    ? data
    : ((data as { configurations?: unknown[]; tenants?: unknown[] })?.configurations
      ?? (data as { tenants?: unknown[] })?.tenants
      ?? []);
  return rows.map((row) => {
    const projected: Record<string, unknown> = {};
    if (row && typeof row === 'object') {
      for (const [key, value] of Object.entries(row as Record<string, unknown>)) {
        if (TENANT_SAFE_FIELDS.has(key)) projected[key] = value;
      }
    }
    return projected;
  });
}

/**
 * In-tool filtering for list_tenants. Applied AFTER extractTenantList (and, for a
 * delegated caller, AFTER delegatedTenantListView) so it can never widen the
 * security boundary — it only removes rows the caller was already allowed to see.
 *
 * Precedence: an exact `tenantId` wins (case-insensitive equality); otherwise a
 * `query` is a case-insensitive substring match against `domainName` — the only
 * human-readable label in TENANT_SAFE_FIELDS (there is no displayName) — and,
 * forgivingly, against `tenantId` too so a pasted partial GUID resolves. Whitespace
 * is trimmed; a blank filter is a no-op (returns the list unchanged). Pure + testable.
 */
export function filterTenantList(
  tenants: Record<string, unknown>[],
  filter: { tenantId?: string; query?: string },
): Record<string, unknown>[] {
  const tid = filter.tenantId?.trim().toLowerCase();
  if (tid) {
    return tenants.filter((t) => String(t.tenantId ?? '').toLowerCase() === tid);
  }
  const q = filter.query?.trim().toLowerCase();
  if (!q) return tenants;
  return tenants.filter((t) =>
    String(t.domainName ?? '').toLowerCase().includes(q)
    || String(t.tenantId ?? '').toLowerCase().includes(q));
}

/**
 * When list_tenants runs in filter mode it auto-paginates internally so the model
 * gets its answer in ONE tool call. A large page size collapses the current tenant
 * population (a few hundred) into a single backend round-trip; the page budget is a
 * runaway guard, not an expected limit. If the budget is ever hit before the scan
 * drains, the tool flags `truncated` rather than silently dropping matches.
 */
const TENANT_FILTER_PAGE_SIZE = 1000;
const TENANT_FILTER_MAX_PAGES = 10;

/**
 * Delegated (MSP) view of the list_tenants result — the web analog is delegatedScopedTenantList in
 * utils/homeTenantScope.ts. The backend already bounds config/all to the caller's managed subset
 * (GlobalReadOrDelegatedSubset), so the intersect here is defense-in-depth, not the security boundary.
 * The caller's HOME tenant is additionally surfaced (flagged `isHome: true`): it is never in the managed
 * set, so when the backend page did not include it, a minimal entry is synthesized with the caller's UPN
 * domain as the display label (the backend derives DomainName from a member's UPN suffix at onboarding,
 * so the label matches what a real row would say). Synthesis happens only on the FIRST page
 * (`isFirstPage`) so a paginated follow-up cannot duplicate it. Home access is member-based — the entry
 * is advertised unconditionally (the MCP server cannot see tenant membership), and a non-member is simply
 * denied by the backend when actually querying it, so surfacing the id never leaks data.
 * Sorted by domainName (fallback tenantId) for a stable, human-friendly selector order. Pure + testable.
 */
export function delegatedTenantListView(
  tenants: Record<string, unknown>[],
  managedIds: string[] | undefined,
  homeTenantId: string | undefined,
  homeDomainLabel: string | undefined,
  isFirstPage: boolean,
): Record<string, unknown>[] {
  const allow = new Set((managedIds ?? []).map((t) => t.toLowerCase()));
  const isHome = (t: Record<string, unknown>) =>
    !!homeTenantId && String(t.tenantId ?? '').toLowerCase() === homeTenantId;
  const scoped = tenants
    .filter((t) => allow.has(String(t.tenantId ?? '').toLowerCase()) || isHome(t))
    .map((t) => (isHome(t) ? { ...t, isHome: true } : t));

  if (isFirstPage && homeTenantId && !scoped.some((t) => t.isHome === true)) {
    scoped.push({ tenantId: homeTenantId, domainName: homeDomainLabel ?? '', isHome: true });
  }
  scoped.sort((a, b) =>
    String(a.domainName || a.tenantId || '').localeCompare(String(b.domainName || b.tenantId || '')));
  return scoped;
}

/**
 * Infer the geographic grouping level from a locationKey's segment count, so the
 * backend (which matches by reconstructing the same delimited key for a given
 * groupBy) resolves country/region keys — not just city keys. Mirrors
 * GetGeographicMetricsFunction.GetLocationKey:
 *   country → "US"                       (1 segment)
 *   region  → "Saxony, DE"               (2 segments)
 *   city    → "Falkenstein, Saxony, DE"  (3 segments)
 * Best-effort fallback for the raw-locationKey path; the structured
 * country/region/city path is the robust drilldown.
 */
export function inferGeoGroupBy(locationKey: string): 'country' | 'region' | 'city' {
  const segments = locationKey.split(',').length;
  return segments >= 3 ? 'city' : segments === 2 ? 'region' : 'country';
}

/**
 * Translate get_geographic_sessions location inputs into backend query params.
 * A raw locationKey wins (carries an inferred groupBy so non-city keys resolve);
 * otherwise structured country/region/city are forwarded verbatim and matched
 * against the actual Geo* fields server-side. Returns {} when neither is given.
 */
export function buildGeoLocationParams(input: {
  locationKey?: string; country?: string; region?: string; city?: string;
}): Record<string, string | undefined> {
  const { locationKey, country, region, city } = input;
  if (locationKey) {
    return { locationKey, groupBy: inferGeoGroupBy(locationKey) };
  }
  if (country) {
    return { country, region: region || undefined, city: city || undefined };
  }
  return {};
}

/**
 * Echo the effective window + session cap for get_platform_metrics. The backend
 * analyzes only the newest `sessionLimit` sessions inside the window (default
 * 100), so on busy installs a wider `days` changes nothing — `truncated` flags
 * when the cap was hit (more sessions than analyzed likely exist). Prefers the
 * backend's clamped echo over the requested values.
 *
 * Truncation is decided on `sessionsScanned` (sessions the backend actually
 * covered) when the backend sends it. The legacy fallback compares
 * `sessionsAnalyzed` — the has-snapshots SUBSET — against the cap, which
 * understates truncation on fleets where many sessions emit no snapshots;
 * it only remains for the deploy window where the MCP is newer than the backend.
 */
export function platformWindowEcho(
  raw: { windowDays?: number; sessionLimit?: number; sessionsScanned?: number },
  requested: { days: number; limit: number },
  sessionsAnalyzed: number,
): { windowDays: number; sessionLimit: number; truncated: boolean; sessionsScanned?: number } {
  const sessionLimit = raw.sessionLimit ?? requested.limit;
  return {
    windowDays: raw.windowDays ?? requested.days,
    sessionLimit,
    truncated: raw.sessionsScanned != null
      ? raw.sessionsScanned >= sessionLimit
      : sessionsAnalyzed >= sessionLimit,
    ...(raw.sessionsScanned != null ? { sessionsScanned: raw.sessionsScanned } : {}),
  };
}

/**
 * Cursor after one page of the backend-paged unmatched list. The backend serves at most its own
 * page cap however many rows were asked for, so the next offset counts the rows that arrived;
 * counting the rows asked for skips the difference.
 */
export function nextUnmatchedLink(skip: number, returned: number, total: number): string | null {
  const nextOffset = skip + returned;
  return returned > 0 && nextOffset < total ? `unmatched-offset:${nextOffset}` : null;
}

/**
 * Page client-side over a software-inventory payload. The inventory endpoints
 * ({@code /api/metrics/software-inventory}, {@code /api/vulnerability/software-inventory})
 * return the full per-tenant inventory in one shot (no server-side cursor): a busy
 * tenant can run to hundreds of rows and overflow the inline response budget. We slice
 * the {@code inventory} array and echo every other top-level field (success/tenantId/
 * total/matched/unmatched) verbatim. The "continuation" carries an integer offset
 * (inv-offset:N); each page re-reads the same set, so raise pageSize to amortize
 * round-trips on a full sweep. Mirrors the get_geographic_sessions client-side pager.
 * Exported for unit testing.
 */
export function paginateInventory(
  data: unknown,
  pageSize: number,
  continuation?: string,
): Record<string, unknown> {
  if (!data || typeof data !== 'object') return { inventory: [], total: 0, count: 0, offset: 0, nextLink: null };
  const obj = data as Record<string, unknown>;
  // The `satisfies` pin ties the sliced key to the generated wire type: renaming `inventory` on the wire goes tsc-red here.
  const inventoryKey = 'inventory' satisfies keyof SoftwareInventoryResponse;
  if (!Array.isArray(obj[inventoryKey])) return obj; // unexpected shape — pass through untouched rather than mangle it
  const all = obj[inventoryKey] as unknown[];
  const m = continuation ? /^inv-offset:(\d+)$/.exec(continuation) : null;
  const offset = m ? parseInt(m[1], 10) : 0;
  const slice = all.slice(offset, offset + pageSize);
  const nextOffset = offset + pageSize;
  const nextLink = nextOffset < all.length ? `inv-offset:${nextOffset}` : null;
  const { inventory: _inventory, ...rest } = obj;
  return {
    ...rest,
    count: slice.length,
    offset,
    inventory: slice,
    nextLink,
  };
}

export function registerAdminTools(server: McpServer, ga: boolean, strictGa: boolean = ga, delegated: boolean = false): void {
  // Tool 11: get_api_usage — platform scope only (GA and Global Reader); not registered for tenant users
  // (the `if (ga)` guards the whole single server.registerTool(...) statement). The shaping lives in
  // api-usage-shape.ts; every figure is computed by the backend.
  if (ga) server.registerTool(
    'get_api_usage',
    {
      title: 'MCP Usage',
      description:
        'MCP usage across all tenants, as on the GA page MCP Usage. A call is one tool call; a request is one backend ' +
        'request charged to the daily/monthly quota (requestsPerCall = cost of a call). view=summary: totals, top tools ' +
        'and tenants, newest quota refusals, accounts closest to a per-minute limit, each list cut to its first rows ' +
        '(full lengths in `lists`). view=tools|tenants|quotaHits|minuteLimits|daily: that list in full. A quota hit is ' +
        'one refused day per account or organization and window. Platform admins count only with ' +
        'includePlatformAdmins=true. view=organization + tenantId: one tenant\'s budget by account and day (platform ' +
        'admins included). view=account + userId: one account\'s requests by tool, path and day. Windows are ' +
        '{used, limit}: limit 0 = unlimited, used null = unreadable. `telemetry` names a store that did not answer.',
      inputSchema: {
        view: z.enum([...OVERVIEW_VIEWS, 'organization', 'account']).optional().default('summary')
          .describe('Default summary. organization needs tenantId, account needs userId.'),
        days: z.coerce.number().int().min(1).max(90).optional().default(30)
          .describe(daysDescription(30, 90)),
        includePlatformAdmins: z.boolean().optional().default(false)
          .describe('Overview views only: count Global Admins and Global Readers too.'),
        tenantId: TenantGuidSchema.optional().describe('The tenant of view=organization.'),
        userId: ObjectIdSchema.optional().describe('The account of view=account: its Entra object id (view=tenants lists them).'),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_api_usage', args, async () => {
      try {
        const view = args.view;
        const window = usageWindow(args.days);
        if (view === 'organization') {
          if (!args.tenantId) {
            return toolError('get_api_usage', args, new Error(
              'tenantId is required for view=organization; list_tenants resolves a tenant name to its id.'));
          }
          const data = await apiFetch<GetMcpOrganizationUsageResponse>(
            `/api/global/metrics/mcp-usage/organization${buildQuery({ tenantId: args.tenantId, dateFrom: window.from, dateTo: window.to })}`);
          return toolResultText(shapeOrganization(data), MAX_RESULT_SIZE_CHARS.adminStream);
        }
        if (view === 'account') {
          if (!args.userId) {
            return toolError('get_api_usage', args, new Error(
              'userId (the Entra object id) is required for view=account; view=tenants lists every account with its userId.'));
          }
          const data = await apiFetch<GetMcpUserUsageResponse>(
            `/api/metrics/mcp-usage/user/${encodeURIComponent(args.userId)}${buildQuery({ dateFrom: window.from, dateTo: window.to })}`);
          return toolResultText(shapeAccount(data, window), MAX_RESULT_SIZE_CHARS.adminStream);
        }
        // Seven telemetry queries with a 60-s budget each run behind this route: outlast them.
        const data = await apiFetch<GetGlobalMcpUsageOverviewResponse>(
          `/api/global/metrics/mcp-usage/overview${buildQuery({ days: args.days, platformAdmins: args.includePlatformAdmins ? 'include' : 'exclude' })}`,
          { signal: AbortSignal.timeout(90_000) });
        return toolResultText(shapeOverview(data, view), MAX_RESULT_SIZE_CHARS.adminStream);
      } catch (error: unknown) {
        return toolError('get_api_usage', args, error);
      }
    })
  );

  // Tool 12: get_geographic_metrics
  server.registerTool(
    'get_geographic_metrics',
    {
      title: 'Geographic Metrics',
      description:
        'Geographic distribution of enrollments — where devices enroll from, with performance comparisons. ' +
        'Per location: session counts, success rates, avg/median/p95 duration, throughput, outlier detection, and ' +
        'API latency (agent→backend HTTP round-trip): medianApiLatencyMs is the robust metric for judging ' +
        'backend-region distance (apiLatencyVsGlobalPct compares against the global median); avgApiLatencyMs is the ' +
        'request-weighted mean, which a single corrupt session average can inflate by orders of magnitude. ' +
        'Windows 365 Cloud PCs come apart in cloudPcLocations (location = their Azure region); locations, ' +
        'globalAverages and outliers cover physical devices only. ' +
        'Use get_geographic_sessions to drill into a location.',
      inputSchema: {
        tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated)),
        days: z.coerce.number().int().min(1).max(365).optional().default(30)
          .describe(daysDescription(30, 365)),
        groupBy: z.enum(['country', 'region', 'city']).optional().default('city')
          .describe('Geographic grouping level (default: "city")'),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_geographic_metrics', args, async () => {
      try {
        const { tenantId: rawTenantId, ...rest } = args;
        // Delegated (MSP): require a managed tenantId (no aggregate); no-op for GA/Reader/tenant users.
        const tenantId = enforceDelegatedTenant(rawTenantId);
        const params: Record<string, string | number | undefined> = { ...rest };
        if (tenantId) params.tenantId = tenantId;
        const prefix = pickGlobalOrTenantPath('/api/global/metrics', '/api/metrics', tenantId);
        const data = await apiFetch<GeographicMetricsResponse>(`${prefix}/geographic${buildQuery(params)}`);
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
      } catch (error: unknown) {
        return toolError('get_geographic_metrics', args, error);
      }
    })
  );

  // Tool 13: get_geographic_sessions
  server.registerTool(
    'get_geographic_sessions',
    {
      title: 'Geographic Sessions',
      description:
        'Drill into one geographic location and list its enrollment sessions (lean rows). ' +
        'Preferred: pass the structured country / region / city seen in get_geographic_metrics ' +
        '(country alone lists the whole country; add region, then city, to narrow). ' +
        'Alternatively pass locationKey verbatim from a get_geographic_metrics row (e.g. "US", ' +
        '"Saxony, DE", or "Falkenstein, Saxony, DE") — any grouping level resolves. ' +
        'Pages are cut client-side from the whole location result set, so a larger pageSize saves round-trips.',
      inputSchema: {
        locationKey: z.string().optional().describe('Location key copied verbatim from a get_geographic_metrics row (e.g. "US", "Saxony, DE", "Falkenstein, Saxony, DE"). Any grouping level works. If provided, country/region/city are ignored.'),
        country: z.string().optional().describe('Country filter, matched against the session GeoCountry exactly as shown by get_geographic_metrics (typically a 2-letter code, e.g. "DE", "US", "CH"). Used when locationKey is not provided; lists the whole country on its own.'),
        region: z.string().optional().describe('Region/state filter (e.g. "Saxony", "North Carolina"). Optional; used with country to narrow.'),
        city: z.string().optional().describe('City filter (e.g. "Falkenstein"). Optional; used with country to narrow.'),
        cloudPc: z.boolean().optional()
          .describe('true = only Cloud PCs (a cloudPcLocations row), false = only physical devices; omit for both.'),
        tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated)),
        days: z.coerce.number().int().min(1).max(365).optional().default(30)
          .describe(daysDescription(30, 365)),
        pageSize: z.coerce.number().int().min(1).max(1000).optional().default(50)
          .describe(pageSizeDescription(50)),
        continuation: ContinuationSchema.optional()
          .describe(CONTINUATION_DESCRIPTION + ' Offset cursor: re-send the same filters with it.'),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_geographic_sessions', args, async () => {
      try {
        const { tenantId: rawTenantId, locationKey, country, region, city, cloudPc, pageSize, continuation, ...rest } = args;
        // Offset-based client-side pager (geo-offset:N carries no tenantId), so the explicit tenantId is
        // re-sent every page; the Page variant falls back to it. Uniform with the nextLink pagers.
        const tenantId = enforceDelegatedTenantForPage(rawTenantId, continuation);
        const params: Record<string, string | number | undefined> = {
          ...rest,
          ...buildGeoLocationParams({ locationKey, country, region, city }),
          cloudPc: cloudPc === undefined ? undefined : cloudPc ? '1' : '0',
        };
        if (tenantId) params.tenantId = tenantId;
        const prefix = pickGlobalOrTenantPath('/api/global/metrics', '/api/metrics', tenantId);
        // Lean rows (the tool never passes ?full=1) — pinned by the wire contract.
        const data = await apiFetch<GeographicLocationSessionsLeanResponse>(`${prefix}/geographic/sessions${buildQuery(params)}`);

        // The location-sessions endpoint filters in-memory and returns the full
        // set in one shot (no server-side cursor). A single busy location can
        // exceed the client's inline response budget, so we page client-side:
        // the "continuation" carries an integer offset into the location result
        // set. (Each page re-fetches the location set; raise pageSize to amortize.)
        const all = Array.isArray(data?.sessions) ? data.sessions : [];
        const m = continuation ? /^geo-offset:(\d+)$/.exec(continuation) : null;
        const offset = m ? parseInt(m[1], 10) : 0;
        const slice = all.slice(offset, offset + pageSize);
        const nextOffset = offset + pageSize;
        const nextLink = nextOffset < all.length ? `geo-offset:${nextOffset}` : null;

        return toolResultText(
          {
            success: data?.success ?? true,
            totalCount: data?.totalCount ?? all.length,
            count: slice.length,
            offset,
            sessions: slice,
            nextLink,
          },
          MAX_RESULT_SIZE_CHARS.sessions);
      } catch (error: unknown) {
        return toolError('get_geographic_sessions', args, error);
      }
    })
  );

  // Tool 14: get_platform_metrics — Global Admin only; not registered for normal users.
  if (ga) server.registerTool(
    'get_platform_metrics',
    {
      title: 'Platform Metrics',
      description:
        'Aggregated platform-level agent performance metrics across recent sessions: avg/max/p95 CPU, memory ' +
        '(working set, private bytes), network (bytes up/down, latency, requests), spool queue stats, event delivery ' +
        'latency percentiles, agent crash rates (incl. top exceptions), top sessions by CPU/memory, and a ' +
        'per-agent-version breakdown. Only the newest maxSessions sessions inside the window are analyzed, so on a ' +
        'busy install widening days alone may not change the result — raise maxSessions. The response echoes ' +
        'sessionLimit, sessionsScanned and a truncated flag. For per-agent-version percentiles computed server-side ' +
        'prefer get_agent_efficiency_metrics. totalBytesDown counts the agent\'s own HTTP traffic to the backend, NOT ' +
        'app downloads (those live in get_app_install_metrics / get_geographic_metrics).',
      inputSchema: {
        days: z.coerce.number().int().min(1).max(365).optional().default(30)
          .describe(daysDescription(30, 365)),
        maxSessions: z.coerce.number().int().min(1).max(2000).optional().default(100)
          .describe('Newest N sessions in the window to analyze (1-2000, default 100). Raise for a wider sample on busy installs.'),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_platform_metrics', args, async () => {
      try {
        // Backend fans out one storage query per session (bounded to 32 concurrent), so
        // 2000-session windows take longer than the default 30s client timeout — same
        // override precedent as get_session_summary. Warm (cached) calls return instantly.
        const raw = await apiFetch<PlatformAgentMetricsResponse>(
          `/api/global/metrics/platform${buildQuery({ days: args.days, limit: args.maxSessions })}`,
          { signal: AbortSignal.timeout(90_000) });
        const sessions = raw?.sessions ?? [];
        const requested = { days: args.days, limit: args.maxSessions };
        // Backend-computed blocks that exist independently of snapshot availability
        // (crash rate comes from agent_started events, latency from all sampled events).
        const backendAggregates = {
          deliveryLatency: raw?.deliveryLatency,
          crashRate: raw?.crashRate,
          computedAt: raw?.computedAt,
          computeDurationMs: raw?.computeDurationMs,
          fromCache: raw?.fromCache,
        };
        if (sessions.length === 0) {
          return toolResultText(
            { ...platformWindowEcho(raw, requested, 0), sessionsAnalyzed: 0, ...backendAggregates, message: 'No performance data available' },
            MAX_RESULT_SIZE_CHARS.small);
        }
        const windowEcho = platformWindowEcho(raw, requested, sessions.length);

        const avg = (arr: number[]) => arr.length ? arr.reduce((a, b) => a + b, 0) / arr.length : 0;
        const p95 = (arr: number[]) => { const s = [...arr].sort((a, b) => a - b); return s[Math.floor(s.length * 0.95)] ?? 0; };
        const round = (n: number) => Math.round(n * 100) / 100;

        const cpus = sessions.map(s => s.avgCpu);
        const maxCpus = sessions.map(s => s.maxCpu);
        const ws = sessions.map(s => s.avgWorkingSet);
        const pb = sessions.map(s => s.avgPrivateBytes);
        const lat = sessions.filter(s => s.avgLatency > 0).map(s => s.avgLatency);

        const topCpu = [...sessions].sort((a, b) => b.maxCpu - a.maxCpu).slice(0, 5).map(s => ({
          sessionId: s.sessionId, device: s.deviceName, model: s.model, maxCpu: round(s.maxCpu), avgCpu: round(s.avgCpu),
        }));

        const topMem = [...sessions].sort((a, b) => b.avgWorkingSet - a.avgWorkingSet).slice(0, 5).map(s => ({
          sessionId: s.sessionId, device: s.deviceName, model: s.model, avgWorkingSetMB: round(s.avgWorkingSet),
        }));

        const byVersion: Record<string, { count: number; avgCpu: number[]; avgMem: number[] }> = {};
        for (const s of sessions) {
          const v = s.agentVersion ?? 'unknown';
          if (!byVersion[v]) byVersion[v] = { count: 0, avgCpu: [], avgMem: [] };
          byVersion[v].count++;
          byVersion[v].avgCpu.push(s.avgCpu);
          byVersion[v].avgMem.push(s.avgWorkingSet);
        }
        const versionBreakdown = Object.entries(byVersion).map(([version, d]) => ({
          version, sessions: d.count, avgCpu: round(avg(d.avgCpu)), avgMemMB: round(avg(d.avgMem)),
        })).sort((a, b) => b.sessions - a.sessions);

        const summary = {
          windowDays: windowEcho.windowDays,
          sessionLimit: windowEcho.sessionLimit,
          truncated: windowEcho.truncated,
          ...(windowEcho.sessionsScanned != null ? { sessionsScanned: windowEcho.sessionsScanned } : {}),
          sessionsAnalyzed: sessions.length,
          cpu: { avgPercent: round(avg(cpus)), maxPercent: round(Math.max(...maxCpus)), p95Percent: round(p95(maxCpus)) },
          memory: {
            avgWorkingSetMB: round(avg(ws)), maxWorkingSetMB: round(Math.max(...ws)), p95WorkingSetMB: round(p95(ws)),
            avgPrivateBytesMB: round(avg(pb)),
          },
          network: {
            totalBytesUp: sessions.reduce((a, s) => a + s.totalBytesUp, 0),
            totalBytesDown: sessions.reduce((a, s) => a + s.totalBytesDown, 0),
            totalRequests: sessions.reduce((a, s) => a + s.totalRequests, 0),
            avgLatencyMs: round(avg(lat)),
          },
          spool: {
            avgDepth: round(avg(sessions.map(s => s.avgSpoolDepth ?? 0))),
            maxDepth: round(Math.max(...sessions.map(s => s.maxSpoolDepth ?? 0))),
            maxPeakDepth: round(Math.max(...sessions.map(s => s.peakSpoolDepth ?? 0))),
            maxSpoolFileBytes: Math.max(...sessions.map(s => s.maxSpoolFileBytes ?? 0)),
            totalEventsEmitted: sessions.reduce((a, s) => a + (s.totalEventsEmitted ?? 0), 0),
            pressureDetectedSessions: sessions.filter(s => s.spoolPressureDetected).length,
          },
          ...backendAggregates,
          topSessionsByCpu: topCpu,
          topSessionsByMemory: topMem,
          agentVersionBreakdown: versionBreakdown,
        };
        return toolResultText(summary, MAX_RESULT_SIZE_CHARS.small);
      } catch (error: unknown) {
        return toolError('get_platform_metrics', args, error);
      }
    })
  );

  // get_agent_efficiency_metrics — Global Admin/Reader only; server-side per-version aggregation.
  if (ga) server.registerTool(
    'get_agent_efficiency_metrics',
    {
      title: 'Agent Efficiency Metrics',
      description:
        'Agent efficiency metrics aggregated by agent version, computed server-side: p50/p95/max/avg for CPU, ' +
        'working set, private bytes, thread count, handle count, spool depth/file size, API latency and request ' +
        'counts, plus crash rates (incl. top exceptions) and spool-pressure session counts per version. Includes an ' +
        'overall cross-version bucket and the top offender sessions per dimension (maxCpuPercent / maxWorkingSetMb / ' +
        'maxHandleCount) — drill into those with get_session_summary only when a threshold is violated. Compare ' +
        'sessionsScanned against sessionLimit to detect truncation. Prefer this over get_platform_metrics for ' +
        'version comparisons and efficiency reviews.',
      inputSchema: {
        days: z.coerce.number().int().min(1).max(365).optional().default(30)
          .describe(daysDescription(30, 365)),
        maxSessions: z.coerce.number().int().min(1).max(2000).optional().default(500)
          .describe('Newest N sessions in the window to analyze (1-2000, default 500).'),
        tenantId: z.string().optional()
          .describe(tenantIdDescription(ga, delegated)),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_agent_efficiency_metrics', args, async () => {
      try {
        // Server-side aggregation is the point of this endpoint — pass the payload through.
        // Cold 2000-session windows fan out one filtered storage query per session backend-side,
        // so give it more headroom than the 30s default; warm (cached) calls return instantly.
        const data = await apiFetch<AgentEfficiencyMetricsResponse>(
          `/api/global/metrics/agent-efficiency${buildQuery({ days: args.days, limit: args.maxSessions, tenantId: args.tenantId })}`,
          { signal: AbortSignal.timeout(120_000) });
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
      } catch (error: unknown) {
        return toolError('get_agent_efficiency_metrics', args, error);
      }
    })
  );

  // Tool 15: get_usage_metrics
  server.registerTool(
    'get_usage_metrics',
    {
      title: 'Usage Metrics',
      description:
        'Usage statistics: session volumes, success rate, durations, hardware, active users' +
        (ga ? ' — platform-wide or for one tenant. ' : ' for your tenant. ') +
        'Tenant scope adds sessions.totalAllTime (enrollments since signup, unaffected by days); all other counts ' +
        'are window-bound. Hardware lists rank by sessions; deviceCount = the distinct devices behind them.',
      inputSchema: {
        tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated, undefined, 'Ignored — usage is scoped to your tenant.')),
        days: z.coerce.number().int().min(1).max(365).optional().default(30)
          .describe(daysDescription(30, 365, 'Sessions.Total / Tenants.Total reflect this window.')),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_usage_metrics', args, async () => {
      try {
        const { tenantId: rawTenantId, days } = args;
        const tenantId = enforceDelegatedTenant(rawTenantId);
        // GA → /api/global/metrics/usage (tenantId is a filter); Tenant-Admin → /api/metrics/usage
        // (JWT-scoped; tenantId ignored). Routing by role unlocks the MemberRead tenant endpoint
        // for non-GA callers instead of a blanket 403.
        const path = pickGlobalOrTenantPath('/api/global/metrics/usage', '/api/metrics/usage', tenantId);
        const data = await apiFetch<PlatformUsageMetrics>(`${path}${buildQuery({ tenantId, days })}`);
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
      } catch (error: unknown) {
        return toolError('get_usage_metrics', args, error);
      }
    })
  );

  // Tool: get_fleet_overview — the bounded fleet aggregate. The ONLY delegated tool that takes no tenantId:
  // it calls the two GlobalReadOrDelegatedSubset routes (global/stats/sessions + global/sessions) whose
  // handlers the backend bounds to the caller's managed set — the same aggregate the delegated web
  // dashboard uses. Quota: the call is charged to the caller's own organization (the budget follows the
  // delegating tenant), so every managed tenant is always included. For a Global Admin / Reader the same
  // routes return the unbounded platform-wide view. Not registered for normal (single-tenant) users.
  if (ga || delegated) server.registerTool(
    'get_fleet_overview',
    {
      title: 'Fleet Overview',
      description:
        (delegated
          ? 'Bounded aggregate across ALL the tenants you manage as a delegated (MSP) administrator — the only tool that ' +
            'needs no tenantId. '
          : 'Platform-wide enrollment overview across every tenant. ') +
        'Returns enrollment stats (counts, success rate, durations, today) plus the most recent sessions, merged ' +
        'server-side newest-first' + (delegated ? ' and bounded to your managed tenants' : '') + '. ' +
        'For filtered searches or one tenant use search_sessions / get_session_summary with a tenantId. ' +
        'Stats come with the first page only.',
      inputSchema: {
        days: z.coerce.number().int().min(1).max(365).optional().default(7)
          .describe(daysDescription(7, 365, 'Applies to the stats and the session list.')),
        pageSize: z.coerce.number().int().min(1).max(200).optional()
          .describe(pageSizeDescription(FLEET_OVERVIEW_PAGE_SIZE, 200)),
        continuation: ContinuationSchema.optional()
          .describe(CONTINUATION_DESCRIPTION),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_fleet_overview', args, async () => {
      try {
        const { days, pageSize: explicitPageSize, continuation } = args;
        const pageSize = pageSizeForCall(explicitPageSize, continuation, FLEET_OVERVIEW_PAGE_SIZE);
        const sessionsPath = followNextLink('/api/global/sessions', { days, pageSize }, continuation, { pageSize });
        const firstPage = !continuation;
        const [sessions, stats] = await Promise.all([
          apiFetch<SessionListResponse>(sessionsPath),
          firstPage
            ? (apiFetch<SessionStatsResponse>(`/api/global/stats/sessions${buildQuery({ days })}`))
            : Promise.resolve(undefined),
        ]);
        return toolResultText(
          buildFleetOverview(sessions, stats, days, delegated ? getDelegatedTenantIds() : undefined),
          MAX_RESULT_SIZE_CHARS.sessions,
        );
      } catch (error: unknown) {
        return toolError('get_fleet_overview', args, error);
      }
    })
  );

  // Tool: list_tenants — reuses the /api/config/all endpoint (GlobalReadOrDelegatedSubset tier).
  // The endpoint returns FULL configs (incl. secrets) for a GA; extractTenantList strips
  // them down to TENANT_SAFE_FIELDS before anything reaches the model.
  // For a delegated (MSP) caller the backend bounds the response to the managed subset (secrets
  // already redacted server-side); delegatedTenantListView re-intersects as defense-in-depth and
  // surfaces the caller's home tenant (isHome) so display names resolve for every addressable tenant.
  // Not registered for normal (single-tenant) users.
  if (ga || delegated) server.registerTool(
    'list_tenants',
    {
      title: 'List Tenants',
      description:
        (delegated
          ? 'List the tenants you can query as a delegated (MSP) administrator: your managed tenants, plus your ' +
            'own home tenant (marked "isHome": true — queryable only if you are a member there). Use this to ' +
            'resolve a tenant\'s display name (domainName) to the tenantId that every other tool requires ' +
            '(e.g. "sessions of tenant contoso.com" → look up its tenantId here first). '
          : 'List onboarded tenants with their identity, plan tier, Entra region (tenantRegionScope) and lifecycle ' +
            'status (onboarded/disabled dates). ' +
            'Use it to discover tenant IDs for the tenantId parameter of other tools. ') +
        'Returns only non-sensitive fields — secrets (webhook URLs, SAS URLs) are stripped server-side. ' +
        'Tenants are sorted by tenantId. For lean ID discovery pass `fields=tenantId,domainName`. ' +
        'RESOLVE A TENANT DIRECTLY: pass `query` to substring-match a name (query="contoso" returns contoso.com with ' +
        'its tenantId) or `tenantId` to fetch that exact entry; in either filter mode the tool auto-paginates ' +
        'internally and returns only the matches, with no continuation. Pagination applies only when neither ' +
        'filter is set.',
      inputSchema: {
        query: z.string().optional()
          .describe('Resolve a tenant by name: case-insensitive substring match against domainName (there is no separate ' +
                    'displayName) and, forgivingly, against tenantId. Auto-paginates internally and returns every match in one ' +
                    'call. Ignored if tenantId is also set.'),
        tenantId: z.string().optional()
          .describe('Fetch exactly one tenant by its (case-insensitive) tenantId; an empty list if none exists. Takes ' +
                    'precedence over query.'),
        fields: z.string().optional()
          .describe('Comma-separated subset of safe fields to return (e.g. "tenantId,domainName"). tenantId is always ' +
                    'included; default: all safe fields. Applied server-side; unknown/secret keys are ignored.'),
        pageSize: z.coerce.number().int().min(1).max(1000).optional()
          .describe(pageSizeDescription(100, 1000, 'Ignored in filter mode (query/tenantId).')),
        continuation: ContinuationSchema.optional()
          .describe(CONTINUATION_DESCRIPTION + ' Ignored in filter mode.'),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('list_tenants', args, async () => {
      try {
        const { query, tenantId, fields, pageSize, continuation } = args;

        // Filter mode (query or tenantId): resolve a tenant to its id in ONE tool call
        // instead of making the model page and eyeball. The tool exhausts /api/config/all
        // itself with a large internal page size (the whole tenant population collapses to
        // ~one backend round-trip), then filters in memory. Filtering runs AFTER the same
        // extractTenantList (+ delegatedTenantListView) path the unfiltered listing uses, so
        // it can only ever narrow what the caller was already entitled to see. A query needs
        // domainName to match against, so ensure it survives an otherwise-narrow projection.
        if (query || tenantId) {
          const scanFields = (query && fields
            && !fields.split(',').map((f) => f.trim()).includes('domainName'))
            ? `${fields},domainName`
            : fields;

          const collected: Record<string, unknown>[] = [];
          let nextLink: string | undefined;
          let scannedPages = 0;
          let truncated = false;
          for (;;) {
            const path = followNextLink(
              '/api/config/all', { pageSize: TENANT_FILTER_PAGE_SIZE, fields: scanFields }, nextLink);
            const data = await apiFetch<GetAllTenantConfigurationsResponse>(path);
            let pageTenants = extractTenantList({ tenants: data?.tenants ?? [] });
            if (delegated) {
              pageTenants = delegatedTenantListView(
                pageTenants, getDelegatedTenantIds(), getHomeTenantId(), getCallerUpnDomain(),
                scannedPages === 0);
            }
            collected.push(...pageTenants);
            scannedPages++;
            nextLink = typeof data?.nextLink === 'string' ? data.nextLink : undefined;
            if (!nextLink) break;
            if (scannedPages >= TENANT_FILTER_MAX_PAGES) { truncated = true; break; }
          }

          const matches = filterTenantList(collected, { tenantId, query });
          return toolResultText(
            {
              count: matches.length,
              tenants: matches,
              nextLink: null,
              scannedPages,
              ...(truncated
                ? {
                  truncated: true,
                  recallNote:
                    `Reached the ${scannedPages}-page scan budget before draining every tenant, so a ` +
                    'match on an unscanned page could be missing. Narrow the query or list without a filter.',
                }
                : {}),
            },
            MAX_RESULT_SIZE_CHARS.adminStream);
        }

        // Unfiltered listing. /api/config/all supports opt-in pagination: passing pageSize
        // switches the backend from its legacy unpaginated bare array to a secret-stripped
        // { count, tenants, nextLink } envelope, with fields= projected server-side and echoed
        // in nextLink. extractTenantList re-applies the keep-list as defense-in-depth (harmless
        // pass-through once the backend has projected).
        const effectivePage = pageSizeForCall(pageSize, continuation, 100);
        const path = followNextLink('/api/config/all', { pageSize: effectivePage, fields }, continuation, { pageSize: effectivePage, fields });
        const data = await apiFetch<GetAllTenantConfigurationsResponse>(path);
        let tenants = extractTenantList({ tenants: data?.tenants ?? [] });
        if (delegated) {
          tenants = delegatedTenantListView(
            tenants, getDelegatedTenantIds(), getHomeTenantId(), getCallerUpnDomain(), !continuation);
        }
        return toolResultText(
          { count: tenants.length, tenants, nextLink: data?.nextLink ?? null },
          MAX_RESULT_SIZE_CHARS.adminStream);
      } catch (error: unknown) {
        return toolError('list_tenants', args, error);
      }
    })
  );

  // Tool 16: get_audit_logs
  server.registerTool(
    'get_audit_logs',
    {
      title: 'Audit Logs',
      description:
        'Audit trail of administrative actions: config changes, device blocks, user management, report submissions. ' +
        'dateFrom / dateTo (ISO 8601 UTC) bound the window exactly; without either the backend defaults to the last 30 days. ' +
        'action, performedBy, entityType and entityId are server-side, case-sensitive equality filters; combine them ' +
        '(e.g. every action one actor took on one device).',
      inputSchema: {
        tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated)),
        dateFrom: z.string().optional().describe('ISO 8601 UTC timestamp — inclusive lower bound of the audit window.'),
        dateTo: z.string().optional().describe('ISO 8601 UTC timestamp — inclusive upper bound of the audit window.'),
        action: z.string().optional().describe('Exact-match filter on the action (e.g. "config_updated", "device_blocked", "deletion_started").'),
        performedBy: z.string().optional().describe('Exact-match filter on the actor UPN that performed the action (e.g. "alice@contoso.com").'),
        entityType: z.string().optional().describe('Exact-match filter on the affected entity type (e.g. "TenantConfiguration", "Device", "User").'),
        entityId: z.string().optional().describe('Exact-match filter on the affected entity id (e.g. a tenantId, deviceId, or report id).'),
        pageSize: z.coerce.number().int().min(1).max(1000).optional()
          .describe(pageSizeDescription(DEFAULT_FIRST_PAGE_SIZE)),
        continuation: ContinuationSchema.optional()
          .describe(CONTINUATION_DESCRIPTION),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_audit_logs', args, async () => {
      try {
        const { tenantId: rawTenantId, dateFrom, dateTo, action, performedBy, entityType, entityId, continuation } = args;
        const pageSize = pageSizeForCall(args.pageSize, continuation, DEFAULT_FIRST_PAGE_SIZE);
        const tenantId = enforceDelegatedTenantForPage(rawTenantId, continuation);
        const basePath = pickGlobalOrTenantPath('/api/global/audit/logs', '/api/audit/logs', tenantId);
        const path = followNextLink(
          basePath,
          { tenantId, dateFrom, dateTo, action, performedBy, entityType, entityId, pageSize },
          continuation,
          { pageSize },
        );
        const data = await apiFetch<AuditLogListResponse>(path);
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.adminStream);
      } catch (error: unknown) {
        return toolError('get_audit_logs', args, error);
      }
    })
  );

  // Tool 17: get_ops_events — Global Admin only; not registered for normal users.
  if (ga) server.registerTool(
    'get_ops_events',
    {
      title: 'Operational Events',
      description:
        'Operational events for platform monitoring: consent flow results, maintenance runs, security blocks, ' +
        'tenant offboards, agent timeouts, blob storage health. ' +
        'FILTER FIRST — every filter is applied by the storage query, so a narrow question costs a narrow response: ' +
        'eventType for one exact type (e.g. "AgentEmergencyBreak"), severity / minSeverity for one level or a threshold, ' +
        `category (${OPS_EVENT_CATEGORIES.join(', ')}), days / dateFrom / dateTo for the window. ` +
        'Do NOT pull a whole category and filter the events yourself. ' +
        'Window: days=1 is the last 24h (ignored when dateFrom or dateTo is given); dateFrom / dateTo (ISO 8601 UTC) ' +
        'bound it exactly; with none of the three the backend defaults to the last 30 days. ' +
        'eventType is an EXACT, case-sensitive match against the stored type — get_resource(name="ops_event_types") lists ' +
        'the vocabulary; an unknown type is an empty result, not an error.',
      inputSchema: {
        category: z.enum(OPS_EVENT_CATEGORIES).optional().describe('Filter by category (OpsEvents partition key).'),
        eventType: z.string().optional()
          .describe('Exact event type, case-sensitive (e.g. "AgentEmergencyBreak", "MaintenanceFailed"). Prefer this over fetching a whole category.'),
        severity: z.enum(OPS_EVENT_SEVERITIES).optional()
          .describe('Exact severity. Use minSeverity instead for "this level and worse".'),
        minSeverity: z.enum(OPS_EVENT_SEVERITIES).optional()
          .describe('Threshold: this severity and everything above it (Info < Warning < Error < Critical) — the ladder the ops alert rules use.'),
        tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated)),
        days: z.coerce.number().int().min(1).max(90).optional()
          .describe('Shorthand window: only events from the last N days (1-90; 1 = last 24h). Ignored when dateFrom or dateTo is given.'),
        dateFrom: z.string().optional().describe('ISO 8601 UTC timestamp — inclusive lower bound of the window.'),
        dateTo: z.string().optional().describe('ISO 8601 UTC timestamp — inclusive upper bound of the window.'),
        pageSize: z.coerce.number().int().min(1).max(1000).optional()
          .describe(pageSizeDescription(DEFAULT_FIRST_PAGE_SIZE)),
        continuation: ContinuationSchema.optional()
          .describe(CONTINUATION_DESCRIPTION),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_ops_events', args, async () => {
      try {
        const { category, eventType, severity, minSeverity, tenantId, days, dateFrom, dateTo, continuation } = args;
        const pageSize = pageSizeForCall(args.pageSize, continuation, DEFAULT_FIRST_PAGE_SIZE);
        // "days" is client-side sugar for dateFrom: the backend contract is the ISO window, and
        // resolving here keeps the resolved bound on the wire so it round-trips through nextLink
        // (a backend-side "days" would re-resolve "now" on every page and blow the fingerprint).
        // An explicit bound always wins — silently overriding one the caller named would be worse
        // than ignoring the shorthand.
        const resolvedDateFrom = dateFrom ?? (days && !dateTo
          ? new Date(Date.now() - days * 86_400_000).toISOString()
          : undefined);
        const path = followNextLink(
          '/api/global/ops-events',
          { category, eventType, severity, minSeverity, tenantId, dateFrom: resolvedDateFrom, dateTo, pageSize },
          continuation,
          { pageSize },
        );
        const data = await apiFetch<OpsEventListResponse>(path);
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.adminStream);
      } catch (error: unknown) {
        return toolError('get_ops_events', args, error);
      }
    })
  );

  // Tool: get_verdict_calibration — platform scope (GA + Global Reader). Operator diagnostics for
  // the session-verdict classifier (internal/docs/backend/verdict-calibration.md) — never a customer surface.
  if (ga) server.registerTool(
    'get_verdict_calibration',
    {
      title: 'Verdict Calibration (classifier thermometer)',
      description:
        'Answer "which code path produced our session verdicts, and does any of them look wrong?". Per verdict ' +
        'path (agent:complete, agent:failed, sweep:r5_incomplete, maxlife:r6, stopwait:r5_incomplete, late:r4, retro:r6, rule:<id>, ' +
        'manual:failed, register:superseded, legacy:* for pre-instrumentation rows derived read-side): session ' +
        'count and share in the window, derivedCount (attributed by derivation — weaker evidence), the 7-day ' +
        're-enrollment proxy (eligible7d = terminal sessions old enough to judge, reEnrolled7d = the same device ' +
        'registered another terminal session within 7 days; reEnrollRatePct is null below 20 eligible), the ' +
        'correction stream attributed to the PRIOR path (overriddenByAdmin / overriddenByLateCompletion / ' +
        'overriddenOther — a frequently overridden path was wrong), and a 7d-vs-28d share trend (window7, ' +
        'baseline28, lift; lift null without baseline; denominators are `trend.windowSessions` / ' +
        '`trend.baselineSessions`). reEnrollRatePct and lift are always present — null means withheld, not ' +
        'missing. Read it as calibration: a Succeeded path with a Failed-level re-enrollment rate reconciles too ' +
        'boldly; an Incomplete path at the Succeeded background is too cautious; a rising sweep:*/maxlife:* share ' +
        'is an agent-liveness signal, not a classifier one. minSharePct / top trim the long tail (rows carrying ' +
        'overrides are never trimmed); `omitted` reports what was dropped, totals and trend always cover the full ' +
        'window. Rows come from the 4-hourly maintenance sweep (computedAt); empty before its first run.',
      inputSchema: {
        tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated)),
        days: z.coerce.number().int().min(1).max(180).optional()
          .describe(daysDescription(30, 180, 'The 7d/28d trend is always today-anchored.')),
        minSharePct: z.coerce.number().min(0).max(100).optional()
          .describe('Drop paths whose share of the window is below this percentage (e.g. 1). Paths with overrides are always kept.'),
        top: z.coerce.number().int().min(1).max(100).optional()
          .describe('Keep only the N largest paths by session count. Paths with overrides are always kept.'),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_verdict_calibration', args, async () => {
      try {
        const { tenantId, days, minSharePct, top } = args;
        const data = await apiFetch<VerdictCalibrationResponse>(`/api/global/metrics/verdict-calibration${buildQuery({ tenantId, days })}`);
        return toolResultText(shapeVerdictCalibration(data, { minSharePct, top }), MAX_RESULT_SIZE_CHARS.adminStream);
      } catch (error: unknown) {
        return toolError('get_verdict_calibration', args, error);
      }
    })
  );

  // Tool: get_growth_metrics — platform scope (GA + Global Reader). Operator growth figures: signups,
  // their activation and the activity of every tenant — never a customer surface.
  if (ga) server.registerTool(
    'get_growth_metrics',
    {
      title: 'Growth Metrics',
      description:
        'Signups of the last N UTC days and whether they started using the product. A signup is a configuration ' +
        'row with a domain, dated by its insert time (net of offboarding; before `exactSignupTimesFrom` the date is ' +
        'the approval). Returns totals against the previous window, day buckets, peak days and hour/weekday counts; ' +
        'per signup week enrolled, succeeded, median UTC days to the first day with sessions and active in 7 days; ' +
        'segments of all tenants (never enrolled, active in 7/30 days, dormant) and plan counts.',
      inputSchema: {
        days: z.coerce.number().int().min(1).max(365).optional()
          .describe(daysDescription(30, 365)),
        timeZone: z.string().max(64).optional()
          .describe('IANA zone of the hour/weekday counts, e.g. "Europe/Berlin"; default UTC.'),
        includeTenants: z.boolean().optional()
          .describe('Add one row per signup (ids and dates, no domain) for joins by tenant id.'),
        excludeTenantIds: z.array(z.string().max(64)).max(20).optional()
          .describe('Own and test tenants to leave out of every figure; `excludedTenants` counts the matches.'),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_growth_metrics', args, async () => {
      try {
        const { days, timeZone, includeTenants, excludeTenantIds } = args;
        const query = buildQuery({ days, timeZone, includeTenants, excludeTenantIds: excludeTenantIds?.join(',') });
        const data = await apiFetch<GrowthMetricsResponse>(`/api/global/metrics/growth${query}`);
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.adminStream);
      } catch (error: unknown) {
        return toolError('get_growth_metrics', args, error);
      }
    })
  );

  // Tool: get_tenant_activity — platform scope (GA + Global Reader). Usage per signed-up customer tenant, as on
  // the GA page Tenant Activity. The shaping lives in tenant-activity-shape.ts; every figure is computed by the backend.
  if (ga) server.registerTool(
    'get_tenant_activity',
    {
      title: 'Tenant Activity',
      description:
        'Usage per signed-up customer tenant, as on the GA page Tenant Activity: the last N full UTC days through ' +
        'window.through (yesterday, or the day before until yesterday is aggregated) against the N days before; one ' +
        'enrollment is one session. Each tenant has one stage: neverEnrolled (no enrollment yet), dormant (enrolled, no ' +
        'activity in the last 30 days), new (first sessions in the window), declining (at least 5 enrollments in the ' +
        'previous window, at most half as many now), active (enrollments in the window) or quiet (active in the last 30 ' +
        'days, not in the window). Portal users are people with a portal visit in the window, counted in the home tenant ' +
        'of their token: an MSP admin counts in their own tenant, a service principal never. view=summary: totals, the ' +
        'daily series, the most active tenants and the head of each lifecycle list; view=ranking: the tenants with ' +
        'enrollments, most first; view=lifecycle: the new, declining, dormant and neverEnrolled lists, or one stage with ' +
        'stage=. Lists are cut to a fixed number of rows; total gives the full length. null = not computable, or not ' +
        'readable for portal figures.',
      inputSchema: {
        days: z.coerce.number().int().min(1).max(90).optional()
          .describe(daysDescription(30, 90)),
        view: z.enum(TENANT_ACTIVITY_VIEWS).optional().default('summary')
          .describe('Default summary.'),
        stage: z.enum(TENANT_ACTIVITY_STAGES).optional()
          .describe(`view=lifecycle only: that one stage, up to ${TENANT_ACTIVITY_CAPS.oneStage} rows (active and quiet too).`),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_tenant_activity', args, async () => {
      try {
        const { days, view, stage } = args;
        if (stage && view !== 'lifecycle') {
          return toolError('get_tenant_activity', args, new Error(
            `stage applies to view=lifecycle only; re-send with view=lifecycle and stage=${stage}.`));
        }
        const data = await apiFetch<GetTenantActivityResponse>(`/api/global/metrics/tenant-activity${buildQuery({ days })}`);
        return toolResultText(shapeTenantActivity(data, view, stage), MAX_RESULT_SIZE_CHARS.adminStream);
      } catch (error: unknown) {
        return toolError('get_tenant_activity', args, error);
      }
    })
  );

  // Tool 18: list_session_reports — Global Admin only; not registered for normal users.
  if (ga) server.registerTool(
    'list_session_reports',
    {
      title: 'List Session Reports',
      description:
        'List session reports submitted by tenant admins: user comments, screenshots, and agent logs for ' +
        'troubleshooting. Fetch one with get_session_report_download (blobName).',
      inputSchema: {
        tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated)),
        pageSize: z.coerce.number().int().min(1).max(1000).optional()
          .describe(pageSizeDescription(DEFAULT_FIRST_PAGE_SIZE)),
        continuation: ContinuationSchema.optional()
          .describe(CONTINUATION_DESCRIPTION),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('list_session_reports', args, async () => {
      try {
        const { tenantId, continuation } = args;
        const pageSize = pageSizeForCall(args.pageSize, continuation, DEFAULT_FIRST_PAGE_SIZE);
        const path = followNextLink(
          '/api/global/session-reports',
          { tenantId, pageSize },
          continuation,
          { pageSize },
        );
        const data = await apiFetch<SessionReportListResponse>(path);
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.adminStream);
      } catch (error: unknown) {
        return toolError('list_session_reports', args, error);
      }
    })
  );

  // ── Community rule submissions ────────────────────────────────────────
  // The submission id (12 hex chars, the session-report shape) is the handle for the whole
  // review: list → get → validate_rule / test_analyze_rule → review → repo commit → reseed.

  // Tool 18d: list_rule_submissions — platform scope (GA + Global Reader).
  if (ga) server.registerTool(
    'list_rule_submissions',
    {
      title: 'List Rule Submissions',
      description:
        'List custom gather/analyze rules that tenant admins submitted for the community pool, newest first, with ' +
        'the effective status (pending | approved | declined | withdrawn | published — "published" is derived: the ' +
        'approved rule\'s published id exists in the global catalog). Each row carries the submission id — pass it to ' +
        'get_rule_submission for the frozen rule, findings, fire stats and the repo-ready file.',
      inputSchema: {
        tenantId: TenantGuidSchema.optional().describe(tenantIdDescription(ga, delegated)),
        status: z.enum(RULE_SUBMISSION_STATUSES).optional()
          .describe('One effective status. "published" lists the approved submissions whose rule is live in the global catalog.'),
        pageSize: z.coerce.number().int().min(1).max(1000).optional()
          .describe(pageSizeDescription(DEFAULT_FIRST_PAGE_SIZE)),
        continuation: ContinuationSchema.optional()
          .describe(CONTINUATION_DESCRIPTION),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('list_rule_submissions', args, async () => {
      try {
        const { tenantId, continuation } = args;
        const pageSize = pageSizeForCall(args.pageSize, continuation, DEFAULT_FIRST_PAGE_SIZE);
        // "published" is not a stored status: ask the backend for the approved rows and keep the live ones.
        const wantsPublished = args.status === 'published';
        const status = wantsPublished ? 'approved' : args.status;
        const path = followNextLink(
          '/api/global/rule-submissions',
          { tenantId, status, pageSize },
          continuation,
          { pageSize },
        );
        const data = await apiFetch<RuleSubmissionListResponse>(path);
        if (wantsPublished) {
          const submissions = data.submissions.filter((s) => s.status === 'published');
          return toolResultText({ ...data, count: submissions.length, submissions }, MAX_RESULT_SIZE_CHARS.adminStream);
        }
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.adminStream);
      } catch (error: unknown) {
        return toolError('list_rule_submissions', args, error);
      }
    })
  );

  // Tool 18e: get_rule_submission — platform scope (GA + Global Reader).
  if (ga) server.registerTool(
    'get_rule_submission',
    {
      title: 'Get Rule Submission',
      description:
        'Everything a review needs for one submitted rule: the submission (submitter, comment, attribution, ' +
        'effective status, review fields), the frozen rule typed by kind (analyzeRule or gatherRule — pass it to ' +
        'validate_rule, and for analyze rules to test_analyze_rule against sessions of the submitting tenant), the ' +
        'pre-flight findings recorded at submit time, the rule\'s fire stats in the submitting tenant (frozen and live), ' +
        'the suggested reserved rule id (max+1 in the category, gaps are retired ids) and repoFile: the ready-to-commit ' +
        'file content plus its path under rules/. After approval, publishing is a repo commit of that file followed by ' +
        'reseed_rules_from_github; the status turns "published" once the id is in the global catalog.',
      inputSchema: {
        submissionId: z.string().trim().regex(/^[0-9a-f]{12}$/i).describe('The 12-character submission id.'),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_rule_submission', args, async () => {
      try {
        const data = await apiFetch<RuleSubmissionDetailResponse>(`/api/global/rule-submissions/${encodeURIComponent(args.submissionId)}`);
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
      } catch (error: unknown) {
        return toolError('get_rule_submission', args, error);
      }
    })
  );

  // Tool 18f: review_rule_submission — real Global Admin only (write).
  if (strictGa) server.registerTool(
    'review_rule_submission',
    {
      title: 'Review Rule Submission',
      description:
        'Record the decision on a submitted rule. approve needs publishedRuleId — the reserved ' +
        'built-in id the rule will ship under (ANALYZE-<CAT>-NNN / GATHER-<CAT>-NNN, three digits; take ' +
        'suggestedPublishedRuleId from get_rule_submission unless you have a reason not to) — and may set ' +
        'willBeAdapted when the published rule will differ from the submitted one. decline needs reviewComment. ' +
        'The comment is shown to the submitter in both cases. Transitions: pending → approved | declined; ' +
        'approved → declined while not yet published; a published submission is final. Approving does NOT publish: ' +
        'commit the repo file (get_rule_submission → repoFile), push, then reseed_rules_from_github.',
      inputSchema: {
        submissionId: z.string().trim().regex(/^[0-9a-f]{12}$/i).describe('The 12-character submission id.'),
        decision: z.enum(RULE_SUBMISSION_DECISIONS).describe('approve or decline.'),
        reviewComment: z.string().max(4000).optional()
          .describe('Shown to the submitter. Required for decline; for approve it explains the adaptation, if any.'),
        willBeAdapted: z.boolean().optional()
          .describe('approve only — the published rule will be adapted (generalised) before it ships.'),
        publishedRuleId: z.string().trim().optional()
          .describe('approve only — the reserved id the rule ships under; must be free in catalog, global partition and other approvals.'),
      },
      annotations: MUTATING,
    },
    async (args) => withToolTelemetry('review_rule_submission', args, async () => {
      try {
        const { submissionId, decision, reviewComment, willBeAdapted, publishedRuleId } = args;
        const data = await apiFetch<ReviewRuleSubmissionResponse>(
          `/api/global/rule-submissions/${encodeURIComponent(submissionId)}`,
          {
            method: 'PATCH',
            body: jsonBody<ReviewRuleSubmissionRequest>({ decision, reviewComment, willBeAdapted, publishedRuleId }),
          },
        );
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
      } catch (error: unknown) {
        return toolError('review_rule_submission', args, error);
      }
    })
  );

  // Tool 18h: delete_rule_submission — real Global Admin only (write). Test/demo rows, or a tenant's request.
  if (strictGa) server.registerTool(
    'delete_rule_submission',
    {
      title: 'Delete Rule Submission',
      description:
        'Hard-delete one rule submission so it disappears from the operator list and the submitting tenant\'s list ' +
        'alike. Not part of normal operations — for test and demo submissions, or when a tenant asks ' +
        'for removal. A rule already published from the submission stays in the repository and the catalog.',
      inputSchema: {
        submissionId: z.string().trim().regex(/^[0-9a-f]{12}$/i).describe('The 12-character submission id.'),
      },
      annotations: MUTATING,
    },
    async (args) => withToolTelemetry('delete_rule_submission', args, async () => {
      try {
        const data = await apiFetch<SuccessMessageResponse>(
          `/api/global/rule-submissions/${encodeURIComponent(args.submissionId)}`,
          { method: 'DELETE' },
        );
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
      } catch (error: unknown) {
        return toolError('delete_rule_submission', args, error);
      }
    })
  );

  // Tool 18g: reseed_rules_from_github — real Global Admin only (write): the publish step.
  if (strictGa) server.registerTool(
    'reseed_rules_from_github',
    {
      title: 'Reseed Rules From GitHub',
      description:
        'Pull the rule catalog of one kind from the public repository\'s main branch (rules/dist) into the global ' +
        'rule partition — the step that makes a committed and pushed community rule live for every tenant without a ' +
        'backend deploy. Also sunsets GitHub-sourced rules the repository no longer ships, so run it ' +
        'only after the push landed. Returns deleted/written counts; the proof of a publish is get_rule_submission ' +
        'showing status "published", not this count.',
      inputSchema: {
        type: z.enum(RULE_SUBMISSION_KINDS).describe('Which catalog to reseed: analyze or gather.'),
      },
      annotations: MUTATING,
    },
    async (args) => withToolTelemetry('reseed_rules_from_github', args, async () => {
      try {
        const data = await apiFetch<ReseedFromGitHubResponse>(
          `/api/rules/reseed-from-github?type=${encodeURIComponent(args.type)}`,
          { method: 'POST' },
        );
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
      } catch (error: unknown) {
        return toolError('reseed_rules_from_github', args, error);
      }
    })
  );

  // Tool 18h: get_maintenance_tasks — platform scope (GA + Global Reader): the maintenance catalog with
  // every task's cadence and last run, and the state of the run as a whole (D-460). Platform state, no tenant data.
  if (ga) server.registerTool(
    'get_maintenance_tasks',
    {
      title: 'Maintenance Tasks',
      description:
        'The platform maintenance catalog: every task in run order with group, description, cadence (periodHours 2 = ' +
        'every run of the 2-hour timer, 24 = daily at anchorHourUtc, null = on request only), acceptsDate, nextDueAt, ' +
        `consecutiveFailures and lastRun (runId, startedAt, durationMs, outcome: ${MAINTENANCE_TASK_OUTCOMES.join(' | ')}, ` +
        'summary, error). Only succeeded settles a period; partial = some elements failed (the summary names them). ' +
        'Plus runActive, lastRun (requested: task names, "all", or "due" for the timer; currentTask while it runs; ' +
        'interrupted = no finish and no lease holder) and lastSkipped (a request the lease turned away). A task row ' +
        'shows its latest run, which the next timer run replaces; the record of one run is its MaintenanceCompleted.',
      inputSchema: {},
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_maintenance_tasks', args, async () => {
      try {
        const data = await apiFetch<MaintenanceTasksResponse>('/api/maintenance/tasks');
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
      } catch (error: unknown) {
        return toolError('get_maintenance_tasks', args, error);
      }
    })
  );

  // Tool 18i: run_maintenance — real Global Admin only (write): queues a maintenance run of the named tasks or of
  // every task (D-460). The first tool on a 202/409 route: the 202 carries the runId, a 409 is an error with a hint.
  if (strictGa) server.registerTool(
    'run_maintenance',
    {
      title: 'Run Maintenance',
      description:
        'Queue a maintenance run of the named tasks (catalog order) or of every task (all=true). Answers at once with ' +
        'the runId and the task list; the run takes seconds to minutes in the background. Name the tasks you ' +
        'need: all=true includes the on-request repairs and several full scans (see get_maintenance_tasks). ' +
        'date (yyyy-MM-dd, at most yesterday UTC) points the tasks with acceptsDate at that ' +
        'day; the other tasks work on their usual day. Outcome: get_ops_events eventType=MaintenanceCompleted, the ' +
        'event whose details.runId is this run (failed, partial, skipped, deferred); get_maintenance_tasks shows ' +
        'progress. 409: another run holds the lease, wait as the error says. The 2-hour timer runs what is due ' +
        'by itself; run a task when it failed, runs on request only, or a day needs redoing.',
      inputSchema: {
        tasks: z.array(z.enum(MAINTENANCE_TASK_NAMES)).min(1).optional()
          .describe('The tasks to run. Give either tasks or all=true.'),
        all: z.boolean().optional().describe('true runs every task of the catalog, the on-request ones included.'),
        date: z.string().regex(/^\d{4}-\d{2}-\d{2}$/).optional()
          .describe('yyyy-MM-dd, at most yesterday (UTC): the day the date-taking tasks work on.'),
      },
      annotations: MUTATING,
    },
    async (args) => withToolTelemetry('run_maintenance', args, async () => {
      try {
        const queued = await apiFetch<TriggerMaintenanceResponse>('/api/maintenance/trigger', {
          method: 'POST',
          body: jsonBody<TriggerMaintenanceRequest>({ tasks: args.tasks, all: args.all ?? false, date: args.date }),
        });
        return toolResultText({
          ...queued,
          followUp: `Queued as run ${queued.runId}. Progress: get_maintenance_tasks (lastRun.currentTask). Outcome: ` +
            `get_ops_events eventType=MaintenanceCompleted, the event whose details.runId is ${queued.runId}.`,
        }, MAX_RESULT_SIZE_CHARS.small);
      } catch (error: unknown) {
        return toolError('run_maintenance', args, error);
      }
    })
  );

  // Tool 18j: session_data — real Global Admin only (write). action=copy copies one finished session into a tenant under
  // a new session id for demos; a call without planToken is the dry run and writes nothing.
  if (strictGa) server.registerTool(
    'session_data',
    {
      title: 'Session Data',
      description:
        'action=copy: copy one finished session into a tenant under a new session id, for demos. Without planToken ' +
        'it is a dry run that writes nothing and reports replacements (the identities found), unresolved (each needs a ' +
        'replacement), leaks, blockers, freeStrings (untouched text: read it for names), timeChanges and sessionRow; a ' +
        'clean plan carries planToken. The SAME arguments plus planToken write the copy (answer: verification); a ' +
        'changed body or source answers 409, the same token again alreadyCopied. Across tenants identities are always ' +
        'replaced, within one only with scrub=true. Check targetDomain: it names the receiving tenant.',
      inputSchema: {
        action: z.enum(SESSION_DATA_ACTIONS).describe('copy.'),
        sessionId: SessionIdSchema.describe('The session to copy.'),
        targetTenantId: TenantGuidSchema.describe('The receiving tenant.'),
        sourceTenantId: TenantGuidSchema.optional().describe('The session\'s tenant, if the lookup does not know the session.'),
        replacements: z.array(z.object({ from: z.string(), to: z.string() })).optional()
          .describe('On top of the dry run\'s suggestions: the same from overrides one, to equal to from keeps the value, ' +
                    'a new from is replaced everywhere (case-insensitive; letters-and-digits values as whole words).'),
        scrub: z.boolean().optional().describe('Within one tenant: replace identities too.'),
        namePool: z.array(z.string()).optional().describe('first.last names instead of the built-in pool.'),
        timeShiftDays: z.number().int().optional().describe('Move the session by whole days; not with startDate.'),
        startDate: z.string().regex(/^\d{4}-\d{2}-\d{2}$/).optional().describe('yyyy-MM-dd: the UTC day the session starts on.'),
        allowFuture: z.boolean().optional().describe('Accept session times after now.'),
        geo: z.object({ city: z.string(), region: z.string(), country: z.string(), latitude: z.number(), longitude: z.number() })
          .optional().describe('New location (two-letter country); drops the network operator.'),
        note: z.string().optional().describe('Operator note of the copy (the receiving tenant sees it).'),
        planToken: z.string().optional().describe('Token of a clean dry run; only with it is anything written.'),
      },
      annotations: MUTATING,
    },
    async (args) => withToolTelemetry('session_data', args, async () => {
      try {
        const { action: _action, sessionId, ...body } = args;
        const data = await apiFetch<SessionCopyResponse>(`/api/global/sessions/${encodeURIComponent(sessionId)}/copy`, {
          method: 'POST',
          body: jsonBody<SessionCopyRequest>(body),
          signal: AbortSignal.timeout(SESSION_DATA_TIMEOUT_MS),
        });
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.adminStream);
      } catch (error: unknown) {
        return toolError('session_data', args, error);
      }
    // replacements, namePool and note name the source's people and domains: the tool log keeps their count only.
    }, { replacements: 'keys', namePool: 'keys', note: 'drop', geo: 'keys' })
  );

  // Tool 18a: get_deployment_state — platform scope; every source but the device app's build
  // is a public endpoint, the tool saves the operator eight fetches and the drift arithmetic.
  if (ga) server.registerTool(
    'get_deployment_state',
    {
      title: 'Get Deployment State',
      description:
        'Live vs. CI-verified deploy state of all four components: backend (three apps on one build ' +
        'and manifest; each /api/health vs versions/backend.json, the device app via the portal API), ' +
        'web (portal /version.json vs versions/web.json), mcp (this ' +
        'server\'s own build vs versions/mcp.json) and agent (release manifest only — it runs on devices). ' +
        'A deploy writes its manifest only AFTER the live endpoint answered with that exact ' +
        'version + commit, so drift="drifted" means the running instance changed after a verified deploy ' +
        '(rollback, stale revision, failed restart) — the case a live-vs-git comparison cannot see. ' +
        'drift="unknown" carries a note naming the missing half; a manifest 404 means "never deployed since ' +
        'manifests exist", not an outage. Failed fetches appear under partialErrors. Commits are 7-char ' +
        'SHAs; compare them with your local git HEAD yourself (git merge-base --is-ancestor <commit> HEAD).',
      inputSchema: {},
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_deployment_state', args, async () => {
      try {
        const state = await collectDeploymentState(() => apiFetch<IngestHealthCheckResponse>('/api/health/ingest'));
        return toolResultText(state, MAX_RESULT_SIZE_CHARS.small);
      } catch (error: unknown) {
        return toolError('get_deployment_state', args, error);
      }
    })
  );

  // Tool 18b: get_session_report_download — platform scope; the report-ZIP counterpart of
  // get_session_diagnostics (same ticket model, its own ticket purpose and container).
  if (ga) server.registerTool(
    'get_session_report_download',
    {
      title: 'Get Session Report Download (Report ZIP)',
      description:
        'Returns a short-lived, ready-to-use download URL for one blob of the operator session-reports store: ' +
        'the report ZIP a tenant admin submitted (blobName from list_session_reports), the preserved copy of the ' +
        'session\'s diagnostics archive (diagnosticsBlobName, when the reporter attached it), or a diag-files report.\n\n' +
        'CLIENT REQUIREMENT: needs a client that can download files and run local file/shell tools (e.g. Claude ' +
        'Code); a pure chat client only gets a link a human can open.\n\n' +
        'HOW TO USE: download the ZIP from "downloadUrl" — NO auth header (short-lived signed ticket, ~10 min) — ' +
        'unzip it locally and read report-metadata.json first (reporter, comment, what was attached, export ' +
        'completeness), then session.csv / events.csv / ruleresults.csv / timeline.txt (what the reporter SAW), ' +
        'screenshots (view them as images) and any attached logs; nested agent-logs.zip / screenshots.zip inside ' +
        'must be unzipped too. A preserved diagnostics copy has the diag_zip_layout resource layout ' +
        '(get_resource(name="diag_zip_layout")). The backend never unzips or parses the archive.',
      inputSchema: {
        blobName: z.string().min(1).describe(
          'Flat blob name from list_session_reports: `blobName` (report ZIP, …_diag_request_….zip), ' +
          '`diagnosticsBlobName` (preserved diagnostics copy, …_diag_archive_….zip) or a diag-files report (…_diag_files_….zip).'),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_session_report_download', args, async () => {
      try {
        const { blobName } = args;
        const ticket = await apiFetch<DiagnosticsDownloadTicketResponse>('/api/global/session-reports/download-ticket', {
          method: 'POST',
          body: jsonBody<DownloadTicketRequest>({ blobName }),
        });

        if (!ticket?.url) {
          return toolError('get_session_report_download', args,
            new Error('Backend did not return a download URL for the report ticket.'));
        }
        const downloadUrl = ticket.url.startsWith('http') ? ticket.url : `${API_BASE_URL}${ticket.url}`;
        const kind = /_diag_archive_/.test(blobName) ? 'preserved-diagnostics'
          : /_diag_files_/.test(blobName) ? 'diag-files-report' : 'session-report';

        return toolResultText({
          available: true,
          blobName: ticket.blobName ?? blobName,
          kind,
          destination: ticket.destination,
          sizeBytes: ticket.sizeBytes ?? null,
          downloadUrl,
          expiresAt: ticket.expiresAt,
          instructions:
            'Download the ZIP from downloadUrl with NO auth header (short-lived signed ticket), unzip it locally ' +
            '(including nested agent-logs.zip / screenshots.zip), read report-metadata.json first and view screenshots ' +
            'as images. The reporter\'s comment there is the primary question; diff what they saw (session.csv, ' +
            'timeline.txt) against the live session (get_session_summary / get_session_events). The URL expires at ' +
            'expiresAt — re-call this tool for a fresh one.',
          ...(kind === 'preserved-diagnostics' ? { zipLayoutResource: 'get_resource(name="diag_zip_layout")' } : {}),
        }, MAX_RESULT_SIZE_CHARS.small);
      } catch (error: unknown) {
        return toolError('get_session_report_download', args, error);
      }
    })
  );

  // Tool 18b: list_session_annotations — platform scope (GA + Global Reader).
  if (ga) server.registerTool(
    'list_session_annotations',
    {
      title: 'List Session Annotations',
      description:
        'List human session annotations across tenants — the rule-quality evaluation stream. Each annotation is a ' +
        'per-session, per-lane row (lane = operator | tenantadmin | globaladmin) carrying a structured verdict ' +
        '(root_cause_confirmed | analysis_wrong | different_problem | inconclusive), an optional free-text note, the ' +
        'author, and a snapshot of the rule ids that had fired for the session at write time (ruleIds). ' +
        'Evaluate rule quality by filtering: verdict + ruleId → confirmed vs false-positive rate per rule; ' +
        'lane=globaladmin → the platform team\'s own labels.',
      inputSchema: {
        tenantId: TenantGuidSchema.optional().describe(tenantIdDescription(ga, delegated)),
        lane: z.enum(ANNOTATION_LANES).optional()
          .describe('Optional — filter to one annotation lane.'),
        verdict: z.enum(ANNOTATION_VERDICTS).optional()
          .describe('Optional — filter to one structured verdict.'),
        ruleId: z.string().optional()
          .describe('Optional — only annotations whose rule-id snapshot contains this rule (e.g. "ANALYZE-ESP-001").'),
        query: z.string().trim().min(1).max(200).optional()
          .describe('Optional — free-text search: case-insensitive substring over the note and the verdict ' +
            '(e.g. "wifi switch" finds every session someone described that way). Not matched against lane, author or rule ids.'),
        dateFrom: z.string().optional().describe('ISO 8601 UTC timestamp — inclusive lower bound on the last-updated time.'),
        dateTo: z.string().optional().describe('ISO 8601 UTC timestamp — exclusive upper bound on the last-updated time.'),
        pageSize: z.coerce.number().int().min(1).max(1000).optional()
          .describe(pageSizeDescription(DEFAULT_FIRST_PAGE_SIZE)),
        continuation: ContinuationSchema.optional()
          .describe(CONTINUATION_DESCRIPTION),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('list_session_annotations', args, async () => {
      try {
        const { tenantId, lane, verdict, ruleId, query, dateFrom, dateTo, continuation } = args;
        const pageSize = pageSizeForCall(args.pageSize, continuation, DEFAULT_FIRST_PAGE_SIZE);
        const path = followNextLink(
          '/api/global/session-annotations',
          { tenantId, lane, verdict, ruleId, q: query, dateFrom, dateTo, pageSize },
          continuation,
          { pageSize },
        );
        const data = await apiFetch<SessionAnnotationListResponse>(path);
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.adminStream);
      } catch (error: unknown) {
        return toolError('list_session_annotations', args, error);
      }
    })
  );

  // Tool 18c: annotate_session — real Global Admin only (write).
  if (strictGa) server.registerTool(
    'annotate_session',
    {
      title: 'Annotate Session',
      description:
        'Write the platform team\'s annotation on an enrollment session — a structured verdict about the analysis ' +
        'plus an optional note. Always writes the platform-internal "globaladmin" lane (never a ' +
        'tenant\'s own lanes), which tenant users cannot see. Use after debugging a session to label it: verdict ' +
        'root_cause_confirmed | analysis_wrong | different_problem | inconclusive. The backend stamps the author from ' +
        'your identity and snapshots the currently-fired rule ids onto the annotation for later rule-quality ' +
        'evaluation (list_session_annotations). Passing BOTH verdict and note as null clears the annotation. ' +
        'Re-annotating overwrites the previous verdict/note (first author + creation time are preserved).',
      inputSchema: {
        sessionId: SessionIdSchema.describe('Session UUID to annotate.'),
        tenantId: TenantGuidSchema.optional()
          .describe('Optional — the session\'s tenant. If omitted, auto-resolved from the session.'),
        verdict: z.enum(ANNOTATION_VERDICTS).nullable().optional()
          .describe('Structured verdict, or null. At least one of verdict/note must be non-null unless clearing.'),
        note: z.string().max(4096).nullable().optional()
          .describe('Free-text note (max 4096 chars), or null.'),
      },
      annotations: MUTATING,
    },
    async (args) => withToolTelemetry('annotate_session', args, async () => {
      try {
        const { sessionId, tenantId, verdict, note } = args;
        const query = tenantId ? `?tenantId=${encodeURIComponent(tenantId)}` : '';
        const data = await apiFetch<UpsertSessionAnnotationResponse | UpsertSessionAnnotationDeletedResponse>(`/api/sessions/${sessionId}/annotations/globaladmin${query}`, {
          method: 'PUT',
          body: jsonBody<UpsertSessionAnnotationRequest>({ verdict: verdict ?? undefined, note: note ?? undefined }),
        });
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
      } catch (error: unknown) {
        return toolError('annotate_session', args, error);
      }
    })
  );

  // ── Raw Data Tools ────────────────────────────────────────────────────

  // Tool 18: query_raw_events
  server.registerTool(
    'query_raw_events',
    {
      title: 'Query Raw Events',
      description:
        'Raw cross-session event query: the LITERAL stored Events rows — every column verbatim, PascalCase, incl. ' +
        'PartitionKey/RowKey/Timestamp. Deliberately unenriched: DataJson is the raw stored string (not parsed), ' +
        'Severity/Phase are raw ints, no decoded error meanings; for the enriched stream use get_session_events or ' +
        'search_events. Use it when search_events does not cover the time range or session scope, or for exact ' +
        'event-type filtering across many sessions. eventType may also be a gather rule\'s own outputEventType; an empty ' +
        'first-page result for a type outside the event_types catalog carries eventTypeNote with the closest built-in ' +
        'types. With a filter the tool auto-scans past empty pages: "count": 0 without ' +
        'nextLink means no matches; "moreToScan": true means the per-call scan budget was hit — continue with nextLink. ' +
        'pageSize is the index-scan cadence (one indexed session can contribute several events, so a page may hold ' +
        'more than pageSize). A page that ends early carries "partial": true — nothing is missing up to its nextLink. ' +
        'On a timeout the tool retries once with a halved pageSize on the same cursor and marks the page ' +
        '"retriedWithPageSize". startedAfter/startedBefore filter on the EVENT time (OccurredUtc, or the RowKey ' +
        'prefix on older rows), not on the storage-write "Timestamp" column, which storage migrations reset. ' +
        (ga ? 'With sessionId, tenantId may be omitted (auto-resolved from the session).' : ''),
      inputSchema: {
        tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated, 'Scope to one tenant; omit for cross-tenant or to auto-resolve from sessionId.')),
        sessionId: SessionIdSchema.optional().describe('Filter to a specific session'),
        eventType: z.string().optional().describe('Event type filter (e.g. "app_install_failed", "error_detected")'),
        severity: z.enum(EVENT_SEVERITIES).optional(),
        source: z.string().optional().describe('Filter by event source/app name (substring match)'),
        startedAfter: z.string().optional().describe('ISO 8601 datetime — only events after this'),
        startedBefore: z.string().optional().describe('ISO 8601 datetime — only events before this'),
        fields: z.string().optional()
          .describe('Keep-list of column names; PartitionKey + RowKey always kept. Columns: PartitionKey, RowKey, Timestamp (storage write time), OccurredUtc (event time), EventId, SessionId, TenantId, EventType, Severity (int), Source, Phase (int), Message, Sequence, DataJson (raw string), ReceivedAt, SentAt, OriginalTimestamp, TimestampClamped, CausedByTransitionStepIndex, CausedBySignalOrdinal. Default: all but DataJson on an unfiltered read; the full row on a filtered read (eventType/severity/source).'),
        pageSize: z.coerce.number().int().min(1).max(1000).optional()
          .describe(pageSizeDescription(DEFAULT_FIRST_PAGE_SIZE, 1000, 'Index rows walked per call. When the projection includes DataJson the ceiling is ' + RAW_EVENTS_PAYLOAD_PAGE_MAX + ' (default ' + RAW_EVENTS_PAYLOAD_PAGE_DEFAULT + '); a larger value is refused.')),
        continuation: ContinuationSchema.optional()
          .describe(CONTINUATION_DESCRIPTION),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('query_raw_events', args, async () => {
      try {
        const { tenantId: rawTenantId, sessionId, eventType, severity, source, startedAfter, startedBefore, fields: explicitFields, continuation } = args;
        const targeted = Boolean(eventType || severity || source);
        // A page that carries DataJson is bounded by rows × payload, not rows (measured over 30 d:
        // p90 3.3 KB, outliers 21-29 KB per row), so 1000 such rows exceed the cap many times over
        // while 1000 lean rows fit. Default and ceiling therefore follow the effective projection,
        // and an oversized request is refused BEFORE the backend does the work.
        const payload = rawEventsPayloadIncluded(explicitFields, continuation, targeted);
        const pageSize = pageSizeForCall(args.pageSize, continuation, payload ? RAW_EVENTS_PAYLOAD_PAGE_DEFAULT : DEFAULT_FIRST_PAGE_SIZE);
        if (payload) assertPayloadPageSize(effectivePageSize(pageSize, continuation));
        // Default projection follows intent — see leanFieldSelection (DataJson is the raw payload column).
        const { fields, leanDefaultApplied } = leanFieldSelection(explicitFields, continuation, targeted, LEAN_RAW_EVENT_FIELDS);
        const tenantId = enforceDelegatedTenantForPage(rawTenantId, continuation);
        const basePath = pickGlobalOrTenantPath('/api/global/raw/events', '/api/raw/events', tenantId);
        const path = followNextLink(
          basePath,
          { tenantId, sessionId, eventType, severity, source, startedAfter, startedBefore, fields, pageSize },
          continuation,
          { pageSize, fields },
        );
        // severity/source (and eventType/time on the single-session path) are post-filtered
        // in-memory, so a page can be empty while matches sit further ahead. Auto-exhaust
        // forward so the model isn't misled by an empty-but-continuable page. The server
        // bounds each page by its own scan budget; should a call still time out, retry once
        // with a halved pageSize on the same cursor instead of failing identically twice.
        const data = withEventTypeNote(
          await scanWithTimeoutFallback(path, basePath, effectivePageSize(pageSize, continuation)),
          eventType,
          !continuation && !severity && !source && !startedAfter && !startedBefore,
        );
        // Announce the omission in-band so a reader of the result knows DataJson exists and how to get it.
        return toolResultText(leanDefaultApplied ? { ...data, ...LEAN_RAW_EVENT_OMISSION } : data, MAX_RESULT_SIZE_CHARS.events);
      } catch (error: unknown) {
        return toolError('query_raw_events', args, error);
      }
    })
  );

  // Tool 19: query_raw_sessions
  server.registerTool(
    'query_raw_sessions',
    {
      title: 'Query Raw Sessions',
      description:
        'Returns the LITERAL stored SessionsIndex rows — every column verbatim, PascalCase, incl. ' +
        'PartitionKey/RowKey/Timestamp (e.g. OsEdition, OsDisplayVersion, ImeAgentVersion, GeoRegion/City/Loc, ' +
        'FailureSource, CurrentPhaseDetail, LastEventAt, ResumedAt, StalledAt, PlatformScriptCount, DeletionState, ...). ' +
        'For the curated/typed view (camelCase summary, durationSeconds, deviceProperties filtering) use ' +
        'search_sessions or get_session instead. For counting pass a lean projection such as ' +
        '`fields=Status,AgentVersion,StartedAt` (PartitionKey + RowKey are always kept).',
      inputSchema: {
        tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated)),
        status: z.enum(SESSION_STATUSES).optional(),
        startedAfter: z.string().optional().describe('ISO 8601 datetime'),
        startedBefore: z.string().optional().describe('ISO 8601 datetime'),
        serialNumber: z.string().optional(),
        agentVersion: z.string().optional().describe('Monitor Agent version (exact match, e.g. "2.0.626")'),
        agentVersionPrefix: z.string().optional()
          .describe('Monitor Agent version prefix (e.g. "2.0." matches every 2.0.x build). Mutually exclusive with agentVersion.'),
        imeAgentVersion: z.string().optional().describe('IME Agent version (exact match, e.g. "1.23.456.789")'),
        imeAgentVersionPrefix: z.string().optional()
          .describe('IME Agent version prefix (e.g. "1.23."). Mutually exclusive with imeAgentVersion.'),
        manufacturer: z.string().optional().describe('Hardware manufacturer (exact match)'),
        model: z.string().optional().describe('Hardware model (exact match)'),
        enrollmentType: z.enum(['v1', 'v2']).optional().describe('Enrollment rail'),
        deviceName: z.string().optional().describe('Device name (prefix match)'),
        osBuild: z.string().optional().describe('OS build (prefix match, e.g. "26100")'),
        geoCountry: z.string().optional().describe('Geo country code (exact match, e.g. "DE")'),
        isPreProvisioned: z.boolean().optional().describe('Filter pre-provisioned (white-glove) sessions'),
        isHybridJoin: z.boolean().optional().describe('Filter hybrid AAD-join sessions'),
        isSelfDeployingProfile: z.boolean().optional().describe('Filter self-deploying/kiosk profile sessions (CloudAssignedOobeConfig 0x20|0x40)'),
        isCloudPc: z.boolean().optional().describe('Filter Windows 365 Cloud PC sessions (agent-detected W365 markers, sticky-true; independent of ValidatedBy="CloudPc")'),
        connectionType: z.enum(['WiFi', 'Ethernet']).optional()
          .describe('Active network connection type ("WiFi" or "Ethernet", exact match on the indexed column; last emission wins). Sessions predating the projection lack the column and are excluded.'),
        groupTag: z.string().optional().describe('Autopilot group tag recorded at registration (AutopilotGroupTag; exact, case-insensitive)'),
        deviceEndpoint: z.string().optional().describe('Backend host the device reported to (DeviceEndpoint; exact, case-insensitive)'),
        fields: z.string().optional().describe('Keep-list of literal column names (case-insensitive, PascalCase, e.g. "Status,OsEdition,ImeAgentVersion,GeoCity"); PartitionKey + RowKey are always kept. Omit for the full raw row.'),
        pageSize: z.coerce.number().int().min(1).max(1000).optional()
          .describe(pageSizeDescription(DEFAULT_FIRST_PAGE_SIZE)),
        continuation: ContinuationSchema.optional()
          .describe(CONTINUATION_DESCRIPTION),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('query_raw_sessions', args, async () => {
      try {
        const { tenantId: rawTenantId, status, startedAfter, startedBefore, serialNumber, agentVersion, agentVersionPrefix,
          imeAgentVersion, imeAgentVersionPrefix, manufacturer, model, enrollmentType, deviceName, osBuild,
          geoCountry, isPreProvisioned, isHybridJoin, isSelfDeployingProfile, isCloudPc, connectionType, groupTag, deviceEndpoint, fields,
          continuation } = args;
        const pageSize = pageSizeForCall(args.pageSize, continuation, DEFAULT_FIRST_PAGE_SIZE);
        const tenantId = enforceDelegatedTenantForPage(rawTenantId, continuation);
        const basePath = pickGlobalOrTenantPath('/api/global/raw/sessions', '/api/raw/sessions', tenantId);
        const path = followNextLink(
          basePath,
          { tenantId, status, startedAfter, startedBefore, serialNumber, agentVersion, agentVersionPrefix,
            imeAgentVersion, imeAgentVersionPrefix, manufacturer, model, enrollmentType, deviceName, osBuild,
            geoCountry, isPreProvisioned, isHybridJoin, isSelfDeployingProfile, isCloudPc, connectionType, groupTag, deviceEndpoint, fields,
            pageSize },
          continuation,
          { pageSize, fields },
        );
        const data = await apiFetch<QueryRawSessionsResponse>(path);
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.sessions);
      } catch (error: unknown) {
        return toolError('query_raw_sessions', args, error);
      }
    })
  );

  // ── Admin Diagnostic Tools ────────────────────────────────────────────
  // Security note: query_table and query_backend_logs accept arbitrary OData/KQL
  // expressions AND can read secret-bearing tables (e.g. TenantConfiguration). They are
  // therefore gated on `strictGa` (real Global Admin only), NOT the broader platform scope —
  // a read-only GlobalReader must not bypass the config-secret redaction via raw table access.
  // The backend endpoints (global/raw/tables, global/raw/logs) are GlobalAdminOnly to match.

  // Tool 20: list_tables — Global Admin only; not registered for normal users.
  if (strictGa) server.registerTool(
    'list_tables',
    {
      title: 'List Tables',
      description: 'List all available Azure Table Storage tables that can be queried via query_table.',
      inputSchema: {},
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('list_tables', args, async () => {
      try {
        const data = await apiFetch<ListRawTablesResponse>('/api/global/raw/tables');
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
      } catch (error: unknown) {
        return toolError('list_tables', args, error);
      }
    })
  );

  // Tool 21: query_table — Global Admin only; not registered for normal users.
  if (strictGa) server.registerTool(
    'query_table',
    {
      title: 'Query Table',
      description:
        'Query any Azure Table Storage table directly with OData filters. Table names come from list_tables — a guessed ' +
        'name is a NotFound, not an empty result. Useful for TenantConfiguration, RuleResults, or any raw data where no ' +
        'specialized tool exists. Full TableEntity rows can be 1 KB+ each, so pass a lean `fields=` keep-list for ' +
        'counting; a follow-up page keeps it.',
      inputSchema: {
        tableName: z.string().describe('Table name (e.g. "Sessions", "Events", "RuleResults", "TenantConfiguration")'),
        partitionKey: z.string().optional().describe('Filter by exact partition key (usually TenantId)'),
        rowKeyPrefix: z.string().optional().describe('Filter by row key prefix'),
        filter: z.string().optional().describe('OData filter expression (e.g. "Status eq \'Failed\'")'),
        fields: z.string().optional()
          .describe('Comma-separated column names to keep (e.g. "PartitionKey,RowKey,Status", case-insensitive); other ' +
                    'columns are dropped server-side. PartitionKey and RowKey are always kept.'),
        pageSize: z.coerce.number().int().min(1).max(1000).optional()
          .describe(pageSizeDescription(DEFAULT_FIRST_PAGE_SIZE)),
        continuation: ContinuationSchema.optional()
          .describe(CONTINUATION_DESCRIPTION),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('query_table', args, async () => {
      try {
        const { tableName, partitionKey, rowKeyPrefix, filter, fields, continuation } = args;
        const pageSize = pageSizeForCall(args.pageSize, continuation, DEFAULT_FIRST_PAGE_SIZE);
        const basePath = `/api/global/raw/tables/${encodeURIComponent(tableName)}`;
        // The backend projects fields= and echoes it in its nextLink, so a continuation keeps the
        // projection unless this call passes a new one.
        const path = followNextLink(
          basePath,
          { partitionKey, rowKeyPrefix, filter, fields, pageSize },
          continuation,
          { pageSize, fields },
        );
        const data = await apiFetch<QueryRawTableResponse>(path);
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.rawTable);
      } catch (error: unknown) {
        return toolError('query_table', args, error);
      }
    })
  );

  // Tool 22: query_backend_logs — Global Admin only; not registered for normal users.
  if (strictGa) server.registerTool(
    'query_backend_logs',
    {
      title: 'Query Platform Logs (KQL)',
      description:
        'Run a KQL query against one of the platform telemetry stores. ' +
        'The query is forwarded VERBATIM (same REST API as az monitor app-insights/log-analytics query); ' +
        'the result is the Kusto shape `tables[].columns/rows` plus `source`, `budgetSeconds`, `elapsedMs` and — ' +
        'when the store cut the result (size cap, shard timeout) — `partial: true` with `partialReason`. ' +
        'Sources: "backend" (default) = the API\'s Application Insights: requests (one canonical row per HTTP call, ' +
        'customDimensions.Source == \'WorkerMiddleware\'), traces, exceptions, customEvents, dependencies; ' +
        '"web" = the portal\'s Application Insights: pageViews, browser customEvents, browserTimings, client dependencies; ' +
        '"mcp" = the MCP Container App\'s Log Analytics workspace: ContainerAppConsoleLogs_CL (Log_s is the raw JSON ' +
        'line — parse_json(Log_s)) and ContainerAppSystemLogs_CL. ' +
        'Budget: the backend runs the query for at most budgetSeconds and answers 504 with a hint when exceeded — ' +
        'there is no continuation (Kusto has none): narrow the timespan, aggregate with summarize, cap rows with take. ' +
        'Both `timespan` and any ago() in the query bound the window; keep them consistent. Write string literals in ' +
        'single quotes (the call is JSON).',
      inputSchema: {
        query: z.string().describe('KQL query (e.g. "traces | where message contains \'error\' | take 50")'),
        timespan: z.string().optional().default('PT1H').describe('ISO 8601 duration (default: PT1H = last 1 hour). Examples: PT30M, PT6H, P1D, P7D'),
        source: z.enum(LOG_SOURCES).optional().default('backend')
          .describe('Telemetry store: backend (API App Insights, default), web (portal App Insights), mcp (MCP Container App Log Analytics).'),
        budgetSeconds: z.coerce.number().int().min(5).max(180).optional().default(30)
          .describe('Server-side wall-clock budget for the query (5-180, default 30). Raise it for multi-day summarize scans instead of retrying a timeout.'),
      },
      annotations: READ_ONLY_OPEN,
    },
    async (args) => withToolTelemetry('query_backend_logs', args, async () => {
      try {
        const budget = args.budgetSeconds ?? 30;
        const data = await apiFetch<QueryBackendLogsResponse>('/api/global/raw/logs', {
          method: 'POST',
          body: jsonBody<LogQueryRequest>({ query: args.query, timespan: args.timespan, source: args.source, budgetSeconds: budget }),
          // The backend enforces the budget; the client only needs to outlast it (token mint + transfer margin).
          signal: AbortSignal.timeout((budget + 15) * 1000),
        });
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.rawTable);
      } catch (error: unknown) {
        return toolError('query_backend_logs', args, error);
      }
    })
  );

  // ── Tenant-config write surface (transactional) ───────────────────────
  // Security note: all five tools are strictGa (real Global Admin only). Backend backing per
  // route (EndpointAccessPolicyCatalog): GET .../backups and POST .../revert are GlobalAdminOnly;
  // PATCH config/{tenantId}/fields is TenantAdminOrGA and GET config/{tenantId} is MemberRead
  // (secrets redacted for non-admins) — for those two the strictGa registration is the MCP-side
  // decision to keep the operator config surface off the Reader/tenant catalog, NOT a claim that
  // the backend would refuse a tenant admin on the same URL with their own token.
  // get_tenant_config is read-only but ALSO strictGa: its full-config view (even redacted)
  // exposes operational settings no Reader needs.
  // The write flow is transactional server-side: fail-closed pre-write snapshot →
  // ETag-conditional write → re-read → verify that EXACTLY the intended fields
  // changed → automatic rollback on drift. Every change is revertible.

  if (strictGa) server.registerTool(
    'get_tenant_config',
    {
      title: 'Get Tenant Configuration',
      description:
        'Read a tenant\'s full configuration (all ~90 settings). ' +
        'Secrets (webhook URLs, SAS URLs, custom headers) are ALWAYS redacted to "***REDACTED***" in this view — ' +
        'never copy a redacted placeholder into update_tenant_config; provide the real value or leave the field out. ' +
        'Use this before update_tenant_config to see current values and exact field names.',
      inputSchema: {
        tenantId: TenantGuidSchema.describe('Tenant ID (GUID) whose configuration to read.'),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_tenant_config', args, async () => {
      try {
        // view=redacted is load-bearing: without it the backend serves a GA the
        // clear-text secrets, which must never enter model context (pinned by
        // security-guards tests).
        // X-Tenant-Config asks for the stored row: the backend caches a configuration per
        // instance, and this read is how a caller checks what update_tenant_config just wrote.
        const data = await apiFetch<TenantConfiguration>(
          `/api/config/${encodeURIComponent(args.tenantId)}?view=redacted`,
          { headers: { 'X-Tenant-Config': 'stored' } });
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
      } catch (error: unknown) {
        return toolError('get_tenant_config', args, error);
      }
    })
  );

  if (strictGa) server.registerTool(
    'get_tenant_config_schema',
    {
      title: 'Get Tenant Config Field Schema',
      description:
        'Field schema of the tenant configuration for update_tenant_config: every field\'s exact name (camelCase), ' +
        'JSON type (string/boolean/integer/number), nullability (nullable ⇒ an explicit JSON null clears it), ' +
        'format hints ("json" = a JSON document passed AS A STRING, "date-time" = ISO 8601 string), whether it is ' +
        'writable (with the reason when not), and which fields a revert preserves by default. Tenant-independent — ' +
        'call it ONCE before composing an update_tenant_config patch so field names and value types are right on ' +
        'the first attempt. Generated server-side from the live model; never guess types instead of calling this.',
      inputSchema: {},
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_tenant_config_schema', args, async () => {
      try {
        const data = await apiFetch<GetTenantConfigFieldsSchemaResponse>('/api/config/fields-schema');
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
      } catch (error: unknown) {
        return toolError('get_tenant_config_schema', args, error);
      }
    })
  );

  if (strictGa) server.registerTool(
    'update_tenant_config',
    {
      title: 'Update Tenant Configuration',
      description:
        'Change specific fields of a tenant\'s configuration — transactional and verified. ' +
        'Pass ONLY the fields to change (camelCase or PascalCase); omitted fields stay untouched; an explicit JSON ' +
        'null clears a nullable field. The backend snapshots the row first (fail-closed), writes conditionally, ' +
        're-reads, and verifies that exactly the intended fields changed — on any drift it rolls back automatically. ' +
        'Not writable here (400 with the field name): identity (tenantId/domainName), plan/trial fields ' +
        '(dedicated endpoints), homedAppClientId / auth provenance / onboarded* (system-owned), lastUpdated/updatedBy ' +
        '(stamped server-side). Response: applied field names, a masked diff, and the backupId for ' +
        'revert_tenant_config. Never send "***REDACTED***" values.',
      inputSchema: {
        tenantId: TenantGuidSchema.describe('Tenant ID (GUID) whose configuration to change.'),
        fields: z.record(z.string(), z.unknown())
          .describe('Object of fieldName → newValue for ONLY the fields to change (e.g. {"dataRetentionDays": 90}). ' +
                    'Field names, JSON types and writability come from get_tenant_config_schema; get_tenant_config ' +
                    'shows the CURRENT values but not the full field set, so it cannot tell you what is writable.'),
        reason: z.string().min(1)
          .describe('REQUIRED: why this change is being made. Stored with the backup snapshot and the audit log entry.'),
      },
      annotations: MUTATING,
    },
    async (args) => withToolTelemetry('update_tenant_config', args, async () => {
      try {
        const data = await apiFetch<TenantConfigPatchOutcomeResponse>(`/api/config/${encodeURIComponent(args.tenantId)}/fields`, {
          method: 'PATCH',
          body: jsonBody<PatchTenantConfigurationFieldsRequest>({ fields: args.fields, reason: args.reason }),
        });
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
      } catch (error: unknown) {
        return toolError('update_tenant_config', args, error);
      }
    // `fields` carries the REAL clear-text values (webhook/SAS URLs, custom
    // headers). Tool logging records only the field names — values live in the
    // GA-gated backup snapshot and audit log, never in the container log stream.
    }, { fields: 'keys' })
  );

  if (strictGa) server.registerTool(
    'list_tenant_config_backups',
    {
      title: 'List Tenant Config Backups',
      description:
        'List a tenant\'s pre-write configuration snapshots, newest first. ' +
        'Every config write (portal, plan changes, MCP patches) snapshots the row beforehand; the newest 2 are kept. ' +
        'Returns metadata only — backupId, when, who, source, reason, and a masked field diff (never raw values). ' +
        'Use a backupId with revert_tenant_config to roll a tenant back.',
      inputSchema: {
        tenantId: TenantGuidSchema.describe('Tenant ID (GUID) whose backups to list.'),
        max: z.coerce.number().int().min(1).max(25).optional()
          .describe('Maximum snapshots to return (default 25 — pruning keeps only the newest 2 anyway).'),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('list_tenant_config_backups', args, async () => {
      try {
        const query = args.max != null ? `?max=${encodeURIComponent(String(args.max))}` : '';
        const data = await apiFetch<ListTenantConfigBackupsResponse>(`/api/config/${encodeURIComponent(args.tenantId)}/backups${query}`);
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
      } catch (error: unknown) {
        return toolError('list_tenant_config_backups', args, error);
      }
    })
  );

  if (strictGa) server.registerTool(
    'revert_tenant_config',
    {
      title: 'Revert Tenant Configuration',
      description:
        'Restore a tenant\'s configuration from a named pre-write snapshot. ' +
        'The revert snapshots the CURRENT state first, so a revert is itself revertible — which is exactly why ' +
        'backupId is required and there is no "latest" default: a repeated revert without an id would restore the ' +
        'snapshot the previous revert just created and undo it. Reverting the same backupId twice is a no-op. ' +
        'Protected fields (plan/trial, homedAppClientId, auth provenance, onboarded*) keep their CURRENT values ' +
        'unless includeProtectedFields is explicitly true — time-traveling those via an old snapshot is almost ' +
        'never intended. Same transactional verify-and-rollback machinery as update_tenant_config.',
      inputSchema: {
        tenantId: TenantGuidSchema.describe('Tenant ID (GUID) whose configuration to revert.'),
        backupId: z.string().min(1)
          .describe('REQUIRED: the snapshot to restore — from list_tenant_config_backups, or the backupId an ' +
                    'update_tenant_config response returned. Never omitted: see the description.'),
        includeProtectedFields: z.boolean().optional()
          .describe('DANGEROUS, default false: also restore plan/trial, homedAppClientId and auth-provenance fields ' +
                    'from the snapshot. Only set when the snapshot\'s values for those are explicitly wanted.'),
        reason: z.string().min(1)
          .describe('REQUIRED: why this revert is being made. Stored with the new backup and the audit log entry.'),
      },
      annotations: MUTATING,
    },
    async (args) => withToolTelemetry('revert_tenant_config', args, async () => {
      try {
        const data = await apiFetch<TenantConfigPatchOutcomeResponse>(`/api/config/${encodeURIComponent(args.tenantId)}/revert`, {
          method: 'POST',
          body: jsonBody<RevertTenantConfigurationRequest>({
            backupId: args.backupId,
            includeProtectedFields: args.includeProtectedFields ?? false,
            reason: args.reason,
          }),
        });
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
      } catch (error: unknown) {
        return toolError('revert_tenant_config', args, error);
      }
    })
  );

  // Tool: get_rule_stats
  server.registerTool(
    'get_rule_stats',
    {
      title: 'Rule Statistics',
      description:
        'Rule firing statistics for analyze and gather rules: which rules fire most often, hit rates ' +
        '(fires/evaluations), and daily trends. Use to identify commonly triggered rules, optimize rule definitions, ' +
        'or understand tenant-specific failure patterns. ' +
        'The tenant-scoped response also carries "regressions": active rule-frequency regression episodes ' +
        '(analyze rules whose 7-day hit rate rose >=2x over their 28-day baseline with disjoint Wilson ' +
        'intervals) incl. window/baseline counts and an optional dimension concentration — correlation ' +
        'only, never causal' + (ga ? '; the cross-tenant response has none' : '') + '. ' +
        'Per-rule daily trend rows are OMITTED by default (one row per rule per day); includeTrends=true returns ' +
        'them — then also pass a tight `startDate`/`endDate` window (7 days is usually plenty) and/or `ruleType`.',
      inputSchema: {
        tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated)),
        ruleType: z.enum(['analyze', 'gather']).optional().describe('Filter by rule type'),
        startDate: z.string().optional().describe('Start date (YYYY-MM-DD). Defaults to 30 days ago.'),
        endDate: z.string().optional().describe('End date (YYYY-MM-DD). Defaults to today.'),
        includeTrends: z.boolean().optional().describe(
          'Default false: include per-rule daily trend rows (date/fireCount/evaluationCount). ' +
          'Combine with a narrow date window to stay under the response cap.'),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_rule_stats', args, async () => {
      try {
        const tenantId = enforceDelegatedTenant(args.tenantId);
        const params: Record<string, string | undefined> = {
          startDate: args.startDate,
          endDate: args.endDate,
          ruleType: args.ruleType,
        };
        if (tenantId) params.tenantId = tenantId;
        const prefix = pickGlobalOrTenantPath('/api/global/metrics', '/api/metrics', tenantId);
        const data = await apiFetch<RuleStatsResponse & { trendsNote?: string }>(`${prefix}/rule-stats${buildQuery(params)}`);
        // The per-rule daily trend arrays are the size driver (one row per rule
        // per day; a 30-day platform-scope response reaches 150k+ chars and gets
        // host-truncated). Aggregates stay intact — trends only on request.
        // (Dropping `trend` and adding `trendsNote` is this tool's OUTPUT contract,
        // layered on the wire type — hence the Partial view for the delete.)
        if (!args.includeTrends && Array.isArray(data?.rules)) {
          for (const rule of data.rules) delete (rule as Partial<RuleStatsRuleAggregate>).trend;
          data.trendsNote = 'Per-rule daily trend rows omitted. Re-call with includeTrends=true (plus a narrow startDate/endDate window) to include them.';
        }
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
      } catch (error: unknown) {
        return toolError('get_rule_stats', args, error);
      }
    })
  );

  // Tool: get_vulnerability_summary
  server.registerTool(
    'get_vulnerability_summary',
    {
      title: 'Vulnerability Summary',
      description:
        'Fleet CVE exposure: affected devices, distinct CVE and product counts, ' +
        'KEV (CISA Known-Exploited) count and devices, severity and priority breakdowns (act/attend/track), the top CVEs ' +
        'by affected devices (every KEV CVE added even below topN) and topSoftware: the most exposed products ' +
        '(by CPE vendor:product, KEV products always added) with device, CVE and KEV counts, worst severity and ' +
        'priority and their most urgent CVEs. Each CVE carries cvssScore/cvssSeverity, isKev, epssScore (FIRST EPSS: ' +
        'probability of exploitation within 30 days, 0-1, null = unscored) and priority ("act" = in CISA KEV, ' +
        '"attend" = EPSS >= 0.1 or CVSS >= 9.0, "track" = the rest): rank remediation by priority, then EPSS, ' +
        'not by CVSS alone. ' +
        (ga ? 'The cross-tenant overview also returns the affected tenant count. ' : '') +
        'Self-updating software (e.g. browsers) counts only with includeSelfUpdating=true; selfUpdatingSoftware / ' +
        'selfUpdatingAffectedSessions say how much is left out. The index holds per product and device every KEV CVE ' +
        'and the five most urgent others, which is what distinctCves counts. Devices of one CVE: ' +
        'search_sessions_by_cve. "truncated": the index scan hit its cap, counts are a lower bound (narrow with tenantId). ' +
        'Empty = no findings (scanning may be off), not "not affected".',
      inputSchema: {
        tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated)),
        days: z.coerce.number().int().min(1).max(365).optional().default(30)
          .describe(daysDescription(30, 365, 'Filters CVEs by detection time.')),
        topN: z.coerce.number().int().min(1).max(100).optional().default(20)
          .describe('How many top CVEs to return, ranked by affected device count (1-100, default 20); also sizes topSoftware (at most 20).'),
        includeSelfUpdating: z.boolean().optional().default(false)
          .describe('Count self-updating software too.'),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_vulnerability_summary', args, async () => {
      try {
        const { tenantId: rawTenantId, days, topN, includeSelfUpdating } = args;
        const tenantId = enforceDelegatedTenant(rawTenantId);
        const prefix = pickGlobalOrTenantPath('/api/global/metrics/vulnerability', '/api/metrics/vulnerability', tenantId);
        const data = await apiFetch<CveExposureSummary>(
          `${prefix}${buildQuery({ tenantId, days, topN, includeSelfUpdating: includeSelfUpdating || undefined })}`);
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
      } catch (error: unknown) {
        return toolError('get_vulnerability_summary', args, error);
      }
    })
  );

  // Tool: get_app_install_metrics — per-app install health over a time window.
  // Registered for ALL callers; role-aware routing (mirrors get_usage_metrics) unlocks the
  // MemberRead tenant endpoint for non-GA instead of a blanket 403.
  server.registerTool(
    'get_app_install_metrics',
    {
      title: 'App Install Metrics',
      description:
        'Get aggregated app-install health for Autopilot enrollments over a time window: the top failing apps ' +
        '(with failure counts, failure rate, and their most common failure codes), the slowest apps by average ' +
        'install duration (durations measure the FINAL install attempt — the IME processes the app list in ' +
        'multiple passes, and evaluation passes / time queued behind other apps are not counted; rows written ' +
        'before 2026-08 carry the old first-observation-to-last-terminal span), and a fleet "deliveryOptimization" ' +
        'rollup — total bytes downloaded and how much came ' +
        'from peers / Microsoft Connected Cache (MCC) vs. the CDN, plus a peerOffloadPercent (bandwidth saved by ' +
        'not pulling from the internet). Every app group carries its install channel in "source": "ime" for Intune ' +
        'apps, "realmjoin" for packages the RealmJoin agent installed (their version is the package version). ' +
        'Use this to answer "which app breaks or slows down my enrollments?" and ' +
        '"how much install bandwidth is served locally?".',
      inputSchema: {
        tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated, undefined, 'Ignored — metrics are scoped to your tenant.')),
        days: z.coerce.number().int().min(1).max(365).optional().default(30)
          .describe(daysDescription(30, 365, 'Filters apps by install StartedAt.')),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_app_install_metrics', args, async () => {
      try {
        const { tenantId: rawTenantId, days } = args;
        const tenantId = enforceDelegatedTenant(rawTenantId);
        // GA → /api/global/metrics/app (tenantId is a filter); Tenant-Admin → /api/metrics/app
        // (JWT-scoped; tenantId ignored).
        const path = pickGlobalOrTenantPath('/api/global/metrics/app', '/api/metrics/app', tenantId);
        const data = await apiFetch<AppMetricsResponse>(`${path}${buildQuery({ tenantId, days })}`);
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
      } catch (error: unknown) {
        return toolError('get_app_install_metrics', args, error);
      }
    })
  );

  // Tool: get_time_attribution — F1 "where did the enrollment time go?" (insights spec §F1).
  // Two modes over PRE-COMPUTED rows (nothing derived at request time): a per-session
  // breakdown, or the fleet's rolling 30-day rollup per enrollment class. Registered for ALL
  // callers with the usual role-aware routing.
  server.registerTool(
    'get_time_attribution',
    {
      title: 'Enrollment Time Attribution',
      description:
        'Answer "where did the enrollment time go?". Two modes: pass sessionId for one terminal session\'s ' +
        'time breakdown — wall-clock partition into device_prep / esp_apps / os_update / awaiting_sign_in / ' +
        'identity_hello / user_esp / waiting_for_realmjoin / realmjoin / desktop_handoff spans plus an EXPLICIT ' +
        'unattributed remainder (sums are exact ' +
        'against the session\'s authoritative duration; the WhiteGlove pause is excluded by design; os_update = the ' +
        'OOBE quality update, its outcome, installed and not installed KBs and restarts in osUpdates; ' +
        'awaiting_sign_in = after that update\'s restart until the user is back; waiting_for_realmjoin = only ' +
        'RealmJoin was left and had not begun, realmjoin = its deployment from then on, outcome and packages in ' +
        'realmJoin), the ESP-blocking app install ' +
        'intervals with critical-path occupancy (an app\'s seconds = its ACTIVE install time summed across all ' +
        'IME passes/attempts — deliberately broader than get_app_install_metrics\' final-attempt duration, ' +
        'because a failed attempt and an evaluation pass still occupied the critical path), reboot outage ' +
        'spans, and data-quality flags. Omit sessionId ' +
        'for the fleet rollup: rolling 30-day median/p75/p90 per segment per enrollment class (classes are ' +
        'never mixed), the sessions with RealmJoin and those that waited for it in vain, plus the top ' +
        'time-consuming ESP-blocking apps with "up to" what-if savings bounds. ' +
        'breakdown=null means the session has no computable attribution (pre-feature, non-terminal, or ' +
        'Incomplete) — that is "unknown", never zero.',
      inputSchema: {
        sessionId: SessionIdSchema.optional()
          .describe('Session (GUID) whose breakdown to fetch. Omit for the fleet rollup.'),
        tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated,
          'Session mode: the session\'s tenant. Fleet mode: scope to one tenant; omit for cross-tenant.',
          'Ignored — data is scoped to your tenant.')),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_time_attribution', args, async () => {
      try {
        const { sessionId, tenantId: rawTenantId } = args;
        const tenantId = enforceDelegatedTenant(rawTenantId);
        if (sessionId) {
          const data = await apiFetch<GetSessionTimeAttributionResponse>(`/api/sessions/${sessionId}/time-attribution${buildQuery({ tenantId })}`);
          return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
        }
        const path = pickGlobalOrTenantPath('/api/global/metrics/time-attribution', '/api/metrics/time-attribution', tenantId);
        const data = await apiFetch<TimeAttributionMetricsResponse>(`${path}${buildQuery({ tenantId })}`);
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.adminStream);
      } catch (error: unknown) {
        return toolError('get_time_attribution', args, error);
      }
    })
  );

  // Tool: get_device_history — F2 device history / First-Time-Right (insights spec §F2).
  // Two modes over rows the terminal seam + maintenance sweep maintain (journey semantics are
  // server-side; nothing is re-derived here): a per-device terminal-enrollment chain by serial
  // number, or the fleet FTR rollup. Registered for ALL callers with role-aware routing —
  // same placement as get_time_attribution.
  server.registerTool(
    'get_device_history',
    {
      title: 'Device Enrollment History & First-Time-Right',
      description:
        'Answer "how often did this device retry?" and "how many devices enrolled right on the first try?". ' +
        'Two modes: pass serialNumber for one device\'s enrollment history — the chain of its terminal ' +
        'sessions (Succeeded/Failed/Incomplete; capped at the 20 most recent) with per-attempt status, ' +
        'timestamps, the session\'s authoritative durationSeconds (WhiteGlove pause excluded; Incomplete has ' +
        'none), plus derived journey counts (a journey = attempts until the first success; a >30-day gap ' +
        'starts a new journey). history=null means no recorded history (unknown device, placeholder serial). ' +
        'Omit serialNumber for the fleet First-Time-Right rollup: daily completed-journey and ' +
        'first-time-right counts (additive — window rate = ratio of sums), attempt histogram, junk-serial ' +
        'exclusion disclosure, and the repeat-devices list (devices whose current journey took ≥2 attempts). ' +
        'Open journeys (device not successfully enrolled yet, incl. WhiteGlove awaiting its user session) ' +
        'never count toward FTR. ' +
        (ga ? 'The cross-tenant fleet rollup has no repeat-devices list.' : ''),
      inputSchema: {
        serialNumber: z.string().min(1).max(128).optional()
          .describe('Device serial number (trimmed, case-insensitive). Omit for the fleet FTR rollup.'),
        days: z.coerce.number().int().min(1).max(365).optional()
          .describe(daysDescription(30, 365, 'Fleet mode only.')),
        tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated,
          'Device mode: the device\'s tenant. Fleet mode: scope to one tenant; omit for cross-tenant.',
          'Ignored — data is scoped to your tenant.')),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_device_history', args, async () => {
      try {
        const { serialNumber, days, tenantId: rawTenantId } = args;
        const tenantId = enforceDelegatedTenant(rawTenantId);
        if (serialNumber) {
          // Member route with TenantScoping.QueryParam — the same route serves every role;
          // a GA/delegated caller passes tenantId for cross-tenant reads.
          const data = await apiFetch<GetDeviceHistoryResponse>(`/api/metrics/device-history${buildQuery({ serialNumber, tenantId })}`);
          return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
        }
        const path = pickGlobalOrTenantPath('/api/global/metrics/device-journeys', '/api/metrics/device-journeys', tenantId);
        const data = await apiFetch<DeviceJourneyMetricsResponse>(`${path}${buildQuery({ tenantId, days })}`);
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.adminStream);
      } catch (error: unknown) {
        return toolError('get_device_history', args, error);
      }
    })
  );

  // Tool: get_peer_benchmark — the organization next to the other organizations of each comparison group.
  // Registered for ALL callers: one MemberRead route with TenantScoping.QueryParam serves every role, and the
  // backend decides who sees the comparison (404 PeerBenchmarkNotAvailable otherwise).
  server.registerTool(
    'get_peer_benchmark',
    {
      title: 'Peer Benchmark',
      description:
        'How does this organization compare with other organizations? Per comparison group: its median duration of ' +
        'succeeded enrollments (seconds, without the wait for RealmJoin to begin), success rate and first-time-right ' +
        'rate, each next to the typical organization (median of the others), their middle half (p25-p75) and ' +
        'betterThanPct (share of organizations it beats; lower is better for durations and counts, higher for rates). ' +
        'Groups never mix: enrollment class by join type, Cloud PCs apart, virtual machines in no group. Entra-joined ' +
        'user-driven and pre-provisioning: last 30 days, at least 20 succeeded enrollments per organization; every ' +
        'other group 60 days and 10. Each figure combines at least 10 other organizations; their number is never ' +
        'reported (smallGroup: few so far, the typical value can still shift). notCompared says why a group has no ' +
        'comparison; details only when detailsIncluded. viewOnly: its figures include its virtual machines (every group ' +
        '60 days and 10) and count for no other organization. Recomputed daily.',
      inputSchema: {
        tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated, 'Scope to one tenant; omit for your own tenant.')),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_peer_benchmark', args, async () => {
      try {
        const tenantId = enforceDelegatedTenant(args.tenantId);
        const data = await apiFetch<PeerBenchmarkResponse>(`/api/metrics/peer-benchmark${buildQuery({ tenantId })}`);
        return toolResultText(data, MAX_RESULT_SIZE_CHARS.adminStream);
      } catch (error: unknown) {
        if (error instanceof ApiError && error.status === 404 && error.parsed?.code === PEER_BENCHMARK_NOT_AVAILABLE) {
          return toolResultText(
            { available: false, message: 'The peer benchmark is not available for this organization.' },
            MAX_RESULT_SIZE_CHARS.small,
          );
        }
        return toolError('get_peer_benchmark', args, error);
      }
    })
  );

  // Tool: get_software_inventory — installed-software catalog from the SoftwareInventory table.
  // Registered for ALL callers, but role-aware: a non-GA caller only ever sees their own tenant's
  // inventory (no tenantId / no cross-tenant scope in the schema — nothing to leak or tempt with).
  // A Global Admin additionally gets a tenantId selector and a cross-tenant "unmatched" (CPE-gap)
  // scope. A delegated (MSP) caller gets a required managed-tenant selector (no "unmatched" scope).
  // Both inventory endpoints return everything at once, so the per-tenant inventory is paged
  // client-side (paginateInventory); the unmatched scope uses the backend's own skip/take cursor.
  //
  // Extracted to a typed const (not an inline nested ternary in inputSchema) so the tool handler's
  // arg type still infers cleanly — a 3-way ternary inside the schema literal collapses it to `any`.
  const inventoryScopeShape: z.ZodRawShape = ga
    ? {
        tenantId: z.string().optional()
          .describe('Tenant whose inventory to read (required for scope="inventory"; ignored for scope="unmatched").'),
        scope: z.enum(['inventory', 'unmatched']).optional().default('inventory')
          .describe('"inventory" = one tenant\'s full software catalog (needs tenantId). "unmatched" = cross-tenant software with no CPE mapping yet.'),
      }
    : delegated
      ? {
          // Delegated (MSP) callers get the per-tenant inventory only (no cross-tenant "unmatched" scope),
          // but DO need a tenantId selector to name one of their managed tenants (required; enforced below).
          tenantId: z.string().optional()
            .describe(tenantIdDescription(false, true)),
        }
      : {};
  server.registerTool(
    'get_software_inventory',
    {
      title: 'Software Inventory',
      description: ga
        ? 'List installed software discovered on enrolled devices, deduplicated per tenant (normalized vendor/name/' +
          'version, publisher, registry source, CPE mapping for vulnerability correlation, session count, last seen). ' +
          'scope="inventory" (default) returns one tenant\'s full catalog — pass tenantId to choose the tenant. ' +
          'scope="unmatched" returns the cross-tenant list of software with no CPE mapping yet (the CPE-mapping gaps), ' +
          'ranked by how many sessions reference them.'
        : delegated
          ? 'List installed software discovered on enrolled devices, deduplicated per tenant (normalized vendor/name/' +
            'version, publisher, registry source, session count, last seen). Pass a tenantId from YOUR managed ' +
            'tenants — there is no cross-tenant view.'
          : 'List the installed software discovered on your tenant\'s enrolled devices, deduplicated (normalized ' +
            'vendor/name/version, publisher, registry source, how many sessions reference it, last seen). ' +
            'Use this to see your device software portfolio.',
      inputSchema: {
        ...inventoryScopeShape,
        pageSize: z.coerce.number().int().min(1).max(500).optional().default(100)
          .describe(pageSizeDescription(100, 500)),
        continuation: ContinuationSchema.optional()
          .describe(CONTINUATION_DESCRIPTION + ' Offset cursor: re-send the same filters with it.'),
      },
      annotations: READ_ONLY,
    },
    async (args) => withToolTelemetry('get_software_inventory', args, async () => {
      try {
        const { tenantId: rawTenantId, scope, pageSize, continuation } = args as {
          tenantId?: string; scope?: 'inventory' | 'unmatched'; pageSize: number; continuation?: string;
        };
        // Delegated (MSP): require a managed tenantId; the per-tenant inventory is the only scope they get
        // (scope="unmatched" is GA-only and not in their schema). Offset-based client-side pager
        // (inv-offset:N carries no tenantId), so the explicit tenantId is re-sent every page; the Page
        // variant falls back to it. No-op for GA/Reader/tenant users.
        const tenantId = enforceDelegatedTenantForPage(rawTenantId, continuation);
        // GA-only cross-tenant CPE-gap view. The backend paginates server-side (skip/take), so we
        // map our integer continuation onto skip and synthesize the nextLink from total.
        if (ga && scope === 'unmatched') {
          const m = continuation ? /^unmatched-offset:(\d+)$/.exec(continuation) : null;
          const skip = m ? parseInt(m[1], 10) : 0;
          const data = await apiFetch<GetUnmatchedSoftwareResponse>(`/api/vulnerability/unmatched-software${buildQuery({ skip, take: pageSize })}`);
          const nextLink = nextUnmatchedLink(skip, data?.software?.length ?? 0, data?.total ?? 0);
          return toolResultText({ ...data, offset: skip, nextLink }, MAX_RESULT_SIZE_CHARS.adminStream);
        }
        // Per-tenant inventory. GA → /api/vulnerability/software-inventory (needs tenantId);
        // Tenant-Admin → /api/metrics/software-inventory (JWT-scoped; tenantId not in schema).
        // The GA inventory endpoint requires a tenantId and 400s without one — guard up front
        // with actionable guidance instead of surfacing a raw 400 from a no-arg call.
        if (ga && !tenantId) {
          // Route through toolError so the response carries isError:true — a
          // success-shaped {error:...} envelope would be mistaken for data.
          return toolError('get_software_inventory', args, new Error(
            "tenantId is required for scope='inventory' as a Global Admin. " +
            'Pass a tenantId (use list_tenants to discover IDs), or use scope="unmatched" for the ' +
            'cross-tenant view of software with no CPE mapping yet.',
          ));
        }
        // Endpoint returns the whole inventory in one shot, so page it client-side.
        const path = pickGlobalOrTenantPath('/api/vulnerability/software-inventory', '/api/metrics/software-inventory', tenantId);
        const data = await apiFetch<SoftwareInventoryResponse>(`${path}${buildQuery({ tenantId })}`);
        return toolResultText(paginateInventory(data, pageSize, continuation), MAX_RESULT_SIZE_CHARS.adminStream);
      } catch (error: unknown) {
        return toolError('get_software_inventory', args, error);
      }
    })
  );

  // Tool: get_resource — returns the same content as the MCP `resources` would,
  // but via a regular tool call. Workaround for clients (e.g. Claude Code's HTTP-MCP
  // bridge in stateless mode) that don't expose `resources/list` reliably.
  /** Top-level keys of an object-shaped resource — the units a caller can read one at a time. */
  const resourceSections = (content: unknown): string[] =>
    content !== null && typeof content === 'object' && !Array.isArray(content) ? Object.keys(content as Record<string, unknown>) : [];
  /** Derived from the live catalogs at registration so the description can never drift from the content. */
  const describeResourceSections = (): string =>
    RESOURCE_NAMES
      .map((name) => ({ name, sections: resourceSections(getResourceContent(name)) }))
      .filter((r) => r.sections.length > 0)
      .map((r) => `${r.name} → ${r.sections.join(', ')}`)
      .join('; ');
  server.registerTool(
    'get_resource',
    {
      title: 'Get Catalog Resource',
      description:
        'Returns a named static catalog resource (for hosts that cannot read MCP resources). Names:\n' +
        '  - "event_types": valid eventType strings (search_sessions_by_event, event filters)\n' +
        '  - "device_properties": dot-notation keys for the deviceProperties filter of search_sessions\n' +
        '  - "ops_event_types": categories, severities and types get_ops_events filters by\n' +
        '  - "diag_zip_layout": file layout of an agent diagnostics ZIP (get_session_diagnostics)\n' +
        '  - "rule_authoring_guide": how to author gather/analyze rules (read FIRST; then validate_rule / test_analyze_rule)\n' +
        '  - "rule_schemas": the JSON Schemas for gather and analyze rules (the exact contract)\n' +
        '  - "rule_guardrails": on-device collection allowlists a gather rule target must satisfy\n' +
        'The rule trio is tens of KB: pass "section" to read ONE top-level key (e.g. section="analyzeRules" of ' +
        'rule_authoring_guide, section="gatherRuleSchema" of rule_schemas); an unknown section is refused with the list of valid ones.',
      inputSchema: {
        name: z
          .enum(RESOURCE_NAMES)
          .describe('Resource name'),
        section: z.string().trim().min(1).max(64).optional()
          .describe('One top-level key of the resource (' + describeResourceSections() + '). Omit for the whole resource.'),
      },
      annotations: READ_ONLY_OPEN,
    },
    async (args) => withToolTelemetry('get_resource', args, async () => {
      try {
        const data = getResourceContent(args.name);
        if (!args.section) return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);

        const sections = resourceSections(data);
        if (!sections.includes(args.section)) {
          return toolError('get_resource', args, new Error(
            sections.length === 0
              ? `Resource "${args.name}" has no sections — call it without "section".`
              : `Resource "${args.name}" has no section "${args.section}". Available sections: ${sections.join(', ')}.`,
          ));
        }
        return toolResultText(
          { resource: args.name, section: args.section, content: (data as Record<string, unknown>)[args.section] },
          MAX_RESULT_SIZE_CHARS.small,
        );
      } catch (error: unknown) {
        return toolError('get_resource', args, error);
      }
    })
  );
}
