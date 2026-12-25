import { z } from 'zod';
import { ApiError, apiFetch, buildQuery, DEFAULT_FIRST_PAGE_SIZE, effectivePageSize, enforceDelegatedTenant, enforceDelegatedTenantForPage, followNextLink, getCallerUpnDomain, getDelegatedTenantIds, getHomeTenantId, nextLinkParam, nextLinkPathArg, pageSizeForCall, pickGlobalOrTenantPath, scanWithTimeoutFallback, jsonBody, withQueryOverrides, type ScanMarks } from '../client.js';
import { defineOp, type OperationRegistry } from './operation-tool.js';
import type { CatalogContext } from './catalog.js';
import { getResourceContent, withEventTypeNote, RESOURCE_NAMES } from '../resource-catalog.js';
import { ALL_FIELDS, FLEET_WAY_BACK, LEAN_LOCATION_ROW_KEYS, LEAN_SESSION_FIELDS, LOCATION_NOTE, LOCATION_ROW_KEYS, SESSION_FIELDS_DESCRIPTION, SESSION_ROW_CHARS, leanRowsOmission, locationProjection, parseSessionFields, projectRow, withoutEmptyColumns, withProjection } from './session-fields.js';
import { InvalidArgumentsError, boundedList, boundedObject, boundedText, MAX_FIELDS_CHARS, MAX_NOTE_CHARS, parseFieldKeys, otherTenantNote, READ_ONLY, READ_ONLY_OPEN, MUTATING, MAX_RESULT_SIZE_CHARS, FlagSchema, LEAN_RAW_EVENT_FIELDS, LEAN_RAW_EVENT_OMISSION, leanFieldSelection, withEventLogTimeNote, sharedRanks, calendarWindow, rollingWindow, scanCappedPage, toolResultText, SessionIdSchema, TenantGuidSchema, ObjectIdSchema, tenantIdDescription, pageSizeDescription, CONTINUATION_DESCRIPTION, ContinuationSchema, trailingWindow, boundedWindowInput, windowBounds, windowDates, windowTimespan, offsetPageRequest, offsetNextLink, type OffsetPage, type PageSizeCapMark } from './shared.js';
import { API_BASE_URL } from '../config.js';
import { collectDeploymentState } from '../deployment-state.js';

/**
 * Backend deadline of manage_session(action="copy"): the copy reads the whole source session, writes it and reads it back. The largest
 * sessions run to about 9,000 rows, written in batches; the 30 s default leaves no headroom for a cold instance.
 */
const SESSION_DATA_TIMEOUT_MS = 120_000;

/** Default first-page size of get_metrics(metric="fleet")'s session list (a fleet snapshot, not a sweep). */
const FLEET_OVERVIEW_PAGE_SIZE = 25;
const FLEET_SESSIONS_PATH = '/api/global/sessions';

/**
 * Pages of get_metrics(metric="geography"). A location row is about 870 characters; 120 rows plus the
 * Cloud PC rows of the first page stay under the 150,000-character cap, 150 rows are its edge.
 */
const GEO_FIRST_PAGE_SIZE = 120;
const GEO_PAGE_SIZE_MAX = 150;

/**
 * Backend deadline of the geography reads (the metrics and find_sessions(by="location")). Both aggregate
 * every session of the window in memory on each call, page by page: across all tenants that took 27 to
 * 28 s in 2026-12, against the 30 s default.
 */
const GEO_TIMEOUT_MS = 60_000;

/**
 * query_events(mode="raw") rows per page when the projection carries DataJson. Measured over 30 days of
 * tool telemetry: with the payload a row is p50 0.6 KB, p90 3.3 KB, outliers 21-29 KB. Against the
 * tool's 250 KB cap (MAX_RESULT_SIZE_CHARS.events) the default keeps a p90 page (165 KB) under it
 * and the ceiling keeps a p50 page (60 KB; live 2026-09-10: 100 app_install_failed rows = 193 KB)
 * under it; a p90 page at the ceiling (330 KB) and the outliers are the hard cap's job
 * (toolResultText names the exact pageSize that fits). Without DataJson the schema's 1000 stands.
 */
export const RAW_EVENTS_PAYLOAD_PAGE_DEFAULT = 50;
export const RAW_EVENTS_PAYLOAD_PAGE_MAX = 100;

/**
 * Whether the EFFECTIVE projection of a query_events(mode="raw") call includes DataJson: an explicit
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
  throw new InvalidArgumentsError(
    `pageSize ${pageSize} exceeds the maximum of ${RAW_EVENTS_PAYLOAD_PAGE_MAX} for a read that includes DataJson: ` +
    'the raw payload carries kilobytes per row, so such a page is bounded by rows × payload, not rows. ' +
    `Re-send with pageSize ≤ ${RAW_EVENTS_PAYLOAD_PAGE_MAX} (an explicit pageSize overrides the value embedded in a ` +
    'nextLink; the cursor stays valid), or pass a fields= projection without DataJson to keep the larger page.',
  );
}

/**
 * Pure: the get_metrics(metric="fleet") result — the session page plus (first page only) the stats, merged from the
 * two backend responses. Absent keys stay absent (WhenWritingNull on the wire; undefined here) so the
 * payload stays lean. Every managed tenant is always included: the call is charged to the caller's own
 * organization (the budget follows the delegating tenant), so no managed tenant's budget can drop it.
 */
export function buildFleetOverview(
  sessions: SessionListResponse & ScanMarks & Partial<PageSizeCapMark>,
  stats: SessionStatsResponse | undefined,
  days: number,
  managedTenants: string[] | undefined,
): Record<string, unknown> {
  const { scannedPages, moreToScan, recallNote, retriedWithPageSize, retryNote, cappedPageSize, capNote } = sessions;
  return {
    days,
    // The stats' own window (their snapshot can be a few seconds old); a follow-up page has no stats.
    ...(stats ? rollingWindow(days, Date.parse(stats.stats?.computedAt)) : {}),
    ...(managedTenants ? { managedTenants } : {}),
    ...(stats ? { stats: stats.stats } : {}),
    count: sessions.count,
    // The route takes no fields=, so the tool keeps the lean keys of every other session list.
    sessions: (sessions.sessions ?? []).map((row) => projectRow({ ...row }, LEAN_SESSION_FIELDS)),
    ...(sessions.nextLink ? { nextLink: sessions.nextLink } : {}),
    ...(stats ? leanRowsOmission(LEAN_SESSION_FIELDS, '', FLEET_WAY_BACK) : {}),
    // How the scan found the page: an empty page with a nextLink is only honest with moreToScan.
    ...(scannedPages !== undefined ? { scannedPages } : {}),
    ...(moreToScan ? { moreToScan, recallNote } : {}),
    ...(retriedWithPageSize !== undefined ? { retriedWithPageSize, retryNote } : {}),
    ...(cappedPageSize !== undefined ? { cappedPageSize, capNote } : {}),
  };
}
import { shapeVerdictCalibration } from '../verdict-calibration-shape.js';
import { MCP_USAGE_VIEWS, shapeAccount, shapeOrganization, shapeOverview, usageWindow } from '../api-usage-shape.js';
import { TENANT_ACTIVITY_CAPS, TENANT_ACTIVITY_VIEWS, shapeTenantActivity } from '../tenant-activity-shape.js';
import { shapeAgentEfficiency, shapeGeography, shapeUsageMetrics } from '../metrics-shape.js';
import { withParsedDetails } from '../json-text.js';
import type {
  AgentEfficiencyMetricsResponse,
  AppMetricsResponse,
  AppSessionsResponse,
  AppsListItem,
  AppsListResponse,
  AuditLogListResponse,
  CveExposureSummary,
  DeviceJourneyMetricsResponse,
  DiagnosticsDownloadTicketResponse,
  DownloadTicketRequest,
  GeographicLocationSessionsLeanResponse,
  GeographicLocationSessionsResponse,
  GeographicMetricsResponse,
  GetAllTenantConfigurationsResponse,
  GetDeviceHistoryResponse,
  GetGlobalMcpUsageOverviewResponse,
  GetMcpOrganizationUsageResponse,
  GetMcpUserUsageResponse,
  GetSessionAnnotationsResponse,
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
  QueryRawTableResponse,
  ReseedFromGitHubResponse,
  RevertTenantConfigurationRequest,
  ReviewRuleSubmissionRequest,
  ReviewRuleSubmissionResponse,
  RuleSubmissionDetailResponse,
  RuleSubmissionListResponse,
  SuccessMessageResponse,
  RuleStatsResponse,
  SessionAnnotationListResponse,
  SessionCopyRequest,
  SessionCopyResponse,
  SessionListResponse,
  SessionReportListResponse,
  SessionStatsResponse,
  SoftwareInventoryResponse,
  TenantConfigPatchOutcomeResponse,
  TenantConfiguration,
  TimeAttributionDailyAggregate,
  TimeAttributionMetricsResponse,
  TriggerMaintenanceRequest,
  TriggerMaintenanceResponse,
  UpsertSessionAnnotationDeletedResponse,
  UpsertSessionAnnotationRequest,
  UpsertSessionAnnotationResponse,
  VerdictCalibrationResponse,
} from '../generated/wire-types.generated.js';
// Vocabularies as VALUES, generated from the C# constants (see wire-vocabularies.generated.ts).
// Tool enums derive from these — a hand-typed list is what let query_logs(source="ops") advertise a
// category vocabulary the backend had outgrown.
import {
  ANNOTATION_LANES,
  ANNOTATION_VERDICTS,
  EVENT_SEVERITIES,
  LOG_SOURCES,
  MAINTENANCE_TASK_NAMES,
  OPS_EVENT_CATEGORIES,
  OPS_EVENT_SEVERITIES,
  RULE_SUBMISSION_DECISIONS,
  RULE_SUBMISSION_KINDS,
  RULE_SUBMISSION_STATUSES,
  SESSION_STATUSES,
  TENANT_ACTIVITY_STAGES,
  type AnnotationLane,
  type ApiErrorCode,
} from '../generated/wire-vocabularies.generated.js';

/** The columns of a time-attribution segment: segmentKey -> these values, in seconds. */
export const TIME_SEGMENT_COLUMNS = ['medianSeconds', 'p75Seconds', 'p90Seconds'] as const;
/** The columns of a blocking-app row; `app` is a key of appIds. */
export const TIME_APP_COLUMNS = ['app', 'sessionCount', 'medianSeconds', 'p75Seconds', 'medianSavingSeconds', 'p75SavingSeconds'] as const;

/**
 * One time-attribution row in table form, without loss: the duration (total) and the segments as [median, p75, p90] and the
 * blocking apps as rows of TIME_APP_COLUMNS whose first cell is the app's label. The appId of a label stands once
 * in `appIds`; a name that two app ids share gets the id in its label, so no row loses which app it was. The
 * object form repeated every key and the 36-character app id on every app of every day: 111,742 characters for
 * 30 WhiteGlove days across all tenants (2026-12-20), 46,251 in this form.
 */
function timeRowAsTable(
  row: TimeAttributionDailyAggregate,
  labelOf: (app: TimeAttributionDailyAggregate['topBlockingApps'][number]) => string,
): Record<string, unknown> {
  const { segmentStats = [], topBlockingApps = [], totalStats, ...rest } = row;
  return {
    ...rest,
    ...(totalStats ? { total: [totalStats.medianSeconds, totalStats.p75Seconds, totalStats.p90Seconds] } : {}),
    segments: Object.fromEntries(segmentStats.map((s) => [s.segmentKey, [s.medianSeconds, s.p75Seconds, s.p90Seconds]])),
    topBlockingApps: topBlockingApps.map((a) =>
      [labelOf(a), a.sessionCount, a.medianSeconds, a.p75Seconds, a.medianSavingSeconds, a.p75SavingSeconds]),
  };
}

/**
 * get_metrics(metric="time") narrowed to what the call asks for: one enrollment class, and the daily
 * rows (the size driver: one per day and class) only with includeDaily. A class the rows do not name
 * returns empty lists plus the names that have data, since the classes are the backend's to define.
 * Every row comes in table form (timeRowAsTable), with the column names once at the top.
 */
export function shapeTimeAttribution(
  data: TimeAttributionMetricsResponse,
  options: { enrollmentClass?: string; includeDaily: boolean; platformWide: boolean },
): Record<string, unknown> {
  const { enrollmentClass, includeDaily, platformWide } = options;
  const { classes: allClasses = [], daily: allDaily = [], ...rest } = data;
  const inClass = (row: TimeAttributionDailyAggregate) => enrollmentClass === undefined || row.enrollmentClass === enrollmentClass;
  const classes = allClasses.filter(inClass);
  const daily = allDaily.filter(inClass);
  const named = [...new Set([...allClasses, ...allDaily].map((row) => row.enrollmentClass))];
  const shown = includeDaily ? [...classes, ...daily] : classes;
  const idsByName = new Map<string, Set<string>>();
  for (const app of shown.flatMap((row) => row.topBlockingApps ?? [])) {
    idsByName.set(app.appName, (idsByName.get(app.appName) ?? new Set()).add(app.appId));
  }
  const appIds: Record<string, string> = {};
  const labelOf = (app: TimeAttributionDailyAggregate['topBlockingApps'][number]): string => {
    const label = (idsByName.get(app.appName)?.size ?? 0) > 1 ? `${app.appName} [${app.appId}]` : app.appName;
    appIds[label] = app.appId;
    return label;
  };
  const shaped = {
    ...rest,
    segmentColumns: TIME_SEGMENT_COLUMNS,
    appColumns: TIME_APP_COLUMNS,
    classes: classes.map((row) => timeRowAsTable(row, labelOf)),
    ...(includeDaily
      ? { daily: daily.map((row) => timeRowAsTable(row, labelOf)) }
      : {
        dailyNote: `${daily.length} daily rows omitted: includeDaily=true returns them` +
          (platformWide && enrollmentClass === undefined ? ', with one enrollmentClass to stay under the response cap.' : '.'),
      }),
    ...(enrollmentClass !== undefined && classes.length === 0 && daily.length === 0
      ? { enrollmentClassNote: `No rows of enrollmentClass "${enrollmentClass}"; classes with data: ${named.join(', ') || 'none'}.` }
      : {}),
  };
  return { ...shaped, appIds };
}

/**
 * get_metrics(metric="rules") without loss and with the rules that fired apart from the rest: `rules` holds the
 * rules that fired (most fires first, each with its rank; rules with the same fire count share it), `silentRules`
 * the rules evaluated in the window that never fired, without the fire count, hit rate and confidence they have at 0
 * (most evaluations first). A single list ranked them together, so a tie at 0 fires hid behind dozens of identical
 * rows. When every silent rule was evaluated equally often (the usual case: each analysis runs every rule), that
 * count stands once in `silentRulesEvaluated` instead of on every row. With includeTrends each rule keeps the days it
 * was evaluated or fired (a silent rule: date and evaluationCount); without it the daily rows (the size driver) stay
 * out, with a note. topRuleByFireCount stays only when one rule has the most fires alone: on a tie or without a fire
 * it named one rule of several, or a rule with 0 fires.
 */
export function shapeRuleStats(data: RuleStatsResponse, includeTrends: boolean): Record<string, unknown> {
  const { rules = [], summary, regressions, ...rest } = data;
  const firedRows = rules
    .filter((r) => r.fireCount > 0)
    .sort((a, b) => b.fireCount - a.fireCount || a.ruleId.localeCompare(b.ruleId));
  const ranks = sharedRanks(firedRows, (r) => r.fireCount);
  const fired = firedRows.map(({ trend, ...r }, i) => ({
    rank: ranks[i],
    ...r,
    ...(includeTrends ? { trend: (trend ?? []).filter((p) => p.evaluationCount > 0 || p.fireCount > 0) } : {}),
  }));
  const silentRows = rules
    .filter((r) => r.fireCount <= 0)
    .sort((a, b) => b.evaluationCount - a.evaluationCount || a.ruleId.localeCompare(b.ruleId));
  const evaluatedAlike = silentRows.length > 1 && silentRows.every((r) =>
    r.evaluationCount === silentRows[0].evaluationCount && r.sessionsEvaluated === silentRows[0].sessionsEvaluated);
  const silent = silentRows.map(({ trend, fireCount: _fires, hitRate: _rate, avgConfidenceScore: _confidence, evaluationCount, sessionsEvaluated, ...r }) => ({
    ...r,
    ...(evaluatedAlike ? {} : { evaluationCount, sessionsEvaluated }),
    ...(includeTrends
      ? { trend: (trend ?? []).filter((p) => p.evaluationCount > 0).map((p) => ({ date: p.date, evaluationCount: p.evaluationCount })) }
      : {}),
  }));
  const { topRuleByFireCount, ...summaryRest } = summary ?? ({} as RuleStatsResponse['summary']);
  const leadsAlone = fired.length > 0 && (fired.length === 1 || fired[1].rank > 1);
  return {
    ...rest,
    ...(summary ? { summary: leadsAlone && topRuleByFireCount !== undefined ? { ...summaryRest, topRuleByFireCount } : summaryRest } : {}),
    counts: { fired: fired.length, silent: silent.length },
    regressions,
    rules: fired,
    ...(evaluatedAlike
      ? { silentRulesEvaluated: { evaluationCount: silentRows[0].evaluationCount, sessionsEvaluated: silentRows[0].sessionsEvaluated } }
      : {}),
    silentRules: silent,
    ...(includeTrends
      ? {}
      : { trendsNote: 'Per-rule daily trend rows omitted. Re-call with includeTrends=true (plus a narrow from/to window) to include them.' }),
  };
}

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

/** Rows read to learn a table's columns; tables have no schema to ask. */
const COLUMN_SAMPLE_ROWS = 50;
/** Azure Table Storage takes partition and row keys of up to 1,024 characters. */
const MAX_TABLE_KEY_CHARS = 1024;
/** An OData filter travels in the URL and holds at most 15 comparisons. */
const MAX_FILTER_CHARS = 4096;
/** Room for a query with a list of a few hundred ids. */
const MAX_KQL_CHARS = 16_384;

/** What an OData filter holds besides column names once its quoted values are gone. */
const ODATA_WORDS: ReadonlySet<string> = new Set([
  'and', 'or', 'not', 'eq', 'ne', 'gt', 'ge', 'lt', 'le', 'true', 'false', 'null', 'datetime', 'guid', 'binary', 'x',
]);

/** The column names an OData filter compares, each once. Exported for unit tests. */
export function filterColumns(filter: string): string[] {
  const names = filter.replace(/'(?:[^']|'')*'/g, ' ').match(/(?<![\w.])[A-Za-z_]\w*/g) ?? [];
  return [...new Set(names.filter((name) => !ODATA_WORDS.has(name.toLowerCase())))];
}

/**
 * Table Storage answers a filter on a column that does not exist with no rows and no error. After an empty first
 * page the filter's names are compared with a sample of the same rows without the filter. It stays a note, not a
 * refusal: a row leaves its empty columns out, so a rare column can be missing from the sample.
 */
async function missingColumnNote(filter: string, samplePath: string): Promise<{ filterNote?: string }> {
  // The answer stands without the note, so a failed sample read must not turn it into an error.
  const sample = await apiFetch<QueryRawTableResponse>(samplePath).catch(() => undefined);
  if (!sample || sample.entities.length === 0) return {};
  const seen = [...new Set(sample.entities.flatMap((row) => Object.keys(row)))].sort();
  const missing = filterColumns(filter).filter((name) => !seen.includes(name));
  if (missing.length === 0) return {};
  return {
    filterNote:
      `None of ${sample.entities.length} rows sampled here has the column ${missing.join(', ')}. A filter on a column that does not ` +
      `exist matches nothing, without an error; names are case-sensitive. Columns seen: ${seen.join(', ')}.`,
  };
}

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
 * In-tool filtering for get_tenants(view="list"). Applied AFTER extractTenantList (and, for a
 * delegated caller, AFTER delegatedTenantListView) so it can never widen the
 * security boundary — it only removes rows the caller was already allowed to see.
 *
 * Precedence: an exact `tenantId` wins (case-insensitive equality); otherwise a
 * `query` is a case-insensitive substring match against `domainName` — the only
 * human-readable label in TENANT_SAFE_FIELDS (there is no displayName) — and,
 * forgivingly, against `tenantId` too so a pasted partial GUID resolves. Whitespace
 * is trimmed; a blank filter is a no-op (returns the list unchanged). A set
 * `detectionImprovementOptOut` narrows first (a row without the flag has not opted out). Pure + testable.
 */
export function filterTenantList(
  tenants: Record<string, unknown>[],
  filter: { tenantId?: string; query?: string; detectionImprovementOptOut?: boolean },
): Record<string, unknown>[] {
  const optOut = filter.detectionImprovementOptOut;
  const flagged = optOut === undefined ? tenants : tenants.filter((t) => (t.detectionImprovementOptOut === true) === optOut);
  const tid = filter.tenantId?.trim().toLowerCase();
  if (tid) {
    return flagged.filter((t) => String(t.tenantId ?? '').toLowerCase() === tid);
  }
  const q = filter.query?.trim().toLowerCase();
  if (!q) return flagged;
  return flagged.filter((t) =>
    String(t.domainName ?? '').toLowerCase().includes(q)
    || String(t.tenantId ?? '').toLowerCase().includes(q));
}

/**
 * When get_tenants(view="list") runs in filter mode it auto-paginates internally so the model
 * gets its answer in ONE tool call. A large page size collapses the current tenant
 * population (a few hundred) into a single backend round-trip; the page budget is a
 * runaway guard, not an expected limit. If the budget is ever hit before the scan
 * drains, the tool flags `truncated` rather than silently dropping matches.
 */
const TENANT_FILTER_PAGE_SIZE = 1000;
const TENANT_FILTER_MAX_PAGES = 10;

/**
 * Delegated (MSP) view of the get_tenants(view="list") result — the web analog is delegatedScopedTenantList in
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
 * Translate find_sessions(by="location") location inputs into backend query params.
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
 * Echo the effective window + session cap for get_metrics(metric="agent_performance"). The backend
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
  raw: { windowDays?: number; sessionLimit?: number; sessionsScanned?: number; computedAt?: string },
  requested: { days: number; limit: number },
  sessionsAnalyzed: number,
): { windowDays: number; window?: { start: string; end: string }; sessionLimit: number; truncated: boolean; sessionsScanned?: number } {
  const sessionLimit = raw.sessionLimit ?? requested.limit;
  const windowDays = raw.windowDays ?? requested.days;
  return {
    windowDays,
    ...rollingWindow(windowDays, Date.parse(raw.computedAt ?? '')),
    sessionLimit,
    truncated: raw.sessionsScanned != null
      ? raw.sessionsScanned >= sessionLimit
      : sessionsAnalyzed >= sessionLimit,
    ...(raw.sessionsScanned != null ? { sessionsScanned: raw.sessionsScanned } : {}),
  };
}

/**
 * Page client-side over a software-inventory payload. The inventory endpoints
 * ({@code /api/metrics/software-inventory}, {@code /api/vulnerability/software-inventory})
 * return the full per-tenant inventory in one shot (no server-side cursor): a busy
 * tenant can run to hundreds of rows and overflow the inline response budget. We slice
 * the {@code inventory} array and echo every other top-level field (success/tenantId/
 * total/matched/unmatched) verbatim. Each page re-reads the same set, so raise pageSize
 * to amortize round-trips on a full sweep. Exported for unit testing.
 */
export function paginateInventory(data: unknown, page: OffsetPage): Record<string, unknown> {
  if (!data || typeof data !== 'object') return { inventory: [], total: 0, count: 0, offset: page.offset, nextLink: null };
  const obj = data as Record<string, unknown>;
  // The `satisfies` pin ties the sliced key to the generated wire type: renaming `inventory` on the wire goes tsc-red here.
  const inventoryKey = 'inventory' satisfies keyof SoftwareInventoryResponse;
  if (!Array.isArray(obj[inventoryKey])) return obj; // unexpected shape — pass through untouched rather than mangle it
  const all = obj[inventoryKey] as unknown[];
  const slice = all.slice(page.offset, page.offset + page.pageSize);
  const { inventory: _inventory, ...rest } = obj;
  return {
    ...rest,
    count: slice.length,
    offset: page.offset,
    inventory: slice,
    nextLink: offsetNextLink(page, all.length),
  };
}

/** The cross-tenant list of software without a CPE mapping; the backend pages it (skip/take). */
const UNMATCHED_SOFTWARE_PATH = '/api/vulnerability/unmatched-software';

/** The platform team's annotation lane, the one manage_session(action="annotate") writes; tenants never see it. */
const PLATFORM_ANNOTATION_LANE = 'globaladmin' satisfies AnnotationLane;

/** A copied session moves by at most ten years either way. */
const TIME_SHIFT_MAX_DAYS = 3650;
/** Limits of the backend's SessionCopyService: MaxReplacements and MaxNamePool, and MaxReplacementChars. */
const MAX_COPY_LIST_ENTRIES = 500;
const MAX_REPLACEMENT_CHARS = 512;
/** The backend's PatchTenantConfigurationFieldsFunction.MaxBodyBytes: a larger patch is refused there. */
const MAX_CONFIG_PATCH_CHARS = 65_536;
/** Azure Blob Storage takes names of up to 1,024 characters. */
const MAX_BLOB_NAME_CHARS = 1024;

/** What an incomplete telemetry result needs said; a complete one carries no word of it. */
const PARTIAL_QUERY_NOTE =
  'The store cut this result (partialReason) and there is no continuation: narrow the window, summarize, or cap with take.';

/** The marker of an audit page without the retention's own deletions. */
const RETENTION_DELETIONS_NOTE =
  'Sessions the retention deleted on its own are left out: includeDeletions=true lists them too. Deletions an admin ' +
  'started are in the list.';

/** The page cap of the app-sessions routes. */
const APP_SESSIONS_MAX_PAGE = 200;
/** Similar app names an empty answer lists. */
const MAX_SIMILAR_APPS = 10;
/** Window of the app list behind those names across all tenants: a month of it reads too long, a week knows the names. */
const PLATFORM_APP_LIST_DAYS = 7;

const sameText = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();

/**
 * The apps a name could have meant, most installs first: those that contain it (or are contained in it), otherwise
 * those that share its words, the ones that share most first.
 */
export function similarAppNames(apps: readonly AppsListItem[], appName: string): Array<Record<string, unknown>> {
  const wanted = appName.toLowerCase();
  const words = wanted.split(/[^\p{L}\p{N}]+/u).filter((w) => w.length > 2);
  const score = (name: string): number => {
    if (name.includes(wanted) || wanted.includes(name)) return words.length + 1;
    return words.filter((w) => name.includes(w)).length;
  };
  return apps
    .map((app) => ({ app, score: score(app.appName.toLowerCase()) }))
    .filter((c) => c.score > 0)
    .sort((a, b) => b.score - a.score || b.app.totalInstalls - a.app.totalInstalls)
    .slice(0, MAX_SIMILAR_APPS)
    .map(({ app }) => ({ appName: app.appName, installs: app.totalInstalls, failed: app.failed }));
}

export function addAdminOperations(reg: OperationRegistry, ctx: CatalogContext): void {
  const { ga, strictGa, delegated } = ctx;
  // get_metrics(metric="mcp_usage") — platform scope only (GA and Global Reader); not registered for tenant users
  // (the `if (ga)` keeps the operation out of the registry). The shaping lives in
  // api-usage-shape.ts; every figure is computed by the backend.
  const mcpUsageWindow = trailingWindow(90, 30);
  if (ga) reg.add('get_metrics', 'mcp_usage', defineOp({
    annotations: READ_ONLY,
    notesFor: mcpUsageWindow.note,
    input: {
      view: z.enum(MCP_USAGE_VIEWS).optional().default('summary')
        .describe('Default summary. organization needs tenantId, account needs userId.'),
      ...mcpUsageWindow.input,
      includePlatformAdmins: FlagSchema.optional().default(false)
        .describe('mcp_usage, overview views: count Global Admins and Global Readers too.'),
      tenantId: TenantGuidSchema.optional().describe('The tenant of view=organization.'),
      userId: ObjectIdSchema.optional().describe('mcp_usage, view=account: its Entra object id (view=tenants lists them).'),
    },
    argPolicy: { view: 'plain', includePlatformAdmins: 'plain', userId: 'shape' },
    run: async (args) => {
      const view = args.view;
      const days = mcpUsageWindow.days(args);
      const window = usageWindow(days);
      if (view === 'organization') {
        if (!args.tenantId) {
          throw new InvalidArgumentsError(
            'tenantId is required for view=organization; get_tenants(view="list") resolves a tenant name to its id.');
        }
        const data = await apiFetch<GetMcpOrganizationUsageResponse>(
          `/api/global/metrics/mcp-usage/organization${buildQuery({ tenantId: args.tenantId, dateFrom: window.from, dateTo: window.to })}`);
        return toolResultText(shapeOrganization(data), MAX_RESULT_SIZE_CHARS.adminStream);
      }
      if (view === 'account') {
        if (!args.userId) {
          throw new InvalidArgumentsError(
            'userId (the Entra object id) is required for view=account; view=tenants lists every account with its userId.');
        }
        const data = await apiFetch<GetMcpUserUsageResponse>(
          `/api/metrics/mcp-usage/user/${encodeURIComponent(args.userId)}${buildQuery({ dateFrom: window.from, dateTo: window.to })}`);
        return toolResultText(shapeAccount(data, window), MAX_RESULT_SIZE_CHARS.adminStream);
      }
      // Seven telemetry queries with a 60-s budget each run behind this route: outlast them.
      const data = await apiFetch<GetGlobalMcpUsageOverviewResponse>(
        `/api/global/metrics/mcp-usage/overview${buildQuery({ days, platformAdmins: args.includePlatformAdmins ? 'include' : 'exclude' })}`,
        { signal: AbortSignal.timeout(90_000) });
      return toolResultText(shapeOverview(data, view), MAX_RESULT_SIZE_CHARS.adminStream);
    },
  }));

  // get_metrics(metric="geography")
  const geoWindow = trailingWindow(365, 30);
  reg.add('get_metrics', 'geography', defineOp({
    annotations: READ_ONLY,
    notesFor: geoWindow.note,
    input: {
      tenantId: TenantGuidSchema.optional().describe(tenantIdDescription(ga, delegated)),
      ...geoWindow.input,
      groupBy: z.enum(['country', 'region', 'city']).optional()
        .describe(ga ? 'geography: grouping level (default country without tenantId, city with one).' : 'geography: grouping level (default city).'),
      pageSize: z.coerce.number().int().min(1).max(GEO_PAGE_SIZE_MAX).optional()
        .describe(pageSizeDescription(GEO_FIRST_PAGE_SIZE, GEO_PAGE_SIZE_MAX)),
      continuation: ContinuationSchema.optional()
        .describe(CONTINUATION_DESCRIPTION),
    },
    argPolicy: { groupBy: 'plain' },
    run: async (args) => {
      const { tenantId: rawTenantId, continuation } = args;
      // Delegated (MSP): require a managed tenantId (no aggregate); a follow-up page carries it in its
      // nextLink. No-op for GA/Reader/tenant users.
      const tenantId = enforceDelegatedTenantForPage(rawTenantId, continuation);
      const days = geoWindow.days(args);
      const pageSize = pageSizeForCall(args.pageSize, continuation, GEO_FIRST_PAGE_SIZE);
      // Across all tenants the city level runs to hundreds of locations; the countries fit one page.
      const groupBy = args.groupBy ?? (ga && !tenantId ? 'country' : 'city');
      const basePath = `${pickGlobalOrTenantPath('/api/global/metrics', '/api/metrics', tenantId)}/geographic`;
      const path = followNextLink(basePath, { tenantId, days, groupBy, pageSize }, continuation, { pageSize });
      const data = await apiFetch<GeographicMetricsResponse>(path, { signal: AbortSignal.timeout(GEO_TIMEOUT_MS) });
      // Every page keeps the first page's window (its nextLink pins the end), so only that page states it.
      const window = continuation ? {} : rollingWindow(days, Date.parse(data.computedAt));
      return toolResultText({ ...window, ...shapeGeography(data) }, MAX_RESULT_SIZE_CHARS.fleetAggregate);
    },
  }));

  // find_sessions(by="app") — the installs of one app, one row per enrollment. The route matches the name whole, so
  // a name written a little differently finds nothing: an empty first page names the apps it could have meant.
  const appInstallWindow = trailingWindow(365, 30);
  reg.add('find_sessions', 'app', defineOp({
    annotations: READ_ONLY,
    notesFor: appInstallWindow.note,
    input: {
      appName: z.string().trim().min(1).max(256).optional()
        .describe('by=app, required on the first page: the whole app name (a wrong one is answered with similar names).'),
      status: z.enum(SESSION_STATUSES).extract(['Failed', 'Succeeded']).optional(),
      tenantId: TenantGuidSchema.optional().describe(tenantIdDescription(ga, delegated)),
      ...appInstallWindow.input,
      pageSize: z.coerce.number().int().min(1).max(APP_SESSIONS_MAX_PAGE).optional()
        .describe(pageSizeDescription(50, APP_SESSIONS_MAX_PAGE)),
      continuation: ContinuationSchema.optional().describe(CONTINUATION_DESCRIPTION),
    },
    argPolicy: { appName: 'shape', status: 'plain' },
    run: async (args) => {
      const { appName, continuation } = args;
      if (appName === undefined && !continuation) {
        throw new InvalidArgumentsError('appName is required unless continuation is the nextLink of a previous by="app" page.');
      }
      const tenantId = enforceDelegatedTenantForPage(args.tenantId, continuation);
      const prefix = pickGlobalOrTenantPath('/api/global/apps', '/api/apps', tenantId);
      const days = appInstallWindow.days(args);
      const requestedAt = Date.now();
      // Across all tenants the store looks for the name as written; matching it in any case reads every app of every tenant.
      const platform = ga && !tenantId;
      const read = async (name?: string, source?: string) => {
        const page = offsetPageRequest(
          `${prefix}/sessions`,
          { appName: name, exactName: platform || undefined, status: args.status?.toLowerCase(), source, days, tenantId },
          continuation, args.pageSize, 50);
        const data = await apiFetch<AppSessionsResponse>(withQueryOverrides(page.path, { offset: page.offset, limit: page.pageSize }));
        return { page, data };
      };
      let { page, data } = await read(appName);
      const listDays = platform ? Math.min(days, PLATFORM_APP_LIST_DAYS) : days;
      const listed = listDays < days ? `the last ${listDays} days` : 'this window';
      let similarApps: Array<Record<string, unknown>> | undefined;
      if (!continuation && data.total === 0) {
        const { apps = [] } = await apiFetch<AppsListResponse>(`${prefix}/list${buildQuery({ days: listDays, tenantId })}`);
        // The route answers one installer at a time, Intune first, and across tenants one spelling: a RealmJoin
        // package or the name in another case is the second try.
        const other = apps.find((a) => sameText(a.appName, appName!) && (a.source === 'realmjoin' || (platform && a.appName !== appName)));
        if (other) ({ page, data } = await read(other.appName, other.source));
        if (data.total === 0) similarApps = similarAppNames(apps, appName!);
      }
      return toolResultText({
        ...(continuation ? {} : rollingWindow(days, requestedAt)),
        total: data.total,
        count: data.items.length,
        offset: page.offset,
        sessions: data.items.map(({ status, startedAt, durationSeconds, ...row }) =>
          // The table stores 0 where no duration was measured: left out, it cannot read as an instant install.
          withoutEmptyColumns({ ...row, installStatus: status, installStartedAt: startedAt, installSeconds: durationSeconds || undefined })),
        ...(similarApps
          ? { appNameNote: similarApps.length > 0
              ? `No install matches. Apps of ${listed} with a similar name:`
              : `No install matches, and no app of ${listed} has a similar name.`, similarApps }
          : {}),
        nextLink: offsetNextLink(page, data.total, data.items.length),
      }, MAX_RESULT_SIZE_CHARS.adminStream);
    },
  }));

  // find_sessions(by="location")
  const locationWindow = trailingWindow(365, 30);
  reg.add('find_sessions', 'location', defineOp({
    annotations: READ_ONLY,
    notesFor: locationWindow.note,
    input: {
      locationKey: boundedText().optional().describe('Location key copied verbatim from a get_metrics(metric="geography") row (e.g. "US", "Saxony, DE", "Falkenstein, Saxony, DE"). Any grouping level works. If provided, country/region/city are ignored.'),
      country: boundedText().optional().describe('Country filter, matched against the session GeoCountry exactly as shown by get_metrics(metric="geography") (typically a 2-letter code, e.g. "DE", "US", "CH"). Used when locationKey is not provided; lists the whole country on its own.'),
      region: boundedText().optional().describe('Region/state filter (e.g. "Saxony", "North Carolina"). Optional; used with country to narrow.'),
      city: boundedText().optional().describe('City filter (e.g. "Falkenstein"). Optional; used with country to narrow.'),
      cloudPc: FlagSchema.optional()
        .describe('true = only Cloud PCs (a cloudPcLocations row), false = only physical devices; omit for both.'),
      tenantId: TenantGuidSchema.optional().describe(tenantIdDescription(ga, delegated)),
      fields: boundedText(MAX_FIELDS_CHARS).optional().describe(SESSION_FIELDS_DESCRIPTION),
      ...locationWindow.input,
      pageSize: z.coerce.number().int().min(1).max(1000).optional()
        .describe(pageSizeDescription(50)),
      continuation: ContinuationSchema.optional()
        .describe(CONTINUATION_DESCRIPTION),
    },
    argPolicy: { locationKey: 'shape', country: 'plain', region: 'plain', city: 'shape', cloudPc: 'plain', fields: 'plain' },
    run: async (args) => {
      const { tenantId: rawTenantId, locationKey, country, region, city, cloudPc, continuation } = args;
      // Delegated (MSP): require a managed tenantId; a follow-up page carries it in its nextLink.
      const tenantId = enforceDelegatedTenantForPage(rawTenantId, continuation);
      const prefix = pickGlobalOrTenantPath('/api/global/metrics', '/api/metrics', tenantId);
      const requested = parseSessionFields(args.fields, LOCATION_ROW_KEYS);
      // The location-sessions endpoint filters in memory and answers the whole set at once (no
      // server cursor); a busy location exceeds the inline budget, so the tool slices it. Each page
      // re-reads the set: raise pageSize to amortize. Without fields the rows are the route's lean
      // rows; fields is projected here and rides in the nextLink (with full=1 for a key beyond them).
      const firstPage = offsetPageRequest(`${prefix}/geographic/sessions`, {
        days: locationWindow.days(args),
        ...buildGeoLocationParams({ locationKey, country, region, city }),
        cloudPc: cloudPc === undefined ? undefined : cloudPc ? '1' : '0',
        tenantId,
        ...locationProjection(requested),
      }, continuation, args.pageSize, 50);
      const page = continuation && requested !== undefined
        ? { ...firstPage, path: withProjection(firstPage.path, locationProjection(requested)) }
        : firstPage;
      const shown = nextLinkParam(page.path, 'fields');
      const requestedAt = Date.now();
      const data = await apiFetch<GeographicLocationSessionsLeanResponse | GeographicLocationSessionsResponse>(
        page.path, { signal: AbortSignal.timeout(GEO_TIMEOUT_MS) });
      const all: ReadonlyArray<object> = Array.isArray(data?.sessions) ? data.sessions : [];
      const slice = all.slice(page.offset, page.offset + page.pageSize);
      const keys = shown === undefined || shown === ALL_FIELDS ? undefined : shown.split(',');
      const result = {
        success: data?.success ?? true,
        // A follow-up page takes its days from the nextLink, not from this call: the first page states the window.
        ...(continuation ? {} : rollingWindow(locationWindow.days(args), requestedAt)),
        totalCount: data?.totalCount ?? all.length,
        count: slice.length,
        offset: page.offset,
        sessions: keys
          ? slice.map((row) => projectRow(row as Record<string, unknown>, keys))
          : shown === ALL_FIELDS ? slice.map(withoutEmptyColumns) : slice,
        nextLink: offsetNextLink(page, all.length),
      };
      return toolResultText(
        shown === undefined && !continuation ? { ...result, ...leanRowsOmission(LEAN_LOCATION_ROW_KEYS, LOCATION_NOTE) } : result,
        MAX_RESULT_SIZE_CHARS.sessions);
    },
  }));

  // get_metrics(metric="agent_performance") — platform scope only (GA and Global Reader); not registered for tenant users.
  const agentPerformanceWindow = trailingWindow(365, 30);
  if (ga) reg.add('get_metrics', 'agent_performance', defineOp({
    annotations: READ_ONLY,
    notesFor: agentPerformanceWindow.note,
    input: {
      ...agentPerformanceWindow.input,
      maxSessions: z.coerce.number().int().min(1).max(2000).optional().default(100)
        .describe('Newest N sessions in the window to analyze (1-2000, default 100). Raise for a wider sample on busy installs.'),
    },
    argPolicy: { maxSessions: 'plain' },
    run: async (args) => {
      // Backend fans out one storage query per session (bounded to 32 concurrent), so
      // 2000-session windows take longer than the default 30s client timeout — same
      // override precedent as get_session(view="summary"). Warm (cached) calls return instantly.
      const days = agentPerformanceWindow.days(args);
      const raw = await apiFetch<PlatformAgentMetricsResponse>(
        `/api/global/metrics/platform${buildQuery({ days, limit: args.maxSessions })}`,
        { signal: AbortSignal.timeout(90_000) });
      const sessions = raw?.sessions ?? [];
      const requested = { days, limit: args.maxSessions };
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
        ...windowEcho,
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
          latencySessions: lat.length,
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
    },
  }));

  // get_metrics(metric="agent_efficiency") — Global Admin/Reader only; server-side per-version aggregation.
  const agentEfficiencyWindow = trailingWindow(365, 30);
  if (ga) reg.add('get_metrics', 'agent_efficiency', defineOp({
    annotations: READ_ONLY,
    notesFor: agentEfficiencyWindow.note,
    input: {
      ...agentEfficiencyWindow.input,
      maxSessions: z.coerce.number().int().min(1).max(2000).optional().default(500)
        .describe('Newest N sessions in the window to analyze (1-2000, default 500).'),
      tenantId: TenantGuidSchema.optional()
        .describe(tenantIdDescription(ga, delegated)),
    },
    argPolicy: { maxSessions: 'plain' },
    run: async (args) => {
      // Server-side aggregation is the point of this endpoint — pass the payload through.
      // Cold 2000-session windows fan out one filtered storage query per session backend-side,
      // so give it more headroom than the 30s default; warm (cached) calls return instantly.
      const data = await apiFetch<AgentEfficiencyMetricsResponse>(
        `/api/global/metrics/agent-efficiency${buildQuery({ days: agentEfficiencyWindow.days(args), limit: args.maxSessions, tenantId: args.tenantId })}`,
        { signal: AbortSignal.timeout(120_000) });
      return toolResultText(shapeAgentEfficiency(data), MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // get_metrics(metric="enrollments")
  const enrollmentsWindow = trailingWindow(365, 30);
  reg.add('get_metrics', 'enrollments', defineOp({
    annotations: READ_ONLY,
    notesFor: enrollmentsWindow.note,
    input: {
      tenantId: TenantGuidSchema.optional().describe(tenantIdDescription(ga, delegated, undefined, 'Ignored — usage is scoped to your tenant.')),
      ...enrollmentsWindow.input,
    },
    run: async (args) => {
      const { tenantId: rawTenantId } = args;
      const days = enrollmentsWindow.days(args);
      const tenantId = enforceDelegatedTenant(rawTenantId);
      // GA → /api/global/metrics/usage (tenantId is a filter); Tenant-Admin → /api/metrics/usage
      // (JWT-scoped; tenantId ignored). Routing by role unlocks the MemberRead tenant endpoint
      // for non-GA callers instead of a blanket 403.
      const path = pickGlobalOrTenantPath('/api/global/metrics/usage', '/api/metrics/usage', tenantId);
      const data = await apiFetch<PlatformUsageMetrics>(`${path}${buildQuery({ tenantId, days })}`);
      return toolResultText(shapeUsageMetrics(data), MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // Tool: get_metrics(metric="fleet") — the bounded fleet aggregate. The ONLY delegated tool that takes no tenantId:
  // it calls the two GlobalReadOrDelegatedSubset routes (global/stats/sessions + global/sessions) whose
  // handlers the backend bounds to the caller's managed set — the same aggregate the delegated web
  // dashboard uses. Quota: the call is charged to the caller's own organization (the budget follows the
  // delegating tenant), so every managed tenant is always included. For a Global Admin / Reader the same
  // routes return the unbounded platform-wide view. Not registered for normal (single-tenant) users.
  const fleetWindow = trailingWindow(365, 7);
  if (ga || delegated) reg.add('get_metrics', 'fleet', defineOp({
    annotations: READ_ONLY,
    notesFor: fleetWindow.note,
    input: {
      ...fleetWindow.input,
      pageSize: z.coerce.number().int().min(1).max(200).optional()
        .describe(pageSizeDescription(FLEET_OVERVIEW_PAGE_SIZE, 200)),
      continuation: ContinuationSchema.optional()
        .describe(CONTINUATION_DESCRIPTION),
    },
    run: async (args) => {
      const { pageSize: explicitPageSize, continuation } = args;
      // A follow-up page reports the window its nextLink carries, not this call's default.
      const linkedDays = Number(nextLinkParam(continuation, 'days'));
      const days = Number.isInteger(linkedDays) && linkedDays > 0 ? linkedDays : fleetWindow.days(args);
      const pageSize = pageSizeForCall(explicitPageSize, continuation, FLEET_OVERVIEW_PAGE_SIZE);
      const sessionsPath = followNextLink(FLEET_SESSIONS_PATH, { days, pageSize }, continuation, { pageSize });
      const firstPage = !continuation;
      const [sessions, stats] = await Promise.all([
        // Opted-out tenants leave before the backend's fan-out, so a page is full; the scan stays the
        // guard against an empty page with a nextLink and retries a timeout with a halved pageSize.
        scanCappedPage<SessionListResponse>(
          sessionsPath, FLEET_SESSIONS_PATH, effectivePageSize(pageSize, continuation),
          SESSION_ROW_CHARS.lean, MAX_RESULT_SIZE_CHARS.sessions, false),
        firstPage
          ? (apiFetch<SessionStatsResponse>(`/api/global/stats/sessions${buildQuery({ days })}`))
          : Promise.resolve(undefined),
      ]);
      return toolResultText(
        buildFleetOverview(sessions, stats, days, delegated ? getDelegatedTenantIds() : undefined),
        MAX_RESULT_SIZE_CHARS.sessions,
      );
    },
  }));

  // Tool: get_tenants(view="list") — reuses the /api/config/all endpoint (GlobalReadOrDelegatedSubset tier).
  // The endpoint returns FULL configs (incl. secrets) for a GA; extractTenantList strips
  // them down to TENANT_SAFE_FIELDS before anything reaches the model.
  // For a delegated (MSP) caller the backend bounds the response to the managed subset (secrets
  // already redacted server-side); delegatedTenantListView re-intersects as defense-in-depth and
  // surfaces the caller's home tenant (isHome) so display names resolve for every addressable tenant.
  // Not registered for normal (single-tenant) users.
  if (ga || delegated) reg.add('get_tenants', 'list', defineOp({
    annotations: READ_ONLY,
    input: {
      query: boundedText().optional()
        .describe('Resolve a tenant by name: case-insensitive substring match against domainName (there is no separate ' +
                  'displayName) and, forgivingly, against tenantId. Auto-paginates internally and returns every match in one ' +
                  'call. Ignored if tenantId is also set.'),
      tenantId: TenantGuidSchema.optional()
        .describe('Fetch exactly one tenant by its (case-insensitive) tenantId; an empty list if none exists. Takes ' +
                  'precedence over query.'),
      // Platform roles only: the flag changes only what platform scope lists.
      ...(ga ? {
        detectionImprovementOptOut: FlagSchema.optional()
          .describe('true: only the tenants flagged detectionImprovementOptOut; false: only the others. Filter mode; ' +
                    'combines with query.'),
      } : {}),
      fields: boundedText(MAX_FIELDS_CHARS).optional()
        .describe('Comma-separated subset of safe fields to return (e.g. "tenantId,domainName"). tenantId is always ' +
                  'included; default: all safe fields. An unknown key is refused with the list of keys.'),
      pageSize: z.coerce.number().int().min(1).max(1000).optional()
        .describe(pageSizeDescription(100, 1000,
          ga ? 'Ignored in filter mode (query/tenantId/detectionImprovementOptOut).' : 'Ignored in filter mode (query/tenantId).')),
      continuation: ContinuationSchema.optional()
        .describe(CONTINUATION_DESCRIPTION + ' Ignored in filter mode.'),
    },
    argPolicy: { query: 'text', fields: 'plain', detectionImprovementOptOut: 'plain' },
    run: async (args) => {
      const { query, tenantId, pageSize, continuation } = args;
      // isHome is set here on every row of a delegated list, so naming it is no mistake there.
      const fields = args.fields === undefined ? undefined
        : parseFieldKeys(args.fields, [...TENANT_SAFE_FIELDS, ...(delegated ? ['isHome'] : [])]).join(',');
      // Declared for the platform roles only.
      const detectionImprovementOptOut =
        typeof args.detectionImprovementOptOut === 'boolean' ? args.detectionImprovementOptOut : undefined;

      // Filter mode (query or tenantId): resolve a tenant to its id in ONE tool call
      // instead of making the model page and eyeball. The tool exhausts /api/config/all
      // itself with a large internal page size (the whole tenant population collapses to
      // ~one backend round-trip), then filters in memory. Filtering runs AFTER the same
      // extractTenantList (+ delegatedTenantListView) path the unfiltered listing uses, so
      // it can only ever narrow what the caller was already entitled to see. A query needs
      // domainName to match against, so ensure it survives an otherwise-narrow projection.
      if (query || tenantId || detectionImprovementOptOut !== undefined) {
        // The filter keys must survive an otherwise narrow projection.
        const requested = fields?.split(',').map((f) => f.trim());
        const needed = [
          ...(query ? ['domainName'] : []),
          ...(detectionImprovementOptOut !== undefined ? ['detectionImprovementOptOut'] : []),
        ].filter((key) => requested && !requested.includes(key));
        const scanFields = fields && needed.length > 0 ? `${fields},${needed.join(',')}` : fields;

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

        const matches = filterTenantList(collected, { tenantId, query, detectionImprovementOptOut });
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
    },
  }));

  // query_logs(source="audit")
  reg.add('query_logs', 'audit', defineOp({
    annotations: READ_ONLY,
    input: {
      tenantId: TenantGuidSchema.optional().describe(tenantIdDescription(ga, delegated)),
      ...boundedWindowInput(),
      action: boundedText().optional().describe('Exact action: CREATE, UPDATE, PATCH, DELETE, or one of a session (e.g. "deletion_started", "session_copied").'),
      performedBy: boundedText().optional().describe('Exact actor: a UPN (e.g. "alice@contoso.com"), or "System.Maintenance" for a device the platform blocked.'),
      entityType: boundedText().optional().describe('Exact type of the affected entity (e.g. "TenantConfiguration", "TenantAdmin", "DeviceBlock").'),
      entityId: boundedText(MAX_TABLE_KEY_CHARS).optional().describe('Exact id of the affected entity (e.g. a tenant or session id, a UPN, the serial number of a blocked device).'),
      includeDeletions: FlagSchema.optional().default(false)
        .describe('true: also the sessions the retention deleted on its own.'),
      pageSize: z.coerce.number().int().min(1).max(1000).optional()
        .describe(pageSizeDescription(DEFAULT_FIRST_PAGE_SIZE)),
      continuation: ContinuationSchema.optional()
        .describe(CONTINUATION_DESCRIPTION),
    },
    argPolicy: { action: 'plain', performedBy: 'shape', entityType: 'plain', entityId: 'shape', includeDeletions: 'plain' },
    run: async (args) => {
      const { tenantId: rawTenantId, action, performedBy, entityType, entityId, includeDeletions, continuation } = args;
      // The retention writes one row per deleted session, nine of ten rows of a week. A read that names the
      // action, the actor or the entity gets what it names; the backend's nextLink keeps the choice.
      const withoutRetention = !includeDeletions && action === undefined && performedBy === undefined && entityId === undefined;
      const pageSize = pageSizeForCall(args.pageSize, continuation, DEFAULT_FIRST_PAGE_SIZE);
      const tenantId = enforceDelegatedTenantForPage(rawTenantId, continuation);
      const { from: dateFrom, to: dateTo } = windowBounds(args);
      const basePath = pickGlobalOrTenantPath('/api/global/audit/logs', '/api/audit/logs', tenantId);
      const path = followNextLink(
        basePath,
        {
          tenantId, dateFrom, dateTo, action, performedBy, entityType, entityId, pageSize,
          excludeRetentionDeletions: withoutRetention ? 'true' : undefined,
        },
        continuation,
        { pageSize },
      );
      const data = await apiFetch<AuditLogListResponse>(path);
      return toolResultText({
        ...data,
        logs: withParsedDetails(data.logs),
        ...(withoutRetention && !continuation ? { omittedNote: RETENTION_DELETIONS_NOTE } : {}),
      }, MAX_RESULT_SIZE_CHARS.adminStream);
    },
  }));

  // query_logs(source="ops") — platform scope only (GA and Global Reader); not registered for tenant users.
  if (ga) reg.add('query_logs', 'ops', defineOp({
    annotations: READ_ONLY,
    input: {
      category: z.enum(OPS_EVENT_CATEGORIES).optional().describe('Filter by category (OpsEvents partition key).'),
      eventType: boundedText().optional()
        .describe('Exact event type, case-sensitive (e.g. "AgentEmergencyBreak", "MaintenanceFailed"). Prefer this over fetching a whole category.'),
      severity: z.enum(OPS_EVENT_SEVERITIES).optional()
        .describe('Exact severity. Use minSeverity instead for "this level and worse".'),
      minSeverity: z.enum(OPS_EVENT_SEVERITIES).optional()
        .describe('Threshold: this severity and everything above it (Info < Warning < Error < Critical) — the ladder the ops alert rules use.'),
      tenantId: TenantGuidSchema.optional().describe(tenantIdDescription(ga, delegated)),
      ...boundedWindowInput(90),
      pageSize: z.coerce.number().int().min(1).max(1000).optional()
        .describe(pageSizeDescription(DEFAULT_FIRST_PAGE_SIZE)),
      continuation: ContinuationSchema.optional()
        .describe(CONTINUATION_DESCRIPTION),
    },
    argPolicy: { category: 'plain', eventType: 'plain', severity: 'plain', minSeverity: 'plain' },
    run: async (args) => {
      const { category, eventType, severity, minSeverity, tenantId, continuation } = args;
      const pageSize = pageSizeForCall(args.pageSize, continuation, DEFAULT_FIRST_PAGE_SIZE);
      const { from: dateFrom, to: dateTo } = windowBounds(args);
      const path = followNextLink(
        '/api/global/ops-events',
        { category, eventType, severity, minSeverity, tenantId, dateFrom, dateTo, pageSize },
        continuation,
        { pageSize },
      );
      const data = await apiFetch<OpsEventListResponse>(path);
      return toolResultText({ ...data, events: withParsedDetails(data.events) }, MAX_RESULT_SIZE_CHARS.adminStream);
    },
  }));

  // Tool: get_metrics(metric="verdicts") — platform scope (GA + Global Reader). Operator diagnostics for
  // the session-verdict classifier (internal/docs/backend/verdict-calibration.md) — never a customer surface.
  const verdictsWindow = trailingWindow(180);
  if (ga) reg.add('get_metrics', 'verdicts', defineOp({
    annotations: READ_ONLY,
    notesFor: verdictsWindow.note,
    input: {
      tenantId: TenantGuidSchema.optional().describe(tenantIdDescription(ga, delegated)),
      ...verdictsWindow.input,
      minSharePct: z.coerce.number().min(0).max(100).optional()
        .describe('verdicts: drop paths whose share of the window is below this percentage (e.g. 1). Paths with overrides stay.'),
      top: z.coerce.number().int().min(1).max(100).optional()
        .describe('verdicts: only the N largest paths by session count. Paths with overrides stay.'),
    },
    argPolicy: { minSharePct: 'plain', top: 'plain' },
    run: async (args) => {
      const { tenantId, minSharePct, top } = args;
      const days = verdictsWindow.days(args);
      const data = await apiFetch<VerdictCalibrationResponse>(`/api/global/metrics/verdict-calibration${buildQuery({ tenantId, days })}`);
      return toolResultText(shapeVerdictCalibration(data, { minSharePct, top }), MAX_RESULT_SIZE_CHARS.adminStream);
    },
  }));

  // Tool: get_metrics(metric="growth") — platform scope (GA + Global Reader). Operator growth figures: signups,
  // their activation and the activity of every tenant — never a customer surface.
  const growthWindow = trailingWindow(365);
  if (ga) reg.add('get_metrics', 'growth', defineOp({
    annotations: READ_ONLY,
    notesFor: growthWindow.note,
    input: {
      ...growthWindow.input,
      timeZone: z.string().max(64).optional()
        .describe('growth: IANA zone of the hour/weekday counts, e.g. "Europe/Berlin"; default UTC.'),
      includeTenants: FlagSchema.optional()
        .describe('growth: one row per signup too (ids and dates, no domain) for joins by tenant id.'),
      excludeTenantIds: z.array(z.string().max(64)).max(20).optional()
        .describe('growth: own and test tenants to leave out of every figure; `excludedTenants` counts the matches.'),
    },
    argPolicy: { timeZone: 'plain', includeTenants: 'plain', excludeTenantIds: 'plain' },
    run: async (args) => {
      const { timeZone, includeTenants, excludeTenantIds } = args;
      const query = buildQuery({ days: growthWindow.days(args), timeZone, includeTenants, excludeTenantIds: excludeTenantIds?.join(',') });
      const data = await apiFetch<GrowthMetricsResponse>(`/api/global/metrics/growth${query}`);
      return toolResultText(data, MAX_RESULT_SIZE_CHARS.adminStream);
    },
  }));

  // Tool: get_metrics(metric="tenant_activity") — platform scope (GA + Global Reader). Usage per signed-up customer tenant, as on
  // the GA page Tenant Activity. The shaping lives in tenant-activity-shape.ts; every figure is computed by the backend.
  const tenantActivityWindow = trailingWindow(90);
  if (ga) reg.add('get_metrics', 'tenant_activity', defineOp({
    annotations: READ_ONLY,
    notesFor: tenantActivityWindow.note,
    input: {
      ...tenantActivityWindow.input,
      view: z.enum(TENANT_ACTIVITY_VIEWS).optional()
        .describe('Default summary.'),
      stage: z.enum(TENANT_ACTIVITY_STAGES).optional()
        .describe(`tenant_activity, view=lifecycle: that one stage, up to ${TENANT_ACTIVITY_CAPS.oneStage} rows (active and quiet too).`),
      pageSize: z.coerce.number().int().min(1).max(TENANT_ACTIVITY_CAPS.rankingPageMax).optional()
        .describe(pageSizeDescription(TENANT_ACTIVITY_CAPS.rankingPage, TENANT_ACTIVITY_CAPS.rankingPageMax)),
      continuation: ContinuationSchema.optional()
        .describe(CONTINUATION_DESCRIPTION),
    },
    argPolicy: { view: 'plain', stage: 'plain' },
    run: async (args) => {
      const { stage, continuation } = args;
      // Only view=ranking pages; its nextLink names the view, so a follow-up sent with the nextLink alone stays on it.
      const view = args.view ?? (continuation ? TENANT_ACTIVITY_VIEWS.find((v) => v === nextLinkParam(continuation, 'view')) : undefined) ?? 'summary';
      if (stage && view !== 'lifecycle') {
        throw new InvalidArgumentsError(
          `stage applies to view=lifecycle only; re-send with view=lifecycle and stage=${stage}.`);
      }
      if ((args.pageSize !== undefined || continuation) && view !== 'ranking') {
        throw new InvalidArgumentsError('pageSize and continuation apply to view=ranking only.');
      }
      if (view !== 'ranking') {
        const days = tenantActivityWindow.days(args);
        const data = await apiFetch<GetTenantActivityResponse>(`/api/global/metrics/tenant-activity${buildQuery({ days })}`);
        return toolResultText(shapeTenantActivity(data, view, stage), MAX_RESULT_SIZE_CHARS.adminStream);
      }
      // The backend answers the whole ranking at once; the tool cuts the page, and its nextLink carries the window.
      const page = offsetPageRequest('/api/global/metrics/tenant-activity', { days: tenantActivityWindow.days(args), view },
        continuation, args.pageSize, TENANT_ACTIVITY_CAPS.rankingPage);
      const data = await apiFetch<GetTenantActivityResponse>(page.path);
      const shaped = shapeTenantActivity(data, view, undefined, page);
      return toolResultText({ ...shaped, nextLink: offsetNextLink(page, Number(shaped.total)) }, MAX_RESULT_SIZE_CHARS.adminStream);
    },
  }));

  // get_platform(view="session_reports") — platform scope only (GA and Global Reader); not registered for tenant users.
  if (ga) reg.add('get_platform', 'session_reports', defineOp({
    annotations: READ_ONLY,
    input: {
      tenantId: TenantGuidSchema.optional().describe(tenantIdDescription(ga, delegated)),
      pageSize: z.coerce.number().int().min(1).max(1000).optional()
        .describe(pageSizeDescription(DEFAULT_FIRST_PAGE_SIZE)),
      continuation: ContinuationSchema.optional()
        .describe(CONTINUATION_DESCRIPTION),
    },
    run: async (args) => {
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
    },
  }));

  // ── Community rule submissions ────────────────────────────────────────
  // The submission id (12 hex chars, the session-report shape) is the handle for the whole
  // review: list → get → test_rule(mode="validate") / test_rule(mode="session") → review → repo commit → reseed.

  // get_platform(view="rule_submissions") — platform scope (GA + Global Reader).
  if (ga) reg.add('get_platform', 'rule_submissions', defineOp({
    annotations: READ_ONLY,
    input: {
      submissionId: z.string().trim().regex(/^[0-9a-f]{12}$/i).optional()
        .describe('One submission in full: the 12-character id from a list row. Not with the list filters.'),
      tenantId: TenantGuidSchema.optional().describe(tenantIdDescription(ga, delegated)),
      status: z.enum(RULE_SUBMISSION_STATUSES).optional()
        .describe('One effective status. "published" lists the approved submissions whose rule is live in the global catalog.'),
      pageSize: z.coerce.number().int().min(1).max(1000).optional()
        .describe(pageSizeDescription(DEFAULT_FIRST_PAGE_SIZE)),
      continuation: ContinuationSchema.optional()
        .describe(CONTINUATION_DESCRIPTION),
    },
    argPolicy: { submissionId: 'plain', status: 'plain' },
    run: async (args) => {
      if (args.submissionId) {
        const extra = (['tenantId', 'status', 'pageSize', 'continuation'] as const).filter((k) => args[k] !== undefined);
        if (extra.length > 0) throw new InvalidArgumentsError(`submissionId reads one submission; ${extra.join(', ')} filter the list.`);
        const detail = await apiFetch<RuleSubmissionDetailResponse>(`/api/global/rule-submissions/${encodeURIComponent(args.submissionId)}`);
        return toolResultText(detail, MAX_RESULT_SIZE_CHARS.small);
      }
      const { tenantId, continuation } = args;
      const pageSize = pageSizeForCall(args.pageSize, continuation, DEFAULT_FIRST_PAGE_SIZE);
      // "published" is not a stored status: ask the backend for the approved rows and keep the live ones.
      // The nextLink says "published" so that a follow-up page sent with it alone keeps the filter, and
      // the backend still gets "approved" (its continuation token is bound to that status).
      const requested = continuation?.startsWith('/api/') ? nextLinkParam(continuation, 'status') : args.status;
      const wantsPublished = requested === 'published';
      const status = wantsPublished ? 'approved' : args.status;
      const path = followNextLink(
        '/api/global/rule-submissions',
        { tenantId, status, pageSize },
        continuation,
        { pageSize, ...(wantsPublished ? { status } : {}) },
      );
      const data = await apiFetch<RuleSubmissionListResponse>(path);
      if (wantsPublished) {
        const submissions = data.submissions.filter((s) => s.status === 'published');
        const nextLink = data.nextLink ? withQueryOverrides(data.nextLink, { status: 'published' }) : data.nextLink;
        return toolResultText({ ...data, count: submissions.length, submissions, nextLink }, MAX_RESULT_SIZE_CHARS.adminStream);
      }
      return toolResultText(data, MAX_RESULT_SIZE_CHARS.adminStream);
    },
  }));

  // manage_rules(action="review") — real Global Admin only (write).
  if (strictGa) reg.add('manage_rules', 'review', defineOp({
    annotations: MUTATING,
    input: {
      submissionId: z.string().trim().regex(/^[0-9a-f]{12}$/i).describe('The 12-character submission id.'),
      decision: z.enum(RULE_SUBMISSION_DECISIONS).describe('approve or decline.'),
      reviewComment: z.string().max(4000).optional()
        .describe('Shown to the submitter. Required for decline; for approve it explains the adaptation, if any.'),
      willBeAdapted: FlagSchema.optional()
        .describe('approve only — the published rule will be adapted (generalised) before it ships.'),
      publishedRuleId: boundedText().trim().optional()
        .describe('approve only — the reserved id the rule ships under; must be free in catalog, global partition and other approvals.'),
    },
    argPolicy: { submissionId: 'plain', decision: 'plain', reviewComment: 'shape', willBeAdapted: 'plain', publishedRuleId: 'plain' },
    run: async (args) => {
      const { submissionId, decision, reviewComment, willBeAdapted, publishedRuleId } = args;
      const data = await apiFetch<ReviewRuleSubmissionResponse>(
        `/api/global/rule-submissions/${encodeURIComponent(submissionId)}`,
        {
          method: 'PATCH',
          body: jsonBody<ReviewRuleSubmissionRequest>({ decision, reviewComment, willBeAdapted, publishedRuleId }),
        },
      );
      return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // manage_rules(action="delete_submission") — real Global Admin only (write). Test/demo rows, or a tenant's request.
  if (strictGa) reg.add('manage_rules', 'delete_submission', defineOp({
    annotations: MUTATING,
    input: {
      submissionId: z.string().trim().regex(/^[0-9a-f]{12}$/i).describe('The 12-character submission id.'),
    },
    argPolicy: { submissionId: 'plain' },
    run: async (args) => {
      const data = await apiFetch<SuccessMessageResponse>(
        `/api/global/rule-submissions/${encodeURIComponent(args.submissionId)}`,
        { method: 'DELETE' },
      );
      return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // manage_rules(action="reseed") — real Global Admin only (write): the publish step.
  if (strictGa) reg.add('manage_rules', 'reseed', defineOp({
    annotations: MUTATING,
    input: {
      type: z.enum(RULE_SUBMISSION_KINDS).describe('Which catalog to reseed: analyze or gather.'),
    },
    argPolicy: { type: 'plain' },
    run: async (args) => {
      const data = await apiFetch<ReseedFromGitHubResponse>(
        `/api/rules/reseed-from-github?type=${encodeURIComponent(args.type)}`,
        { method: 'POST' },
      );
      return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // get_platform(view="maintenance") — platform scope (GA + Global Reader): the maintenance catalog with
  // every task's cadence and last run, and the state of the run as a whole (D-460). Platform state, no tenant data.
  if (ga) reg.add('get_platform', 'maintenance', defineOp({
    annotations: READ_ONLY,
    input: {},
    run: async () => {
      const data = await apiFetch<MaintenanceTasksResponse>('/api/maintenance/tasks');
      // The wire leaves the period of an on-request task out; the notes explain periodHours=null, so it is said.
      const tasks = data.tasks.map((task) => ({ ...task, periodHours: task.periodHours ?? null }));
      return toolResultText({ ...data, tasks }, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // run_maintenance — real Global Admin only (write): queues a maintenance run of the named tasks or of
  // every task (D-460). The first tool on a 202/409 route: the 202 carries the runId, a 409 is an error with a hint.
  if (strictGa) reg.addSole('run_maintenance', defineOp({
    annotations: MUTATING,
    input: {
      tasks: boundedList(z.enum(MAINTENANCE_TASK_NAMES), MAINTENANCE_TASK_NAMES.length).min(1).optional()
        .describe('The tasks to run. Give either tasks or all=true.'),
      all: FlagSchema.optional().describe('true runs every task of the catalog, the on-request ones included.'),
      date: z.string().regex(/^\d{4}-\d{2}-\d{2}$/).optional()
        .describe('yyyy-MM-dd, at most yesterday (UTC): the day the date-taking tasks work on.'),
    },
    argPolicy: { tasks: 'plain', all: 'plain', date: 'plain' },
    run: async (args) => {
      const queued = await apiFetch<TriggerMaintenanceResponse>('/api/maintenance/trigger', {
        method: 'POST',
        body: jsonBody<TriggerMaintenanceRequest>({ tasks: args.tasks, all: args.all ?? false, date: args.date }),
      });
      return toolResultText({
        ...queued,
        followUp: `Queued as run ${queued.runId}. Progress: get_platform(view="maintenance") (lastRun.currentTask). Outcome: ` +
          `query_logs(source="ops", eventType="MaintenanceCompleted"), the event whose details.runId is ${queued.runId}.`,
      }, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // manage_session(action="copy") — real Global Admin only (write). action=copy copies one finished session into a tenant under
  // a new session id for demos; a call without planToken is the dry run and writes nothing.
  if (strictGa) reg.add('manage_session', 'copy', defineOp({
    annotations: MUTATING,
    input: {
      sessionId: SessionIdSchema.describe('The session to copy.'),
      targetTenantId: TenantGuidSchema.describe('The receiving tenant.'),
      sourceTenantId: TenantGuidSchema.optional().describe('The session\'s tenant, if the lookup does not know the session.'),
      replacements: boundedList(
        z.object({ from: boundedText(MAX_REPLACEMENT_CHARS), to: boundedText(MAX_REPLACEMENT_CHARS) }), MAX_COPY_LIST_ENTRIES).optional()
        .describe('On top of the dry run\'s suggestions: the same from overrides one, to equal to from keeps the value, ' +
                  'a new from is replaced everywhere (case-insensitive; letters-and-digits values as whole words).'),
      scrub: FlagSchema.optional().describe('Within one tenant: replace identities too.'),
      namePool: boundedList(boundedText(), MAX_COPY_LIST_ENTRIES).optional().describe('first.last names instead of the built-in pool.'),
      timeShiftDays: z.number().int().min(-TIME_SHIFT_MAX_DAYS).max(TIME_SHIFT_MAX_DAYS).optional().describe('Move the session by whole days; not with startDate.'),
      startDate: z.string().regex(/^\d{4}-\d{2}-\d{2}$/).optional().describe('yyyy-MM-dd: the UTC day the session starts on.'),
      allowFuture: FlagSchema.optional().describe('Accept session times after now.'),
      geo: z.object({ city: boundedText(), region: boundedText(), country: boundedText(), latitude: z.number(), longitude: z.number() })
        .optional().describe('New location (two-letter country); drops the network operator.'),
      note: boundedText(MAX_NOTE_CHARS).optional().describe('Operator note of the copy (the receiving tenant sees it).'),
      planToken: boundedText().optional().describe('Token of a clean dry run; only with it is anything written.'),
    },
    // replacements, namePool and note name the source's people and domains: the tool log keeps their count only.
    argPolicy: {
      targetTenantId: 'plain', sourceTenantId: 'plain', replacements: 'shape', scrub: 'plain', namePool: 'shape',
      timeShiftDays: 'plain', startDate: 'plain', allowFuture: 'plain', geo: 'shape', note: 'drop', planToken: 'plain',
    },
    run: async (args) => {
      const { sessionId, ...body } = args;
      const data = await apiFetch<SessionCopyResponse>(`/api/global/sessions/${encodeURIComponent(sessionId)}/copy`, {
        method: 'POST',
        body: jsonBody<SessionCopyRequest>(body),
        signal: AbortSignal.timeout(SESSION_DATA_TIMEOUT_MS),
      });
      return toolResultText(data, MAX_RESULT_SIZE_CHARS.adminStream);
    },
  }));

  // get_platform(view="deployment") — platform scope; every source but the device app's build
  // is a public endpoint, the tool saves the operator eight fetches and the drift arithmetic.
  if (ga) reg.add('get_platform', 'deployment', defineOp({
    annotations: READ_ONLY,
    input: {},
    run: async () => {
      const state = await collectDeploymentState(() => apiFetch<IngestHealthCheckResponse>('/api/health/ingest'));
      return toolResultText(state, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // get_platform(view="report_download") — platform scope; the report-ZIP counterpart of
  // get_session(view="diagnostics") (same ticket model, its own ticket purpose and container).
  if (ga) reg.add('get_platform', 'report_download', defineOp({
    annotations: READ_ONLY,
    input: {
      blobName: boundedText(MAX_BLOB_NAME_CHARS).min(1).describe(
        'Flat blob name from get_platform(view="session_reports"): `blobName` (report ZIP, …_diag_request_….zip), ' +
        '`diagnosticsBlobName` (preserved diagnostics copy, …_diag_archive_….zip) or a diag-files report (…_diag_files_….zip).'),
    },
    argPolicy: { blobName: 'plain' },
    run: async (args) => {
      const { blobName } = args;
      const ticket = await apiFetch<DiagnosticsDownloadTicketResponse>('/api/global/session-reports/download-ticket', {
        method: 'POST',
        body: jsonBody<DownloadTicketRequest>({ blobName }),
      });

      if (!ticket?.url) {
        throw new Error('Backend did not return a download URL for the report ticket.');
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
          'timeline.txt) against the live session (get_session(view="summary") / query_events(mode="timeline")). The URL expires at ' +
          'expiresAt — re-call this tool for a fresh one.',
        ...(kind === 'preserved-diagnostics' ? { zipLayoutResource: 'get_resource(name="diag_zip_layout")' } : {}),
      }, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // get_platform(view="annotations") — platform scope (GA + Global Reader).
  if (ga) reg.add('get_platform', 'annotations', defineOp({
    annotations: READ_ONLY,
    input: {
      tenantId: TenantGuidSchema.optional().describe(tenantIdDescription(ga, delegated)),
      lane: z.enum(ANNOTATION_LANES).optional()
        .describe('One annotation lane.'),
      verdict: z.enum(ANNOTATION_VERDICTS).optional()
        .describe('One structured verdict.'),
      ruleId: boundedText().optional()
        .describe('Only annotations whose rule-id snapshot contains this rule (e.g. "ANALYZE-ESP-001").'),
      query: z.string().trim().min(1).max(200).optional()
        .describe('annotations: free text, a case-insensitive substring of the note or the verdict ' +
          '(e.g. "wifi switch" finds every session someone described that way). Not matched against lane, author or rule ids.'),
      ...boundedWindowInput(),
      pageSize: z.coerce.number().int().min(1).max(1000).optional()
        .describe(pageSizeDescription(DEFAULT_FIRST_PAGE_SIZE)),
      continuation: ContinuationSchema.optional()
        .describe(CONTINUATION_DESCRIPTION),
    },
    argPolicy: { lane: 'plain', verdict: 'plain', ruleId: 'plain', query: 'text' },
    run: async (args) => {
      const { tenantId, lane, verdict, ruleId, query, continuation } = args;
      const pageSize = pageSizeForCall(args.pageSize, continuation, DEFAULT_FIRST_PAGE_SIZE);
      const { from: dateFrom, to: dateTo } = windowBounds(args);
      const basePath = '/api/global/session-annotations';
      const path = followNextLink(
        basePath,
        { tenantId, lane, verdict, ruleId, q: query, dateFrom, dateTo, pageSize },
        continuation,
        { pageSize },
      );
      // The backend fills the page past opted-out tenants and the filters within a budget per call; a
      // page that spends it before the first match comes back empty with a nextLink (`partial`).
      const data = await scanWithTimeoutFallback<SessionAnnotationListResponse>(path, basePath, effectivePageSize(pageSize, continuation));
      return toolResultText(data, MAX_RESULT_SIZE_CHARS.adminStream);
    },
  }));

  // manage_session(action="annotate") — real Global Admin only (write).
  if (strictGa) reg.add('manage_session', 'annotate', defineOp({
    annotations: MUTATING,
    input: {
      sessionId: SessionIdSchema.describe('Session UUID to annotate.'),
      tenantId: TenantGuidSchema.optional()
        .describe('The session\'s tenant; resolved from the session when omitted.'),
      verdict: z.enum(ANNOTATION_VERDICTS).nullable().optional()
        .describe('Structured verdict, or null to clear it.'),
      note: z.string().max(4096).nullable().optional()
        .describe('Free-text note (max 4096 chars), or null.'),
    },
    argPolicy: { verdict: 'plain', note: 'shape' },
    run: async (args) => {
      const { sessionId, tenantId, verdict, note } = args;
      if (verdict === undefined && note === undefined) {
        throw new InvalidArgumentsError(
          'Pass verdict and/or note: an omitted one stays, null clears it, and both cleared delete the annotation. ' +
          'get_platform(view="annotations") reads the current one.');
      }
      const query = tenantId ? `?tenantId=${encodeURIComponent(tenantId)}` : '';
      // The backend replaces the whole lane and deletes it when both fields are empty (the portal's form
      // always sends both). A call that names one field reads the current annotation first, so the
      // other one stays instead of being wiped.
      const current = verdict === undefined || note === undefined
        ? (await apiFetch<GetSessionAnnotationsResponse>(`/api/sessions/${sessionId}/annotations${query}`))
          .annotations.find((a) => a.lane === PLATFORM_ANNOTATION_LANE)
        : undefined;
      const body: UpsertSessionAnnotationRequest = {
        verdict: (verdict === undefined ? current?.verdict : verdict) ?? undefined,
        note: (note === undefined ? current?.note : note) ?? undefined,
      };
      const data = await apiFetch<UpsertSessionAnnotationResponse | UpsertSessionAnnotationDeletedResponse>(
        `/api/sessions/${sessionId}/annotations/${PLATFORM_ANNOTATION_LANE}${query}`,
        { method: 'PUT', body: jsonBody<UpsertSessionAnnotationRequest>(body) });
      return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // ── Raw Data Tools ────────────────────────────────────────────────────

  // query_events(mode="raw")
  reg.add('query_events', 'raw', defineOp({
    annotations: READ_ONLY,
    input: {
      tenantId: TenantGuidSchema.optional().describe(tenantIdDescription(ga, delegated, 'Scope to one tenant; omit for cross-tenant or to auto-resolve from sessionId.')),
      sessionId: SessionIdSchema.optional().describe('Filter to a specific session'),
      eventType: boundedText().optional().describe('Event type filter (e.g. "app_install_failed", "script_failed")'),
      severity: z.enum(EVENT_SEVERITIES).optional(),
      source: boundedText().optional().describe('Filter by event source/app name (substring match)'),
      ...boundedWindowInput(),
      fields: boundedText(MAX_FIELDS_CHARS).optional()
        .describe('Keep-list of column names; PartitionKey + RowKey always kept. Columns: PartitionKey, RowKey, Timestamp (storage write time), OccurredUtc (event time), EventId, SessionId, TenantId, EventType, Severity (int), Source, Phase (int), Message, Sequence, DataJson (raw string), ReceivedAt, SentAt, OriginalTimestamp, TimestampClamped, CausedByTransitionStepIndex, CausedBySignalOrdinal. Default: all but DataJson on an unfiltered read; the full row on a filtered read (eventType/severity/source).'),
      pageSize: z.coerce.number().int().min(1).max(1000).optional()
        .describe(pageSizeDescription(DEFAULT_FIRST_PAGE_SIZE, 1000, 'Index rows walked per call. When the projection includes DataJson the ceiling is ' + RAW_EVENTS_PAYLOAD_PAGE_MAX + ' (default ' + RAW_EVENTS_PAYLOAD_PAGE_DEFAULT + '); a larger value is refused.')),
      continuation: ContinuationSchema.optional()
        .describe(CONTINUATION_DESCRIPTION),
    },
    argPolicy: { eventType: 'plain', severity: 'plain', source: 'plain', fields: 'plain' },
    run: async (args) => {
      const { tenantId: rawTenantId, sessionId, eventType, severity, source, fields: explicitFields, continuation } = args;
      const { from: startedAfter, to: startedBefore } = windowBounds(args);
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
      const data = withEventLogTimeNote(withEventTypeNote(
        await scanWithTimeoutFallback(path, basePath, effectivePageSize(pageSize, continuation)),
        eventType,
        !continuation && !severity && !source && !startedAfter && !startedBefore,
      ));
      // Announce the omission in-band so a reader of the result knows DataJson exists and how to get it.
      return toolResultText(leanDefaultApplied ? { ...data, ...LEAN_RAW_EVENT_OMISSION } : data, MAX_RESULT_SIZE_CHARS.events);
    },
  }));

  // ── Admin Diagnostic Tools ────────────────────────────────────────────
  // Security note: query_table and query_logs(source="telemetry") accept arbitrary OData/KQL
  // expressions over every tenant's rows. They are therefore gated on `strictGa` (real Global
  // Admin only), NOT the broader platform scope. The backend hides secret columns in raw rows,
  // because this answer ends up in a transcript.
  // The backend endpoints (global/raw/tables, global/raw/logs) are GlobalAdminOnly to match.

  // query_table — real Global Admin only (strictGa); not registered for anyone else.
  if (strictGa) reg.addSole('query_table', defineOp({
    annotations: READ_ONLY,
    input: {
      tableName: boundedText().optional()
        .describe('Table name (e.g. "Sessions", "Events", "RuleResults", "TenantConfiguration"). Omit to list the tables.'),
      partitionKey: boundedText(MAX_TABLE_KEY_CHARS).optional().describe('Filter by exact partition key (usually TenantId)'),
      rowKeyPrefix: boundedText(MAX_TABLE_KEY_CHARS).optional().describe('Filter by row key prefix'),
      filter: boundedText(MAX_FILTER_CHARS).optional().describe('OData filter expression (e.g. "Status eq \'Failed\'")'),
      fields: boundedText(MAX_FIELDS_CHARS).optional()
        .describe('Comma-separated column names to keep (e.g. "PartitionKey,RowKey,Status", case-insensitive); other ' +
                  'columns are dropped server-side. PartitionKey and RowKey are always kept.'),
      pageSize: z.coerce.number().int().min(1).max(1000).optional()
        .describe(pageSizeDescription(DEFAULT_FIRST_PAGE_SIZE)),
      continuation: ContinuationSchema.optional()
        .describe(CONTINUATION_DESCRIPTION),
    },
    argPolicy: { tableName: 'plain', partitionKey: 'text', rowKeyPrefix: 'text', filter: 'text', fields: 'plain' },
    run: async (args) => {
      const { partitionKey, rowKeyPrefix, filter, fields, continuation } = args;
      // The nextLink names the table in its path, so a follow-up page may come without tableName.
      const tableName = args.tableName ?? nextLinkPathArg(continuation, '/api/global/raw/tables/');
      if (!tableName) {
        const extra = Object.entries({ partitionKey, rowKeyPrefix, filter, fields, pageSize: args.pageSize, continuation })
          .filter(([, v]) => v !== undefined).map(([k]) => k);
        if (extra.length > 0) throw new InvalidArgumentsError(`${extra.join(', ')} need a tableName; omit them to list the tables.`);
        const tables = await apiFetch<ListRawTablesResponse>('/api/global/raw/tables');
        return toolResultText(tables, MAX_RESULT_SIZE_CHARS.small);
      }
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
      const note = filter && !continuation && data.count === 0
        ? await missingColumnNote(filter, `${basePath}${buildQuery({ partitionKey, rowKeyPrefix, pageSize: COLUMN_SAMPLE_ROWS })}`)
        : {};
      return toolResultText({ ...data, ...note }, MAX_RESULT_SIZE_CHARS.rawTable);
    },
  }));

  // query_logs(source="telemetry") — real Global Admin only (strictGa); not registered for anyone else.
  if (strictGa) reg.add('query_logs', 'telemetry', defineOp({
    annotations: READ_ONLY_OPEN,
    input: {
      query: boundedText(MAX_KQL_CHARS).describe(
        'KQL, e.g. "traces | where message contains \'error\' | take 50" (single-quoted strings, reserved names as [\'kind\']). The window (from, ' +
        'days or timespan) bounds the scan; ago() only filters inside it.'),
      ...boundedWindowInput(),
      timespan: boundedText().optional()
        .describe('ISO 8601 duration ending at to or now (default PT1H; e.g. PT30M, P1D). from and days win over it.'),
      store: z.enum(LOG_SOURCES).optional().default('backend')
        .describe(
          'backend (default): API App Insights: requests (customDimensions.Source == \'WorkerMiddleware\' = one row ' +
          'per HTTP call), traces, exceptions, customEvents, dependencies. web: portal App Insights: pageViews, browser ' +
          'customEvents, browserTimings. mcp: MCP Log Analytics: ContainerAppConsoleLogs_CL (log lines; ' +
          'parse_json(Log_s)), ContainerAppSystemLogs_CL (replica starts, scaling, revisions; Reason_s).'),
      budgetSeconds: z.coerce.number().int().min(5).max(180).optional().default(30)
        .describe('Server-side wall-clock budget for the query (5-180, default 30). Raise it for multi-day summarize scans instead of retrying a timeout.'),
    },
    argPolicy: { query: 'text', timespan: 'plain', store: 'plain', budgetSeconds: 'plain' },
    run: async (args) => {
      const budget = args.budgetSeconds ?? 30;
      const data = await apiFetch<QueryBackendLogsResponse>('/api/global/raw/logs', {
        method: 'POST',
        body: jsonBody<LogQueryRequest>({ query: args.query, timespan: windowTimespan(args), source: args.store, budgetSeconds: budget }),
        // The backend enforces the budget; the client only needs to outlast it (token mint + transfer margin).
        signal: AbortSignal.timeout((budget + 15) * 1000),
      });
      return toolResultText(data.partial ? { ...data, partialNote: PARTIAL_QUERY_NOTE } : data, MAX_RESULT_SIZE_CHARS.rawTable);
    },
  }));

  // ── Tenant-config write surface (transactional) ───────────────────────
  // Security note: all five operations are strictGa (real Global Admin only). Backend backing per
  // route (EndpointAccessPolicyCatalog): GET .../backups and POST .../revert are GlobalAdminOnly;
  // PATCH config/{tenantId}/fields is TenantAdminOrGA and GET config/{tenantId} is MemberRead
  // (secrets redacted for non-admins) — for those two the strictGa registration is the MCP-side
  // decision to keep the operator config surface off the Reader/tenant catalog, NOT a claim that
  // the backend would refuse a tenant admin on the same URL with their own token.
  // get_tenants(view="config") is read-only but ALSO strictGa: its full-config view (even redacted)
  // exposes operational settings no Reader needs.
  // The write flow is transactional server-side: fail-closed pre-write snapshot →
  // ETag-conditional write → re-read → verify that EXACTLY the intended fields
  // changed → automatic rollback on drift. Every change is revertible.

  if (strictGa) reg.add('get_tenants', 'config', defineOp({
    annotations: READ_ONLY,
    input: {
      tenantId: TenantGuidSchema.describe('Tenant ID (GUID) whose configuration to read.'),
    },
    run: async (args) => {
      // view=redacted is load-bearing: without it the backend serves a GA the
      // clear-text secrets, which must never enter model context (pinned by
      // security-guards tests).
      // X-Tenant-Config asks for the stored row: the backend caches a configuration per
      // instance, and this read is how a caller checks what manage_tenant_config(action="update") just wrote.
      const data = await apiFetch<TenantConfiguration>(
        `/api/config/${encodeURIComponent(args.tenantId)}?view=redacted`,
        { headers: { 'X-Tenant-Config': 'stored' } });
      return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  if (strictGa) reg.add('get_tenants', 'config_schema', defineOp({
    annotations: READ_ONLY,
    input: {},
    run: async () => {
      const data = await apiFetch<GetTenantConfigFieldsSchemaResponse>('/api/config/fields-schema');
      return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  if (strictGa) reg.add('manage_tenant_config', 'update', defineOp({
    annotations: MUTATING,
    input: {
      tenantId: TenantGuidSchema.describe('Tenant ID (GUID) whose configuration to change.'),
      fields: boundedObject(MAX_CONFIG_PATCH_CHARS)
        .describe('Object of fieldName → newValue for ONLY the fields to change (e.g. {"dataRetentionDays": 90}). ' +
                  'Field names, JSON types and writability come from get_tenants(view="config_schema"); get_tenants(view="config") ' +
                  'shows the CURRENT values but not the full field set, so it cannot tell you what is writable.'),
      reason: boundedText(MAX_NOTE_CHARS).min(1)
        .describe('REQUIRED: why this change is being made. Stored with the backup snapshot and the audit log entry.'),
    },
    // `fields` carries the REAL clear-text values (webhook/SAS URLs, custom
    // headers). Tool logging records only the field names — values live in the
    // GA-gated backup snapshot and audit log, never in the container log stream.
    argPolicy: { fields: 'shape', reason: 'shape' },
    run: async (args) => {
      const data = await apiFetch<TenantConfigPatchOutcomeResponse>(`/api/config/${encodeURIComponent(args.tenantId)}/fields`, {
        method: 'PATCH',
        body: jsonBody<PatchTenantConfigurationFieldsRequest>({ fields: args.fields, reason: args.reason }),
      });
      return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  if (strictGa) reg.add('get_tenants', 'config_backups', defineOp({
    annotations: READ_ONLY,
    input: {
      tenantId: TenantGuidSchema.describe('Tenant ID (GUID) whose backups to list.'),
    },
    run: async (args) => {
      const data = await apiFetch<ListTenantConfigBackupsResponse>(`/api/config/${encodeURIComponent(args.tenantId)}/backups`);
      return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  if (strictGa) reg.add('manage_tenant_config', 'revert', defineOp({
    annotations: MUTATING,
    input: {
      tenantId: TenantGuidSchema.describe('Tenant ID (GUID) whose configuration to revert.'),
      backupId: boundedText().min(1)
        .describe('REQUIRED for revert: a backupId from get_tenants(view="config_backups") or from the answer of an update.'),
      includeProtectedFields: FlagSchema.optional()
        .describe('DANGEROUS, default false: also restore plan/trial, homedAppClientId and auth-provenance fields ' +
                  'from the snapshot. Only set when the snapshot\'s values for those are explicitly wanted.'),
      reason: boundedText(MAX_NOTE_CHARS).min(1)
        .describe('REQUIRED: why this revert is being made. Stored with the new backup and the audit log entry.'),
    },
    argPolicy: { backupId: 'plain', includeProtectedFields: 'plain', reason: 'shape' },
    run: async (args) => {
      const data = await apiFetch<TenantConfigPatchOutcomeResponse>(`/api/config/${encodeURIComponent(args.tenantId)}/revert`, {
        method: 'POST',
        body: jsonBody<RevertTenantConfigurationRequest>({
          backupId: args.backupId,
          includeProtectedFields: args.includeProtectedFields ?? false,
          reason: args.reason,
        }),
      });
      return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // Tool: get_metrics(metric="rules")
  reg.add('get_metrics', 'rules', defineOp({
    annotations: READ_ONLY,
    input: {
      tenantId: TenantGuidSchema.optional().describe(tenantIdDescription(ga, delegated)),
      ruleType: z.enum(['analyze', 'gather']).optional().describe('rules: one rule type.'),
      ...boundedWindowInput(),
      includeTrends: FlagSchema.optional().describe(
        'rules: per-rule daily trend rows (date/fireCount/evaluationCount). ' +
        'Combine with a narrow date window to stay under the response cap.'),
    },
    argPolicy: { ruleType: 'plain', includeTrends: 'plain' },
    run: async (args) => {
      const tenantId = enforceDelegatedTenant(args.tenantId);
      // The rows are keyed by UTC day: the backend compares these dates with the key, so only the date goes out.
      const { from: startDate, to: endDate } = windowDates(args);
      const params: Record<string, string | undefined> = { startDate, endDate, ruleType: args.ruleType };
      if (tenantId) params.tenantId = tenantId;
      const prefix = pickGlobalOrTenantPath('/api/global/metrics', '/api/metrics', tenantId);
      const data = await apiFetch<RuleStatsResponse>(`${prefix}/rule-stats${buildQuery(params)}`);
      return toolResultText(shapeRuleStats(data, args.includeTrends === true), MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // Tool: get_metrics(metric="vulnerabilities")
  const vulnerabilityWindow = trailingWindow(365, 30);
  reg.add('get_metrics', 'vulnerabilities', defineOp({
    annotations: READ_ONLY,
    notesFor: vulnerabilityWindow.note,
    input: {
      tenantId: TenantGuidSchema.optional().describe(tenantIdDescription(ga, delegated)),
      ...vulnerabilityWindow.input,
      topN: z.coerce.number().int().min(1).max(100).optional().default(20)
        .describe('vulnerabilities: how many top CVEs, ranked by affected sessions; also sizes topSoftware (at most 20).'),
      includeSelfUpdating: FlagSchema.optional().default(false)
        .describe('vulnerabilities: count self-updating software too.'),
    },
    argPolicy: { topN: 'plain', includeSelfUpdating: 'plain' },
    run: async (args) => {
      const { tenantId: rawTenantId, topN, includeSelfUpdating } = args;
      const tenantId = enforceDelegatedTenant(rawTenantId);
      const days = vulnerabilityWindow.days(args);
      const prefix = pickGlobalOrTenantPath('/api/global/metrics/vulnerability', '/api/metrics/vulnerability', tenantId);
      const requestedAt = Date.now();
      const data = await apiFetch<CveExposureSummary>(
        `${prefix}${buildQuery({ tenantId, days, topN, includeSelfUpdating: includeSelfUpdating || undefined })}`);
      return toolResultText({ ...rollingWindow(days, requestedAt), ...data }, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // Tool: get_metrics(metric="apps") — per-app install health over a time window.
  // Registered for ALL callers; role-aware routing (mirrors get_metrics(metric="enrollments")) unlocks the
  // MemberRead tenant endpoint for non-GA instead of a blanket 403.
  const appsWindow = trailingWindow(365, 30);
  reg.add('get_metrics', 'apps', defineOp({
    annotations: READ_ONLY,
    notesFor: appsWindow.note,
    input: {
      tenantId: TenantGuidSchema.optional().describe(tenantIdDescription(ga, delegated, undefined, 'Ignored — metrics are scoped to your tenant.')),
      ...appsWindow.input,
    },
    run: async (args) => {
      const tenantId = enforceDelegatedTenant(args.tenantId);
      const days = appsWindow.days(args);
      // GA → /api/global/metrics/app (tenantId is a filter); Tenant-Admin → /api/metrics/app
      // (JWT-scoped; tenantId ignored).
      const path = pickGlobalOrTenantPath('/api/global/metrics/app', '/api/metrics/app', tenantId);
      const requestedAt = Date.now();
      const data = await apiFetch<AppMetricsResponse>(`${path}${buildQuery({ tenantId, days })}`);
      return toolResultText({ ...rollingWindow(days, requestedAt), ...data }, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // Tool: get_session(view="timing") — F1 "where did the enrollment time go?" (insights spec §F1).
  // Two modes over PRE-COMPUTED rows (nothing derived at request time): a per-session
  // breakdown, or the fleet's rolling 30-day rollup per enrollment class. Registered for ALL
  // callers with the usual role-aware routing.
  reg.add('get_metrics', 'time', defineOp({
    annotations: READ_ONLY,
    input: {
      tenantId: TenantGuidSchema.optional().describe(tenantIdDescription(ga, delegated, undefined, 'Ignored — data is scoped to your tenant.')),
      enrollmentClass: boundedText().optional().describe('time: one enrollment class as the rows name it, e.g. "whiteglove".'),
      includeDaily: FlagSchema.optional()
        .describe(ga ? 'time: daily trend rows (default only with tenantId; without one, add enrollmentClass).' : 'time: daily trend rows (default true).'),
    },
    argPolicy: { enrollmentClass: 'plain', includeDaily: 'plain' },
    run: async (args) => {
      const tenantId = enforceDelegatedTenant(args.tenantId);
      const path = pickGlobalOrTenantPath('/api/global/metrics/time-attribution', '/api/metrics/time-attribution', tenantId);
      const data = await apiFetch<TimeAttributionMetricsResponse>(`${path}${buildQuery({ tenantId })}`);
      // Across all tenants the daily rows (one per day and class) measured 300k+ characters, over the
      // cap on every call; one tenant's stay far below it, so only the platform-wide default drops them.
      const platformWide = ga && !tenantId;
      return toolResultText(
        shapeTimeAttribution(data, { enrollmentClass: args.enrollmentClass, includeDaily: args.includeDaily ?? !platformWide, platformWide }),
        MAX_RESULT_SIZE_CHARS.adminStream,
      );
    },
  }));

  // One session's time breakdown: the session view of the same attribution.
  reg.add('get_session', 'timing', defineOp({
    annotations: READ_ONLY,
    input: {
      sessionId: SessionIdSchema.describe('Session UUID'),
      tenantId: TenantGuidSchema.optional().describe(tenantIdDescription(ga, delegated, 'Optional; resolved from the session when omitted.', 'Optional; resolved from the session when omitted.')),
    },
    run: async (args) => {
      const tenantId = enforceDelegatedTenant(args.tenantId);
      const data = await apiFetch<GetSessionTimeAttributionResponse>(`/api/sessions/${args.sessionId}/time-attribution${buildQuery({ tenantId })}`);
      // The wire leaves an absent breakdown out; the notes explain breakdown=null, so it is said.
      return toolResultText({ ...data, ...otherTenantNote(tenantId, data.breakdown?.tenantId), breakdown: data.breakdown ?? null }, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // Tool: get_metrics(metric="devices") — F2 device history / First-Time-Right (insights spec §F2).
  // Two modes over rows the terminal seam + maintenance sweep maintain (journey semantics are
  // server-side; nothing is re-derived here): a per-device terminal-enrollment chain by serial
  // number, or the fleet FTR rollup. Registered for ALL callers with role-aware routing —
  // same placement as get_session(view="timing").
  const devicesWindow = trailingWindow(365);
  reg.add('get_metrics', 'devices', defineOp({
    annotations: READ_ONLY,
    notesFor: devicesWindow.note,
    input: {
      serialNumber: z.string().min(1).max(128).optional()
        .describe(`devices: one device serial number (case-insensitive${ga ? '; needs tenantId' : ''}); omit for the fleet rollup.`),
      ...devicesWindow.input,
      tenantId: TenantGuidSchema.optional().describe(tenantIdDescription(ga, delegated,
        'Required with serialNumber: the device\'s tenant. Fleet rollup: scope to one tenant; omit for cross-tenant.',
        'Ignored — data is scoped to your tenant.')),
    },
    argPolicy: { serialNumber: 'shape' },
    run: async (args) => {
      const { serialNumber, tenantId: rawTenantId } = args;
      const tenantId = enforceDelegatedTenant(rawTenantId);
      if (serialNumber) {
        // Member route with TenantScoping.QueryParam — the same route serves every role; a GA/delegated
        // caller passes tenantId for cross-tenant reads. Without one it reads the caller's own tenant,
        // where a customer's device would come back as unknown.
        if (ga && !tenantId) {
          throw new InvalidArgumentsError(
            'tenantId is required with serialNumber, the history is kept per tenant: ' +
            'find_sessions(serialNumber=..., fields="sessionId,tenantId") names it.');
        }
        const data = await apiFetch<GetDeviceHistoryResponse>(`/api/metrics/device-history${buildQuery({ serialNumber, tenantId })}`);
        // The wire leaves an absent history out; the notes explain history=null, so it is said.
        return toolResultText({ ...data, history: data.history ?? null }, MAX_RESULT_SIZE_CHARS.small);
      }
      const days = devicesWindow.days(args);
      const path = pickGlobalOrTenantPath('/api/global/metrics/device-journeys', '/api/metrics/device-journeys', tenantId);
      const requestedAt = Date.now();
      const data = await apiFetch<DeviceJourneyMetricsResponse>(`${path}${buildQuery({ tenantId, days })}`);
      return toolResultText({ ...calendarWindow(data.windowDays, requestedAt), ...data }, MAX_RESULT_SIZE_CHARS.adminStream);
    },
  }));

  // Tool: get_metrics(metric="peers") — the organization next to the other organizations of each comparison group.
  // Registered for ALL callers: one MemberRead route with TenantScoping.QueryParam serves every role, and the
  // backend decides who sees the comparison (404 PeerBenchmarkNotAvailable otherwise).
  reg.add('get_metrics', 'peers', defineOp({
    annotations: READ_ONLY,
    notesFor: (args) => (ga && !args.tenantId ? `Without tenantId this is your own tenant (${getHomeTenantId()}), not the platform.` : undefined),
    input: {
      tenantId: TenantGuidSchema.optional().describe(tenantIdDescription(ga, delegated, 'Scope to one tenant; omit for your own tenant.')),
    },
    run: async (args) => {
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
        throw error;
      }
    },
  }));

  // Tool: get_metrics(metric="software") — installed-software catalog from the SoftwareInventory table.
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
        tenantId: TenantGuidSchema.optional()
          .describe('Tenant whose inventory to read (required for scope="inventory"; ignored for scope="unmatched").'),
        scope: z.enum(['inventory', 'unmatched']).optional()
          .describe('software: "inventory" (default) = one tenant\'s full software catalog (needs tenantId). "unmatched" = cross-tenant software with no CPE mapping yet.'),
      }
    : delegated
      ? {
          // Delegated (MSP) callers get the per-tenant inventory only (no cross-tenant "unmatched" scope),
          // but DO need a tenantId selector to name one of their managed tenants (required; enforced below).
          tenantId: TenantGuidSchema.optional()
            .describe(tenantIdDescription(false, true)),
        }
      : {};
  reg.add('get_metrics', 'software', defineOp({
    annotations: READ_ONLY,
    input: {
      ...inventoryScopeShape,
      pageSize: z.coerce.number().int().min(1).max(500).optional()
        .describe(pageSizeDescription(100, 500)),
      continuation: ContinuationSchema.optional()
        .describe(CONTINUATION_DESCRIPTION),
    },
    argPolicy: { scope: 'plain' },
    run: async (args) => {
      const { tenantId: rawTenantId, scope: explicitScope, pageSize, continuation } = args as {
        tenantId?: string; scope?: 'inventory' | 'unmatched'; pageSize?: number; continuation?: string;
      };
      // Delegated (MSP): require a managed tenantId; the per-tenant inventory is the only scope they get
      // (scope="unmatched" is GA-only and not in their schema); a follow-up page carries the tenant in
      // its nextLink. No-op for GA/Reader/tenant users.
      const tenantId = enforceDelegatedTenantForPage(rawTenantId, continuation);
      // A follow-up page names its scope by the path of its nextLink.
      const scope = explicitScope ?? (continuation?.split('?', 1)[0] === UNMATCHED_SOFTWARE_PATH ? 'unmatched' : 'inventory');
      // GA-only cross-tenant CPE-gap view. The backend pages it itself (skip/take) and serves at most
      // its own page cap however many rows were asked for, so the next page starts after the rows that
      // arrived; counting the rows asked for would skip the difference.
      if (ga && scope === 'unmatched') {
        const page = offsetPageRequest(UNMATCHED_SOFTWARE_PATH, {}, continuation, pageSize, 100);
        const data = await apiFetch<GetUnmatchedSoftwareResponse>(withQueryOverrides(page.path, { skip: page.offset, take: page.pageSize }));
        const nextLink = offsetNextLink(page, data?.total ?? 0, data?.software?.length ?? 0);
        return toolResultText({ ...data, offset: page.offset, nextLink }, MAX_RESULT_SIZE_CHARS.adminStream);
      }
      // Per-tenant inventory. GA → /api/vulnerability/software-inventory (needs tenantId);
      // Tenant-Admin → /api/metrics/software-inventory (JWT-scoped; tenantId not in schema).
      // The GA inventory endpoint requires a tenantId and 400s without one — guard the first page
      // up front with actionable guidance instead of surfacing a raw 400 from a no-arg call (a
      // follow-up page carries the tenantId in its nextLink).
      if (ga && !tenantId && !continuation) {
        throw new InvalidArgumentsError(
          "tenantId is required for scope='inventory' as a Global Admin. " +
          'Pass a tenantId (use get_tenants(view="list") to discover IDs), or use scope="unmatched" for the ' +
          'cross-tenant view of software with no CPE mapping yet.',
        );
      }
      // Endpoint returns the whole inventory in one shot, so page it client-side.
      const page = offsetPageRequest(
        pickGlobalOrTenantPath('/api/vulnerability/software-inventory', '/api/metrics/software-inventory', tenantId),
        { tenantId }, continuation, pageSize, 100);
      const data = await apiFetch<SoftwareInventoryResponse>(page.path);
      return toolResultText(paginateInventory(data, page), MAX_RESULT_SIZE_CHARS.adminStream);
    },
  }));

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
  reg.addSole('get_resource', defineOp({
    annotations: READ_ONLY,
    input: {
      name: z
        .enum(RESOURCE_NAMES)
        .describe('Resource name'),
      section: z.string().trim().min(1).max(64).optional()
        .describe('One top-level key of the resource (' + describeResourceSections() + '). Omit for the whole resource.'),
    },
    argPolicy: { name: 'plain', section: 'plain' },
    run: async (args) => {
      const data = getResourceContent(args.name);
      if (!args.section) return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);

      const sections = resourceSections(data);
      if (!sections.includes(args.section)) {
        throw new InvalidArgumentsError(
          sections.length === 0
            ? `Resource "${args.name}" has no sections — call it without "section".`
            : `Resource "${args.name}" has no section "${args.section}". Available sections: ${sections.join(', ')}.`,
        );
      }
      return toolResultText(
        { resource: args.name, section: args.section, content: (data as Record<string, unknown>)[args.section] },
        MAX_RESULT_SIZE_CHARS.small,
      );
    },
  }));
}
