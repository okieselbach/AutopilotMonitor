import { z } from 'zod';
import { ApiError, apiFetch, buildQuery, jsonBody, DEFAULT_FIRST_PAGE_SIZE, effectivePageSize, enforceDelegatedTenant, enforceDelegatedTenantForPage, followNextLink, getHomeTenantId, nextLinkParam, nextLinkPathArg, pageSizeForCall, pickGlobalOrTenantPath, scanWithTimeoutFallback } from '../client.js';
import { defineOp, type OperationRegistry } from './operation-tool.js';
import type { CatalogContext } from './catalog.js';
import { ALL_FIELDS, CVE_ROW_KEY, LEAN_CVE_FIELDS, LEAN_CVE_NOTE, LEAN_SESSION_FIELDS, SESSION_FIELDS_DESCRIPTION, SESSION_ROW_CHARS, leanFieldsFor, leanRowsOmission, parseSessionFields, projectionFor, rowCharsOf, trimFullRows, withoutEmptyColumns, withoutProjection } from './session-fields.js';
import { InvalidArgumentsError, READ_ONLY, MAX_RESULT_SIZE_CHARS, FlagSchema, LEAN_EVENT_FIELDS, LEAN_EVENT_OMISSION, leanFieldSelection, SUMMARY_EVENT_FIELDS, scanCappedPage, toolResultText, SessionIdSchema, isBenignHealthDetectionReport, foreignSuccessRunIds, isCorrectedForeignFailure, tenantIdDescription, pageSizeDescription, CONTINUATION_DESCRIPTION, ContinuationSchema, supportOnlyNotice, boundedWindowInput, trailingWindow, windowBounds, rollingWindow, withEventLogTimeNote, sharedRanks } from './shared.js';
import { lookupErrorCode } from '../error-code-catalog.js';
import { withEventTypeNote, assertKnownDevicePropertyKeys } from '../resource-catalog.js';
import { interpolateAnalysisResults, resolvedPresentationOf } from '../interpolate-rule-template.js';
import { buildSessionCoverage } from '../session-coverage.js';
import { buildAppInstalls } from '../session-app-installs.js';
import { scriptNameField, scriptNameNote, scriptNamesOf } from '../script-names.js';
import { shapeVulnerabilityReport } from '../vulnerability-shape.js';
import { API_BASE_URL } from '../config.js';
import type {
  QueryRawSessionsResponse,
  BlockedDeviceListResponse,
  DiagnosticsDownloadTicketResponse,
  DownloadTicketRequest,
  EnrollmentEvent,
  GetRuleResultsResponse,
  GetSessionAnnotationsResponse,
  GetVulnerabilityReportResponse,
  GetSessionDiagnosisResponse,
  GetSessionEventsResponse,
  GetSessionResponse,
  ImePatternHealthCell,
  ImePatternHealthPattern,
  ImePatternHealthResponse,
  ImeVersionHistoryEntry,
  ImeVersionHistoryLeanEntry,
  MetricsSummaryResponse,
  MetricsSummaryTenantItem,
  SessionExportTicketResponse,
  CveSessionListResponse,
} from '../generated/wire-types.generated.js';
// Generated vocabularies (values, not just types) — see wire-vocabularies.generated.ts.
import { EVENT_SEVERITIES, SESSION_STATUSES } from '../generated/wire-vocabularies.generated.js';

// ── Session summary constants ───────────────────────────────────────────

// Exported so a drift test (event-types-drift.test.ts) can assert every member
// is a real Constants.EventTypes value — a phantom here silently degrades
// get_session(view="summary") (noise leaks in, real events never key-rank).
export const EXCLUDED_EVENT_TYPES = new Set([
  'performance_snapshot', 'agent_metrics_snapshot',
  'performance_collector_stopped', 'agent_metrics_collector_stopped',
  'gather_result', 'gather_rules_collection_completed',
  'software_inventory_analysis', 'security_audit',
  'device_location', 'ntp_time_check', 'ime_agent_version',
]);
export const KEY_EVENT_TYPES = new Set([
  'phase_transition', 'esp_phase_changed', 'enrollment_type_detected',
  'app_install_started', 'app_install_completed', 'app_install_failed', 'app_install_skipped',
  'app_tracking_summary',
  'enrollment_complete', 'enrollment_failed', 'completion_check',
  'desktop_arrived', 'hello_policy_detected', 'waiting_for_hello', 'hello_completion_timeout',
  'agent_started', 'agent_shutdown', 'agent_shutting_down', 'agent_trace',
  'script_started', 'script_completed', 'script_failed', 'historic_ime_replay_detected',
  'vulnerability_report', 'system_sleep_episode',
  // Info-level counterpart of entra_user_affinity_pending (Warning — admitted by severity):
  // one line per agent run that disproves the hybrid affinity diagnosis, so it must key-rank.
  'ime_user_token_acquired',
]);
// Phase-defining events promoted to the top of the triage timeline. Module-level
// (not handler-local) so the same drift test can validate it.
export const PHASE_EVENT_TYPES = new Set([
  'phase_transition', 'esp_phase_changed', 'enrollment_type_detected',
  'enrollment_complete', 'enrollment_failed', 'desktop_arrived',
]);
// Info-level key events that carry an outcome. When the timeline is cut they outrank the info-level
// starts: ranked equal, the earliest events won and the end of a long session vanished from the timeline.
export const INFO_OUTCOME_EVENT_TYPES = new Set([
  'app_install_completed', 'app_install_skipped', 'script_completed', 'app_tracking_summary',
]);
// Where a cumulative app summary stops being superseded by the next one (foldableKeyEvents).
const PHASE_BOUNDARY_EVENT_TYPES = new Set(['phase_transition', 'esp_phase_changed']);
const APP_OUTCOME_EVENT_TYPES = new Set(['app_install_completed', 'app_install_failed', 'app_install_skipped']);

/**
 * Key events that only repeat what the timeline already says, folded out before the cap:
 * - an Info `app_tracking_summary` is a cumulative snapshot (the agent counts every app it has seen), so
 *   the next one supersedes it; the last one before each phase boundary and the last one overall stay;
 * - an `app_install_started` with the same message as the previous one and no app outcome in between is
 *   the same install going on after its download (IME reports Installing before and after Downloading).
 * A Warning or Error event is never folded. Exported for the unit tests.
 */
export function foldableKeyEvents<E extends Partial<EnrollmentEvent>>(events: readonly E[]): Set<E> {
  const folded = new Set<E>();
  const chronological = [...events].sort((a, b) => String(a.timestamp ?? '').localeCompare(String(b.timestamp ?? '')));
  let openSummary: E | undefined;
  let lastStartMessage: string | undefined;
  for (const e of chronological) {
    const type = String(e.eventType ?? '');
    const info = String(e.severity ?? '') === 'Info';
    if (PHASE_BOUNDARY_EVENT_TYPES.has(type)) openSummary = undefined;
    if (APP_OUTCOME_EVENT_TYPES.has(type)) lastStartMessage = undefined;
    if (type === 'app_tracking_summary' && info) {
      if (openSummary) folded.add(openSummary);
      openSummary = e;
    }
    if (type === 'app_install_started') {
      const message = String(e.message ?? '');
      if (info && message !== '' && message === lastStartMessage) folded.add(e);
      lastStartMessage = message;
    }
  }
  return folded;
}

/** What the cap left out of the timeline: how many per event type, and their time span. */
export function droppedKeyEvents(dropped: ReadonlyArray<Partial<EnrollmentEvent>>): Record<string, unknown> | undefined {
  if (dropped.length === 0) return undefined;
  const byType: Record<string, number> = {};
  for (const e of dropped) {
    const type = String(e.eventType ?? '');
    byType[type] = (byType[type] ?? 0) + 1;
  }
  const times = dropped.map((e) => String(e.timestamp ?? '')).filter((t) => t !== '').sort();
  return {
    byType: Object.fromEntries(Object.entries(byType).sort(([a, x], [b, y]) => y - x || a.localeCompare(b))),
    ...(times.length > 0 ? { from: times[0], to: times[times.length - 1] } : {}),
  };
}

// Mirrors the agent's 24 h source-timestamp staleness clamp (session eaf3d8c4).
const HISTORIC_REPLAY_THRESHOLD_MS = 24 * 60 * 60 * 1000;

/**
 * True when an event is replayed history from a previous enrollment: legacy agents replay
 * IME log content surviving a re-enrollment, stamping the rejected source-line time as
 * `data.rejectedSourceTimestamp` — more than 24 h older than the event stamp means the
 * activity happened during a previous enrollment. Newer agents suppress these at the
 * source; this filter covers sessions recorded by older agents. A rejected timestamp in
 * the FUTURE (clock jump) is genuine current activity and passes through. Exported so the
 * unit tests can pin the predicate.
 */
export function isHistoricImeReplay(e: Record<string, unknown>): boolean {
  const data = e.data as Record<string, unknown> | undefined;
  const rejected = data?.rejectedSourceTimestamp ?? data?.rejected_source_timestamp;
  if (typeof rejected !== 'string' || rejected.length === 0) return false;
  const rej = Date.parse(rejected);
  const ts = Date.parse(String(e.timestamp ?? ''));
  return Number.isFinite(rej) && Number.isFinite(ts) && ts - rej > HISTORIC_REPLAY_THRESHOLD_MS;
}
const SEVERITY_RANK: Record<string, number> = { Trace: -1, Debug: 0, Info: 1, Warning: 2, Error: 3, Critical: 4 };
// Phase labels MUST mirror the backend EnrollmentPhase enum and the web's
// phaseConstants.ts (the product's source of truth). The only per-enrollment
// difference is phase 3: "Apps (Device)" on V1 vs "App Installation" on V2.
// -1 = Unknown (events without an explicit phase), 99 = Failed (terminal).
const V1_PHASE_NAMES: Record<number, string> = {
  [-1]: 'Unknown', 0: 'Start', 1: 'Device Preparation', 2: 'Device Setup', 3: 'Apps (Device)',
  4: 'Account Setup', 5: 'Apps (User)', 6: 'Finalizing Setup', 7: 'Complete', 99: 'Failed',
};
const V2_PHASE_NAMES: Record<number, string> = { ...V1_PHASE_NAMES, 3: 'App Installation' };
const phaseName = (phase: unknown, enrollmentType: unknown): string => {
  const map = enrollmentType === 'v2' ? V2_PHASE_NAMES : V1_PHASE_NAMES;
  const n = Number(phase);
  return map[n] ?? String(phase ?? 'Unknown');
};

/** Upper bound of the reboot-count filters: far above any session, so the schema names a real number. */
const REBOOT_COUNT_CAP = 1000;

// ── Registration ────────────────────────────────────────────────────────

export function addSessionOperations(reg: OperationRegistry, ctx: CatalogContext): void {
  const { ga, strictGa, delegated } = ctx;
  // Session-bound reads (get_session, events, summary, diagnostics) resolve the tenant from the
  // session itself; the standard scope / default-tenant wording would be wrong for them.
  const SESSION_TENANT_TEXT = 'Optional; resolved from the session when omitted.';
  const sessionTenantIdDescription = tenantIdDescription(ga, delegated, SESSION_TENANT_TEXT, SESSION_TENANT_TEXT);

  // find_sessions(by="filters")
  reg.add('find_sessions', 'filters', defineOp({
    annotations: READ_ONLY,
    input: {
      tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated)),
      status: z.enum(SESSION_STATUSES).optional()
        .describe('Enrollment status filter. Pending = White Glove pre-provisioning done, awaiting user enrollment; ' +
                  'Stalled = no progress for a while (non-terminal, can heal back to InProgress).'),
      serialNumber: z.string().optional().describe('Device serial number (exact match)'),
      deviceName: z.string().optional().describe('Device name, from its start (e.g. "DESKTOP-")'),
      manufacturer: z.string().optional().describe('Manufacturer, from the start of the name (e.g. "Dell" finds "Dell Inc.")'),
      model: z.string().optional().describe('Model, from the start of the name, written as the vendor does (e.g. "Latitude", "ThinkPad T14")'),
      osBuild: z.string().optional().describe('OS build number prefix (e.g. "26100")'),
      enrollmentType: z.enum(['v1', 'v2']).optional().describe('Autopilot enrollment type'),
      isPreProvisioned: FlagSchema.optional().describe('Filter by White Glove / pre-provisioned enrollment'),
      isHybridJoin: FlagSchema.optional().describe('Filter by Hybrid Azure AD Join'),
      isSelfDeployingProfile: FlagSchema.optional().describe(
        'Filter by self-deploying/kiosk Autopilot profile (CloudAssignedOobeConfig bits 0x20|0x40, agent-detected at registration)'),
      isCloudPc: FlagSchema.optional().describe(
        'Windows 365 Cloud PC as detected by the agent (Windows365 registry key AND CloudManagedDesktopExtension service; sticky-true). ' +
        'Independent of validatedBy="CloudPc" (server-side Graph check). False on sessions from agents predating the field.'),
      geoCountry: z.string().optional().describe('Country of enrollment (2-letter ISO code, e.g. "DE", "US")'),
      ...boundedWindowInput(),
      agentVersion: z.string().optional().describe('Monitor Agent version (e.g. "2.0.1520"); with its +commit exactly that build'),
      agentVersionPrefix: z.string().optional()
        .describe('Monitor Agent version prefix (e.g. "2.0." = every 2.0.x build); agentVersion wins over it.'),
      imeAgentVersion: z.string().optional().describe('IME Agent version (exact, e.g. "1.109.102.0")'),
      imeAgentVersionPrefix: z.string().optional()
        .describe('IME Agent version prefix (e.g. "1.109." = every 1.109.x build); imeAgentVersion wins over it.'),
      rebootCountMin: z.coerce.number().int().min(0).max(REBOOT_COUNT_CAP).optional()
        .describe('At least this many reboots during enrollment (e.g. 5). Sessions from before the count existed are excluded.'),
      rebootCountMax: z.coerce.number().int().min(0).max(REBOOT_COUNT_CAP).optional()
        .describe('At most this many reboots during enrollment.'),
      connectionType: z.enum(['WiFi', 'Ethernet']).optional()
        .describe('Network medium the device reported last; a switch during enrollment shows only in its ' +
                  'network_state_change events. Sessions from before the column existed are excluded.'),
      groupTag: z.string().optional().describe('Autopilot group tag (exact, case-insensitive)'),
      deviceEndpoint: z.string().optional().describe('Backend host the device reported to (exact, case-insensitive)'),
      fields: z.string().optional().describe(SESSION_FIELDS_DESCRIPTION),
      format: z.enum(['summary', 'raw']).optional().default('summary')
        .describe('summary: curated camelCase rows. raw: the literal stored SessionsIndex rows, every column verbatim in PascalCase (OsEdition, GeoCity, FailureSource, LastEventAt, …); no deviceProperties or rebootCount filters.'),
      deviceProperties: z.record(z.string(), z.string()).optional().describe(
        'Keys "eventType.propertyName" from get_resource(name="device_properties"); unknown prefix rejected. ' +
        'Exact match; numeric ">=8" (>=, <=, >, <); "ARM*" = prefix; "True"/"False"; arrays: substring of any element. ' +
        'E.g. {"tpm_status.specVersion": "2.0"}.'
      ),
      pageSize: z.coerce.number().int().min(1).max(1000).optional()
        .describe(pageSizeDescription(DEFAULT_FIRST_PAGE_SIZE, 1000, 'Raise it for full sweeps.')),
      continuation: ContinuationSchema.optional().describe(CONTINUATION_DESCRIPTION),
    },
    argPolicy: {
      status: 'plain', serialNumber: 'shape', deviceName: 'shape', manufacturer: 'plain', model: 'plain',
      osBuild: 'plain', enrollmentType: 'plain', isPreProvisioned: 'plain', isHybridJoin: 'plain',
      isSelfDeployingProfile: 'plain', isCloudPc: 'plain', geoCountry: 'plain', agentVersion: 'plain',
      agentVersionPrefix: 'plain', imeAgentVersion: 'plain', imeAgentVersionPrefix: 'plain', rebootCountMin: 'plain',
      rebootCountMax: 'plain', connectionType: 'plain', groupTag: 'plain', deviceEndpoint: 'plain', fields: 'plain',
      format: 'plain', deviceProperties: 'shape',
    },
    run: async (args) => {
      const { format, deviceProperties, tenantId: rawTenantId, pageSize: explicitPageSize, continuation, days, from, to, fields: rawFields, ...filters } = args;
      const { from: startedAfter, to: startedBefore } = windowBounds({ days, from, to });
      // The summary rows take the checked session keys, lean ones without fields=; format="raw" projects
      // literal PascalCase columns and answers every column without fields=.
      const requested = format === 'raw' ? undefined : parseSessionFields(rawFields);
      const leanFields = leanFieldsFor(filters);
      const { fields, leanDefaultApplied } = format === 'raw'
        ? { fields: rawFields, leanDefaultApplied: false }
        : projectionFor(requested, continuation, leanFields);
      const rest = { ...filters, fields, startedAfter, startedBefore };
      const pageSize = pageSizeForCall(explicitPageSize, continuation, DEFAULT_FIRST_PAGE_SIZE);
      // Delegated (MSP): require a managed tenantId (no aggregate); a page-2 call carries it inside the
      // continuation nextLink. No-op for GA/Reader/tenant users.
      const tenantId = enforceDelegatedTenantForPage(rawTenantId, continuation);
      if (format === 'raw') {
        const summaryOnly = Object.entries({ deviceProperties, rebootCountMin: rest.rebootCountMin, rebootCountMax: rest.rebootCountMax })
          .filter(([, v]) => v !== undefined).map(([k]) => k);
        if (summaryOnly.length > 0) throw new InvalidArgumentsError(`${summaryOnly.join(', ')} filter the summary format only.`);
        // The literal SessionsIndex rows; the backend projects fields= (PascalCase columns) and echoes it in its nextLink.
        const rawBase = pickGlobalOrTenantPath('/api/global/raw/sessions', '/api/raw/sessions', tenantId);
        const rawPath = followNextLink(rawBase, { ...rest, tenantId, pageSize }, continuation, { pageSize, fields: rest.fields });
        // The backend fills a page within a budget per call; a sparse filter can spend it before the first match,
        // which leaves an empty page with a nextLink (`partial`): scan on like the summary.
        const rawPage = await scanCappedPage<QueryRawSessionsResponse>(
          rawPath, rawBase, effectivePageSize(pageSize, continuation), rowCharsOf(rawPath, SESSION_ROW_CHARS.full), MAX_RESULT_SIZE_CHARS.sessions);
        return toolResultText(rawPage, MAX_RESULT_SIZE_CHARS.sessions);
      }
      // GA → /api/global/search/sessions (tenantId is filter); Tenant-Admin → /api/search/sessions (JWT-bound).
      const basePath = pickGlobalOrTenantPath('/api/global/search/sessions', '/api/search/sessions', tenantId);
      // followNextLink handles full nextLink paths verbatim. For first-page calls
      // we still need to layer in deviceProperties as `prop.<key>` query params,
      // which followNextLink doesn't know about — so build the param record and
      // delegate the URL assembly to it.
      const queryParams: Record<string, string | number | boolean | undefined | null> = { ...rest, tenantId, pageSize };
      if (deviceProperties) {
        // Reject typo'd key prefixes (e.g. "tmp_status.x") so a bad filter is a
        // clear error, not a silent count:0 indistinguishable from a real miss.
        assertKnownDevicePropertyKeys(Object.keys(deviceProperties));
        for (const [key, value] of Object.entries(deviceProperties)) {
          queryParams[`prop.${key}`] = value;
        }
      }
      const followed = followNextLink(basePath, queryParams, continuation, { pageSize, fields });
      const path = requested === ALL_FIELDS ? withoutProjection(followed) : followed;
      // The backend fills a page within a budget per call; a sparse filter can spend it before the first
      // match, which leaves an empty page with a nextLink (`partial`). Auto-exhaust forward so the model
      // never sees a misleading empty-but-continuable page; a timeout is retried once with a halved
      // pageSize on the same cursor.
      const rowChars = rowCharsOf(path, SESSION_ROW_CHARS.full, { keys: LEAN_SESSION_FIELDS, chars: SESSION_ROW_CHARS.lean });
      const page = await scanCappedPage(path, basePath, effectivePageSize(pageSize, continuation), rowChars, MAX_RESULT_SIZE_CHARS.sessions);
      const data = trimFullRows(page, path);
      return toolResultText(leanDefaultApplied ? { ...data, ...leanRowsOmission(leanFields) } : data, MAX_RESULT_SIZE_CHARS.sessions);
    },
  }));

  // find_sessions(by="event")
  reg.add('find_sessions', 'event', defineOp({
    annotations: READ_ONLY,
    input: {
      eventType: z.string().optional().describe('Event type from get_resource(name="event_types") (e.g. "app_install_failed", "enrollment_failed"), or a gather rule\'s own outputEventType'),
      tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated)),
      ...boundedWindowInput(),
      fields: z.string().optional().describe(SESSION_FIELDS_DESCRIPTION),
      pageSize: z.coerce.number().int().min(1).max(1000).optional()
        .describe(pageSizeDescription(DEFAULT_FIRST_PAGE_SIZE, 1000, 'Raise it for full sweeps.')),
      continuation: ContinuationSchema.optional().describe(CONTINUATION_DESCRIPTION),
    },
    argPolicy: { eventType: 'plain', fields: 'plain' },
    run: async (args) => {
      const { eventType, tenantId: rawTenantId, continuation } = args;
      const { from: startedAfter, to: startedBefore } = windowBounds(args);
      const requested = parseSessionFields(args.fields);
      const { fields, leanDefaultApplied } = projectionFor(requested, continuation, LEAN_SESSION_FIELDS);
      // The backend nextLink carries the eventType, so a follow-up page may come without it.
      if (eventType === undefined && !continuation?.startsWith('/api/')) {
        throw new InvalidArgumentsError('eventType is required unless continuation is the nextLink of a previous by="event" page.');
      }
      const pageSize = pageSizeForCall(args.pageSize, continuation, DEFAULT_FIRST_PAGE_SIZE);
      const tenantId = enforceDelegatedTenantForPage(rawTenantId, continuation);
      // The backend fills the page past index rows of deleted sessions and of opted-out tenants within
      // a budget per call; a page that spends it before the first session comes back empty with a
      // nextLink (`partial`), so scan forward like find_sessions(by="filters"). An empty result for an
      // uncatalogued type says so, so a typo does not read as "no such sessions".
      const basePath = pickGlobalOrTenantPath('/api/global/search/sessions-by-event', '/api/search/sessions-by-event', tenantId);
      const followed = followNextLink(
        basePath,
        { eventType, tenantId, startedAfter, startedBefore, pageSize, fields },
        continuation,
        { pageSize, fields },
      );
      const path = requested === ALL_FIELDS ? withoutProjection(followed) : followed;
      const rowChars = rowCharsOf(path, SESSION_ROW_CHARS.full, { keys: LEAN_SESSION_FIELDS, chars: SESSION_ROW_CHARS.lean });
      const page = await scanCappedPage(path, basePath, effectivePageSize(pageSize, continuation), rowChars, MAX_RESULT_SIZE_CHARS.indexSessions);
      const data = withEventTypeNote(trimFullRows(page, path), eventType, !continuation);
      return toolResultText(leanDefaultApplied ? { ...data, ...leanRowsOmission(LEAN_SESSION_FIELDS) } : data, MAX_RESULT_SIZE_CHARS.indexSessions);
    },
  }));

  // get_session
  reg.add('get_session', 'record', defineOp({
    annotations: READ_ONLY,
    input: {
      sessionId: SessionIdSchema.describe('Session UUID'),
      tenantId: z.string().optional().describe(sessionTenantIdDescription),
      includeAnalysis: FlagSchema.optional().default(false).describe('Include rule analysis results (failure explanations and remediation steps)'),
    },
    argPolicy: { includeAnalysis: 'plain' },
    run: async (args) => {
      const { sessionId, tenantId: rawTenantId, includeAnalysis } = args;
      // Delegated (MSP): the session lives in a managed tenant — require + validate it (the backend
      // rescue authorizes /api/sessions/{id}?tenantId=<managed>). No-op for GA/Reader/tenant users.
      const tenantId = enforceDelegatedTenant(rawTenantId);
      const q = buildQuery({ tenantId } as Record<string, string | undefined>);
      const sessionPromise = apiFetch<GetSessionResponse>(`/api/sessions/${sessionId}${q}`);
      if (!includeAnalysis) {
        const sessionOnly = await sessionPromise;
        return toolResultText(
          { ...supportOnlyNotice(sessionOnly), session: withoutEmptyColumns(sessionOnly.session), analysis: null }, MAX_RESULT_SIZE_CHARS.small);
      }
      // Fetch session + analysis in parallel (was sequential). Substitute
      // {{token}} placeholders so the raw explanation/remediation text never
      // leaks literal {{reason}}/{{appName}}/…. Swallow ONLY 404 (analysis may
      // not exist yet) — a 403/500 is a real failure that must surface.
      const analysisPromise = apiFetch<GetRuleResultsResponse>(`/api/sessions/${sessionId}/analysis${q}`)
        .then(interpolateAnalysisResults)
        .catch((err: unknown) => {
          if (err instanceof ApiError && err.status === 404) return null;
          throw err;
        });
      const [sessionData, analysisData] = await Promise.all([sessionPromise, analysisPromise]);
      return toolResultText(
        { ...supportOnlyNotice(sessionData), session: withoutEmptyColumns(sessionData.session), analysis: analysisData }, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // get_session(view="diagnostics")
  reg.add('get_session', 'diagnostics', defineOp({
    annotations: READ_ONLY,
    input: {
      sessionId: SessionIdSchema.describe('Session UUID'),
      tenantId: z.string().optional().describe(sessionTenantIdDescription),
    },
    run: async (args) => {
      const { sessionId, tenantId: rawTenantId } = args;
      const tenantId = enforceDelegatedTenant(rawTenantId);
      const q = buildQuery({ tenantId } as Record<string, string | undefined>);
      // The { success, session } envelope is the pinned wire contract (GetSessionResponse).
      const sessionResp = await apiFetch<GetSessionResponse>(`/api/sessions/${sessionId}${q}`);
      const session = sessionResp.session;

      const blobName = session.diagnosticsBlobName || '';
      // tenantId for the ticket: explicit arg → session's tenantId → (tenant user) JWT default.
      const resolvedTenantId = tenantId ?? session.tenantId;

      if (!blobName) {
        return toolResultText({
          ...supportOnlyNotice(sessionResp),
          available: false,
          sessionId,
          reason:
            'No diagnostics package was uploaded for this session. This is often expected — the ' +
            'tenant\'s diagnostics upload mode may be Off, or OnFailure on a session that succeeded. ' +
            'Proceed with backend telemetry (get_session(view="summary") / query_events(mode="timeline")).',
        }, MAX_RESULT_SIZE_CHARS.small);
      }

      // Mint a download ticket. MemberRead + cross-tenant scoping enforced backend-side;
      // ?tenantId= is the GA filter / tenant-user validation. blobName travels in the body.
      const ticketPath = `/api/diagnostics/download-ticket${buildQuery({ tenantId: resolvedTenantId } as Record<string, string | undefined>)}`;
      const ticket = await apiFetch<DiagnosticsDownloadTicketResponse>(ticketPath, {
        method: 'POST',
        body: jsonBody<DownloadTicketRequest>({ blobName }),
      });

      if (!ticket?.url) {
        throw new Error('Backend did not return a download URL for the diagnostics ticket.');
      }

      const downloadUrl = ticket.url.startsWith('http') ? ticket.url : `${API_BASE_URL}${ticket.url}`;

      return toolResultText({
        ...supportOnlyNotice(sessionResp),
        available: true,
        sessionId,
        tenantId: resolvedTenantId,
        blobName: ticket.blobName ?? blobName,
        destination: ticket.destination,
        sizeBytes: ticket.sizeBytes ?? null,
        downloadUrl,
        expiresAt: ticket.expiresAt,
      }, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // get_session(view="export"): Global Admin, own tenant only. No tenantId argument: the backend
  // takes the tenant from the caller's token and never reads another tenant's partition.
  if (strictGa) reg.add('get_session', 'export', defineOp({
    annotations: READ_ONLY,
    input: {
      sessionId: SessionIdSchema.describe('Session UUID'),
    },
    run: async (args) => {
      const { sessionId } = args;
      const ticket = await apiFetch<SessionExportTicketResponse>(
        `/api/global/sessions/${encodeURIComponent(sessionId)}/export-ticket`, { method: 'POST' });
      if (!ticket?.url) {
        throw new Error('Backend did not return a download URL for the session export.');
      }
      const downloadUrl = ticket.url.startsWith('http') ? ticket.url : `${API_BASE_URL}${ticket.url}`;
      return toolResultText({
        sessionId: ticket.sessionId,
        tenantId: ticket.tenantId,
        fileName: ticket.fileName,
        downloadUrl,
        expiresAt: ticket.expiresAt,
      }, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // query_events(mode="timeline")
  reg.add('query_events', 'timeline', defineOp({
    annotations: READ_ONLY,
    input: {
      sessionId: SessionIdSchema.optional().describe('Session UUID; a follow-up page takes it from the nextLink'),
      tenantId: z.string().optional().describe(sessionTenantIdDescription),
      eventType: z.string().optional().describe('Only events of this type: a value from get_resource(name="event_types"), or a gather rule\'s own outputEventType'),
      severity: z.enum(EVENT_SEVERITIES).optional(),
      source: z.string().optional().describe('Collector that recorded the event, or a part of its name (e.g. "ImeLogTracker")'),
      fields: z.string().optional()
        .describe('Projection. Omitted on an UNFILTERED read = lean default "' + LEAN_EVENT_FIELDS + '" without the multi-KB "data" payload (omittedFields says so); omitted on a FILTERED read = full events incl. "data". List "data" for the whole payload or "data.<key>" (e.g. "data.errorCode") for single keys. Further keys: eventId, sessionId, tenantId, receivedAt, sentAt, rowKey, originalTimestamp, timestampClamped, causedByTransitionStepIndex, causedBySignalOrdinal.'),
      pageSize: z.coerce.number().int().min(1).max(1000).optional()
        .describe(pageSizeDescription(DEFAULT_FIRST_PAGE_SIZE)),
      continuation: ContinuationSchema.optional().describe(CONTINUATION_DESCRIPTION),
    },
    argPolicy: { eventType: 'plain', severity: 'plain', source: 'plain', fields: 'plain' },
    run: async (args) => {
      const { tenantId: rawTenantId, continuation, eventType, severity, source, fields: explicitFields } = args;
      // The nextLink names the session in its path, so a follow-up page may come without sessionId.
      const sessionId = args.sessionId ?? nextLinkPathArg(continuation, '/api/sessions/', '/events');
      if (sessionId === undefined || !SessionIdSchema.safeParse(sessionId).success) {
        throw new InvalidArgumentsError('sessionId is required unless continuation is the nextLink of a previous timeline page.');
      }
      const pageSize = pageSizeForCall(args.pageSize, continuation, DEFAULT_FIRST_PAGE_SIZE);
      // Default projection follows intent — see leanFieldSelection.
      const { fields, leanDefaultApplied } = leanFieldSelection(explicitFields, continuation, Boolean(eventType || severity || source), LEAN_EVENT_FIELDS);
      const tenantId = enforceDelegatedTenantForPage(rawTenantId, continuation);
      const filteredType = eventType ?? nextLinkParam(continuation, 'eventType');
      const basePath = `/api/sessions/${sessionId}/events`;
      const path = followNextLink(
        basePath,
        { tenantId, pageSize, eventType, severity, source, fields },
        continuation,
        { pageSize, fields },
      );
      // The backend fills a filtered page within a budget per call; a page that spends it before the
      // first match comes back empty with a nextLink (`partial`). Auto-exhaust forward so the model
      // isn't misled by an empty-but-continuable page; a timeout is retried once with a halved
      // pageSize on the same cursor.
      const data = withEventLogTimeNote(withEventTypeNote(
        await scanWithTimeoutFallback(path, basePath, effectivePageSize(pageSize, continuation)),
        eventType,
        !continuation && !severity && !source,
      ));
      // Script events that carry their payload get the script's name. A projection can leave out the type, which is then
      // the one the read filters by, and the tenant, which the argument, the next page or the caller name.
      const { events = [], nextLink } = data as Partial<GetSessionEventsResponse>;
      const typed = events.map((e) => (e.eventType === undefined && filteredType ? { ...e, eventType: filteredType } : e));
      const scriptTenant = events.find((e) => e.tenantId)?.tenantId ?? tenantId ?? nextLinkParam(nextLink ?? continuation, 'tenantId')
        ?? (ga ? undefined : getHomeTenantId());
      const names = await scriptNamesOf(typed, scriptTenant);
      const named = {
        ...data,
        ...(names.size > 0 ? { events: events.map((e, i) => ({ ...e, ...scriptNameField(typed[i], names) })) } : {}),
        ...(filteredType && explicitFields ? scriptNameNote(typed, scriptTenant) : {}),
      };
      // Announce the omission in-band so a reader of the result knows the payload exists and how to get it.
      return toolResultText(leanDefaultApplied ? { ...named, ...LEAN_EVENT_OMISSION } : named, MAX_RESULT_SIZE_CHARS.events);
    },
  }));

  // get_session(view="vulnerabilities") — the stored report only. The route also takes rescan=true, which computes
  // and stores a new one: a write, so this read never sends it.
  reg.add('get_session', 'vulnerabilities', defineOp({
    annotations: READ_ONLY,
    input: {
      sessionId: SessionIdSchema.describe('Session UUID'),
      tenantId: z.string().optional().describe(sessionTenantIdDescription),
    },
    run: async (args) => {
      const tenantId = enforceDelegatedTenant(args.tenantId);
      const data = await apiFetch<GetVulnerabilityReportResponse>(`/api/sessions/${args.sessionId}/vulnerability-report${buildQuery({ tenantId })}`);
      return toolResultText({ sessionId: args.sessionId, ...shapeVulnerabilityReport(data.report) }, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // get_session(view="summary")
  reg.add('get_session', 'summary', defineOp({
    annotations: READ_ONLY,
    input: {
      sessionId: SessionIdSchema.describe('Session UUID'),
      tenantId: z.string().optional().describe(sessionTenantIdDescription),
    },
    run: async (args) => {
      const { sessionId, tenantId: rawTenantId } = args;
      const tenantId = enforceDelegatedTenant(rawTenantId);
      const q = buildQuery({ tenantId } as Record<string, string | undefined>);
      // Unpaginated (the summary ranks the whole timeline) but projected: only the triage
      // fields plus the payload keys the two guards read (SUMMARY_EVENT_FIELDS) travel.
      const eventsQuery = buildQuery({ tenantId, fields: SUMMARY_EVENT_FIELDS } as Record<string, string | undefined>);
      const fetchOpts = { signal: AbortSignal.timeout(90_000) };

      const [sessionData, eventsData, analysisData, annotationsData, diagnosisData] = await Promise.all([
        apiFetch<GetSessionResponse>(`/api/sessions/${sessionId}${q}`, fetchOpts),
        apiFetch<GetSessionEventsResponse>(`/api/sessions/${sessionId}/events${eventsQuery}`, fetchOpts),
        apiFetch<GetRuleResultsResponse>(`/api/sessions/${sessionId}/analysis${q}`, fetchOpts).catch(() => null),
        // Human annotations (verdict + note per lane). Backend filters the platform-internal
        // globaladmin lane for non-global callers — pass-through, no re-shaping needed.
        apiFetch<GetSessionAnnotationsResponse>(`/api/sessions/${sessionId}/annotations${q}`, fetchOpts).catch(() => null),
        // The backend verdict (outcome, cause, failed ESP step, culprits) — built from the row and
        // every event, never from rule confidence. Null when it could not be built.
        apiFetch<GetSessionDiagnosisResponse>(`/api/sessions/${sessionId}/diagnosis${q}`, fetchOpts).catch(() => null),
      ]);

      const s = sessionData.session;

      const overview = {
        sessionId,
        tenantId: s.tenantId ?? tenantId,
        status: s.status,
        failureReason: s.failureReason ?? null,
        // Non-null when the BACKEND declared the success (timeout-sweep reconcile or
        // late-completion upgrade) rather than the agent reporting enrollment_complete.
        reconcileReason: s.reconcileReason || null,
        startedAt: s.startedAt,
        completedAt: s.completedAt ?? null,
        durationSeconds: s.durationSeconds ?? null,
        currentPhase: phaseName(s.currentPhase, s.enrollmentType),
        enrollmentType: s.enrollmentType,
        isPreProvisioned: s.isPreProvisioned ?? false,
        isHybridJoin: s.isHybridJoin ?? false,
        isUserDriven: s.isUserDriven ?? false,
        isSelfDeployingProfile: s.isSelfDeployingProfile ?? false,
        // Agent-detected Windows 365 Cloud PC marker (Windows365 registry key +
        // CloudManagedDesktopExtension service). Independent of validatedBy="CloudPc".
        isCloudPc: s.isCloudPc ?? false,
        // Backend device-validation path that admitted the device at registration:
        // "AutopilotV1" | "CorporateIdentifier" | "DeviceAssociation" | "Bootstrap" | "CloudPc".
        // Null for sessions predating the field or tenants with device validation off.
        validatedBy: s.validatedBy || null,
        // Host name of the backend address the device registered through. Null for sessions
        // registered before the backend recorded it.
        deviceEndpoint: s.deviceEndpoint || null,
        // Why the device registered through its fallback address instead of the preferred
        // one, in the agent's word for it (dns, timeout, tls, ...). Null when it used the
        // preferred address.
        endpointFallbackReason: s.endpointFallbackReason || null,
        // The device's Autopilot registration in Intune as the Autopilot validation read it.
        // Null unless that validation admitted the device (or the session predates the fields).
        autopilotRegistration: (s.autopilotDeviceId || s.autopilotGroupTag || s.autopilotPurchaseOrderId
          || s.autopilotDisplayName || s.autopilotUserAssigned != null)
          ? {
              groupTag: s.autopilotGroupTag ?? null,
              purchaseOrderId: s.autopilotPurchaseOrderId ?? null,
              displayName: s.autopilotDisplayName ?? null,
              userAssigned: s.autopilotUserAssigned ?? null,
            }
          : null,
        device: {
          name: s.deviceName,
          serialNumber: s.serialNumber,
          manufacturer: s.manufacturer,
          model: s.model,
          osBuild: s.osBuild,
          osEdition: s.osEdition,
        },
        agent: {
          version: s.agentVersion,
          imeVersion: s.imeAgentVersion,
        },
        location: (s.geoCountry || s.geoRegion || s.geoCity)
          ? { country: s.geoCountry, region: s.geoRegion, city: s.geoCity }
          : null,
      };

      // Historic-replay filter: replayed app_install_failed events are Error-severity and
      // would inflate errorCount; replayed app_install_* would inflate the appInstalls
      // stats; replayed events would pollute the keyEvents triage timeline. One filter
      // cleans all three. stats.totalEvents therefore counts non-replayed events.
      const allEvents = (eventsData.events ?? []).filter((e) => !isHistoricImeReplay(e));

      // Observation coverage: what the agent could and could not see, folded from the
      // health/lifecycle events that the triage timeline below ranks low or drops.
      const coverage = buildSessionCoverage(s, allEvents);
      // Platform runs IME's saved result proved to carry another script's exit code (D-316).
      const foreignRuns = foreignSuccessRunIds(allEvents);

      let errorCount = 0;
      let warningCount = 0;
      for (const e of allEvents) {
        const sev = String(e.severity ?? '');
        // A compliant health-script detection mis-stamped script_failed/Error is benign —
        // exclude it so a green session's errorCount isn't inflated by routine compliance reports.
        const benign = isBenignHealthDetectionReport(String(e.eventType ?? ''), e.data)
          || isCorrectedForeignFailure(String(e.eventType ?? ''), e.data, foreignRuns);
        if (!benign && (sev === 'Error' || sev === 'Critical')) errorCount++;
        if (sev === 'Warning') warningCount++;
      }

      // Triage timeline: keep noise-free events, sort by relevance (errors >
      // phase transitions > warnings > others, then chronological), cap at 50
      // entries. Heavy `details` payloads are dropped by default — they were the
      // root cause of the previous 80 KB+ responses; callers needing full payloads
      // pull them via query_events(mode="timeline") with the same sessionId.
      const KEY_EVENTS_CAP = 50;
      const keyCandidates = allEvents.filter((e) => {
        const et = String(e.eventType ?? '');
        if (EXCLUDED_EVENT_TYPES.has(et)) return false;
        if (KEY_EVENT_TYPES.has(et)) return true;
        return (SEVERITY_RANK[String(e.severity ?? '')] ?? -1) >= 2;
      });
      const folded = foldableKeyEvents(keyCandidates);
      const allKey = keyCandidates.filter((e) => !folded.has(e));

      const relevanceScore = (e: Partial<EnrollmentEvent>): number => {
        // Benign compliant detection mis-stamped Error → rank as info-level, not top.
        if (isBenignHealthDetectionReport(String(e.eventType ?? ''), e.data)) return 10;
        // A failure that was another script's exit code is not a failure of this one.
        if (isCorrectedForeignFailure(String(e.eventType ?? ''), e.data, foreignRuns)) return 10;
        const sev = SEVERITY_RANK[String(e.severity ?? '')] ?? -1;
        if (sev >= 3) return 100;                        // Error/Critical
        if (PHASE_EVENT_TYPES.has(String(e.eventType ?? ''))) return 60;
        if (sev === 2) return 30;                        // Warning
        if (INFO_OUTCOME_EVENT_TYPES.has(String(e.eventType ?? ''))) return 15; // info-level outcome
        return 10;                                       // info-level key event
      };

      const sortedKey = [...allKey].sort((a, b) => {
        const r = relevanceScore(b) - relevanceScore(a);
        if (r !== 0) return r;
        return String(a.timestamp ?? '').localeCompare(String(b.timestamp ?? ''));
      });

      const truncated = sortedKey.length > KEY_EVENTS_CAP;
      const cappedKey = truncated ? sortedKey.slice(0, KEY_EVENTS_CAP) : sortedKey;
      const dropped = droppedKeyEvents(sortedKey.slice(KEY_EVENTS_CAP));

      // Re-sort the displayed slice chronologically — easier to read as a timeline.
      cappedKey.sort((a, b) => String(a.timestamp ?? '').localeCompare(String(b.timestamp ?? '')));

      const scriptNames = await scriptNamesOf(cappedKey, s.tenantId ?? tenantId);
      const mappedEvents = cappedKey.map((e) => ({
        timestamp: e.timestamp,
        eventType: e.eventType,
        severity: e.severity,
        ...scriptNameField(e, scriptNames),
        // Most agent events carry no phase; "Unknown" on them was noise, so the key stays out (the notes say so).
        ...(phaseName(e.phase, s.enrollmentType) === 'Unknown' ? {} : { phase: phaseName(e.phase, s.enrollmentType) }),
        message: e.message,
        source: e.source,
        // The exit code on a corrected run was another script's: no catalog text for it.
        ...(isCorrectedForeignFailure(String(e.eventType ?? ''), e.data, foreignRuns)
          ? { correctedByImeSavedResult: true }
          : keyEventErrorCode(e.data, e.source)),
      }));

      let analysis = null;
      if (analysisData) {
        // Resolve {{token}} placeholders from each result's matchedConditions
        // before mapping, so issues carry readable text not raw {{...}} tokens.
        interpolateAnalysisResults(analysisData);
        const allResults = analysisData.results ?? [];
        // Resolved findings (session healed after an interim fire) stay in the raw
        // /analysis response for audit but are not open issues; interim findings are
        // preliminary until the enrollment-end pass finalizes them.
        const results = allResults.filter((r) => !r.resolvedAt);
        const resolvedCount = allResults.length - results.length;
        analysis = {
          totalIssues: analysisData.totalIssues ?? results.length,
          criticalCount: analysisData.criticalCount ?? 0,
          highCount: analysisData.highCount ?? 0,
          warningCount: analysisData.warningCount ?? 0,
          ...(resolvedCount > 0 ? { resolvedCount } : {}),
          issues: results.map((r) => {
            // Resolved by interpolateAnalysisResults: facts that were not recorded are already gone.
            const p = resolvedPresentationOf(r);
            return {
              ruleId: r.ruleId,
              ruleTitle: r.ruleTitle,
              severity: r.severity,
              ...(r.isInterim ? { isInterim: true } : {}),
              ...(p ? { role: p.role } : {}),
              ...(p?.summary ? { summary: p.summary } : {}),
              ...(p?.subject ? { subject: p.subject } : {}),
              ...(p && p.facts.length > 0 ? { facts: p.facts } : {}),
              explanation: r.explanation,
              remediation: r.remediation,
            };
          }),
        };
      }

      // Null when no lanes are annotated (or the read failed) — omitting keeps old output stable.
      const annotations =
        annotationsData?.annotations && annotationsData.annotations.length > 0
          ? annotationsData.annotations
          : null;

      const result = {
        ...supportOnlyNotice(sessionData),
        overview,
        coverage,
        headline: diagnosisData?.headline ?? null,
        keyEvents: mappedEvents,
        analysis,
        annotations,
        stats: {
          totalEvents: allEvents.length,
          keyEventsTotal: sortedKey.length,
          keyEventsShown: mappedEvents.length,
          keyEventsTruncated: truncated,
          ...(dropped ? { keyEventsDropped: dropped } : {}),
          keyEventsFolded: folded.size,
          errorCount,
          warningCount,
          appInstalls: buildAppInstalls(allEvents),
        },
      };

      return toolResultText(result, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // get_metrics
  const outcomesWindow = trailingWindow(365, 30);
  reg.add('get_metrics', 'outcomes', defineOp({
    annotations: READ_ONLY,
    notesFor: outcomesWindow.note,
    input: {
      tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated)),
      ...outcomesWindow.input,
    },
    run: async (args) => {
      const tenantId = enforceDelegatedTenant(args.tenantId);
      const days = outcomesWindow.days(args);
      const prefix = pickGlobalOrTenantPath('/api/global/metrics', '/api/metrics', tenantId);
      const requestedAt = Date.now();
      const data = await apiFetch<MetricsSummaryResponse>(`${prefix}/summary${buildQuery({ tenantId, days })}`);
      return toolResultText(shapeOutcomes(data, requestedAt), MAX_RESULT_SIZE_CHARS.fleetAggregate);
    },
  }));

  // find_sessions(by="cve")
  reg.add('find_sessions', 'cve', defineOp({
    annotations: READ_ONLY,
    input: {
      cveId: z.string()
        .regex(/^CVE-\d{4}-\d{4,}$/i, 'Must be a CVE identifier like "CVE-2024-21447" (CVE-YYYY-NNNN+).')
        .optional()
        .describe('Required on the first page: the CVE (e.g. "CVE-2024-21447").'),
      tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated)),
      ...boundedWindowInput(),
      minCvssScore: z.coerce.number().min(0).max(10).optional().describe('Minimum CVSS score filter (e.g. 7.0 for high+critical)'),
      overallRisk: z.enum(['low', 'medium', 'high', 'critical']).optional(),
      fields: z.string().optional().describe(SESSION_FIELDS_DESCRIPTION),
      pageSize: z.coerce.number().int().min(1).max(1000).optional()
        .describe(pageSizeDescription(DEFAULT_FIRST_PAGE_SIZE, 1000, 'Raise it for a full exposure audit.')),
      continuation: ContinuationSchema.optional().describe(CONTINUATION_DESCRIPTION),
    },
    argPolicy: { cveId: 'plain', minCvssScore: 'plain', overallRisk: 'plain', fields: 'plain' },
    run: async (args) => {
      const { cveId, tenantId: rawTenantId, minCvssScore, overallRisk, continuation } = args;
      const { from: startedAfter, to: startedBefore } = windowBounds(args);
      const requested = parseSessionFields(args.fields, [CVE_ROW_KEY]);
      const { fields, leanDefaultApplied } = projectionFor(requested, continuation, LEAN_CVE_FIELDS);
      // The backend nextLink carries the cveId and its filters, so a follow-up page may come without them.
      if (cveId === undefined && !continuation?.startsWith('/api/')) {
        throw new InvalidArgumentsError('cveId is required unless continuation is the nextLink of a previous by="cve" page.');
      }
      const pageSize = pageSizeForCall(args.pageSize, continuation, DEFAULT_FIRST_PAGE_SIZE);
      const tenantId = enforceDelegatedTenantForPage(rawTenantId, continuation);
      const basePath = pickGlobalOrTenantPath('/api/global/search/sessions-by-cve', '/api/search/sessions-by-cve', tenantId);
      const followed = followNextLink(
        basePath,
        // Canonical upper-case form (the schema accepts any case).
        { cveId: cveId?.toUpperCase(), tenantId, minCvssScore, overallRisk, startedAfter, startedBefore, pageSize, fields },
        continuation,
        { pageSize, fields },
      );
      const path = requested === ALL_FIELDS ? withoutProjection(followed) : followed;
      // The backend fills the page past opted-out tenants and the CVSS / risk filters within a budget per
      // call; a page that spends it before the first match comes back empty with a nextLink (`partial`).
      const rowChars = rowCharsOf(path, SESSION_ROW_CHARS.fullCve, { keys: LEAN_CVE_FIELDS, chars: SESSION_ROW_CHARS.leanCve });
      const page = await scanCappedPage<CveSessionListResponse>(
        path, basePath, effectivePageSize(pageSize, continuation), rowChars, MAX_RESULT_SIZE_CHARS.indexSessions);
      const data = trimFullRows(page, path);
      return toolResultText(leanDefaultApplied ? { ...data, ...leanRowsOmission(LEAN_SESSION_FIELDS, LEAN_CVE_NOTE) } : data, MAX_RESULT_SIZE_CHARS.indexSessions);
    },
  }));

  // get_platform(view="blocked_devices") — platform scope only, so a tenant user never sees it
  // in tools/list (no name, no hint).
  if (ga) reg.add('get_platform', 'blocked_devices', defineOp({
    annotations: READ_ONLY,
    input: {
      tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated)),
    },
    run: async (args) => {
      const { tenantId } = args;
      // GA: /api/global/devices/blocked (tenantId is filter); non-GA: /api/devices/blocked
      // (backend will 403 — list is platform-wide and GA-only by policy).
      const basePath = pickGlobalOrTenantPath('/api/global/devices/blocked', '/api/devices/blocked');
      const endpoint = `${basePath}${buildQuery({ tenantId } as Record<string, string | undefined>)}`;
      const data = await apiFetch<BlockedDeviceListResponse>(endpoint);
      return toolResultText(data, MAX_RESULT_SIZE_CHARS.adminStream);
    },
  }));

  // Tool: get_metrics(metric="ime_patterns") — operator-only (GA + Global Reader; GlobalReadOrAdmin endpoint).
  // The pattern-drift loop's read side: which shipped IME log patterns still match on which IME
  // version, the fleet baseline, and the open ImePatternDriftSuspected alerts.
  if (ga) reg.add('get_metrics', 'ime_patterns', defineOp({
    annotations: READ_ONLY,
    input: {
      imeAgentVersion: z.string().optional().describe('ime_patterns: one IME version, its hit rate per pattern.'),
      patternId: z.string().optional().describe('ime_patterns: one pattern, its hit rate per IME version.'),
    },
    argPolicy: { imeAgentVersion: 'plain', patternId: 'plain' },
    run: async (args) => {
      const data = await apiFetch<ImePatternHealthResponse>('/api/metrics/ime-pattern-health');
      return toolResultText(shapeImePatternHealth(data, args), MAX_RESULT_SIZE_CHARS.adminStream);
    },
  }));

  // Tool: get_metrics(metric="ime_versions") — a global (non-tenant) archive available to all tenant members.
  // Hidden for a delegated (MSP) caller: their surface is the tenant-boundable managed-tenant subset,
  // and a platform-wide archive with no tenantId to bound is outside that contract (§2.2). A platform
  // GA/Reader (delegated=false here) and ordinary tenant users still see it.
  if (!delegated) reg.add('get_metrics', 'ime_versions', defineOp({
    annotations: READ_ONLY,
    input: {},
    run: async () => {
      const data = await apiFetch<Array<ImeVersionHistoryEntry | ImeVersionHistoryLeanEntry>>('/api/metrics/ime-versions');
      return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
    },
  }));
}

/** The counts of an outcomes row. */
type OutcomeCount = Exclude<keyof MetricsSummaryTenantItem, 'tenantId' | 'failureRate' | 'windowDays'>;

/** The status counts of an outcomes row that the answer leaves out at 0 (the notes say a missing count is 0). */
const OUTCOME_COUNTS_OMITTED_AT_ZERO: ReadonlyArray<OutcomeCount> =
  ['succeeded', 'inProgress', 'pending', 'stalled', 'awaitingUser', 'incomplete', 'other'];

/** The counts of an outcomes row, summed into its totals. */
const OUTCOME_COUNTS: ReadonlyArray<OutcomeCount> = ['totalSessions', 'failed', ...OUTCOME_COUNTS_OMITTED_AT_ZERO];

/**
 * get_metrics(metric="outcomes") without loss and in the order a question asks for: the tenants with the most
 * failed sessions first (then the most sessions, then the id), each with its rank by failed sessions (tenants with
 * as many share it), the window once instead of on every row, the status counts that are 0 left out, and the sums
 * over all rows. tenantId, totalSessions, failed and failureRate stay on every row.
 */
export function shapeOutcomes(data: MetricsSummaryResponse, requestedAt: number): Record<string, unknown> {
  const rows = [...(data.summary ?? [])].sort((a, b) =>
    b.failed - a.failed || b.totalSessions - a.totalSessions || a.tenantId.localeCompare(b.tenantId));
  const ranks = sharedRanks(rows, (r) => r.failed);
  const totals: Record<string, number> = {};
  for (const count of OUTCOME_COUNTS) totals[count] = rows.reduce((sum, r) => sum + (r[count] ?? 0), 0);
  const terminal = totals.succeeded + totals.failed;
  return {
    success: data.success,
    windowDays: data.windowDays,
    // The backend counts back from its own clock at this request (no cache).
    ...rollingWindow(data.windowDays, requestedAt),
    tenants: rows.length,
    totals: { ...totals, failureRate: terminal > 0 ? Math.round((totals.failed / terminal) * 1000) / 10 : 0 },
    summary: rows.map(({ windowDays: _windowDays, ...row }, i) => {
      const kept: Record<string, unknown> = { rank: ranks[i], ...row };
      for (const count of OUTCOME_COUNTS_OMITTED_AT_ZERO) if (row[count] === 0) delete kept[count];
      return kept;
    }),
  };
}

/** A hit rate to four decimals: 0.7639 says as much as 0.763859649122807. */
const hitRate = (rate: number): number => Math.round(rate * 10_000) / 10_000;

/** One pattern as a row: enabled only when it is false (a retired pattern still in the statistics), rates rounded. */
function patternRow({ enabled, baselineRate, ...pattern }: ImePatternHealthPattern): Record<string, unknown> {
  return {
    ...pattern,
    ...(enabled ? {} : { enabled }),
    ...(baselineRate === undefined ? {} : { baselineRate: hitRate(baselineRate) }),
  };
}

/**
 * The patterns of one IME version, each in one row with its hit rate there beside the baseline's, the largest drop
 * against the baseline first; a pattern without a count or a baseline comes last. sessions stands in a row only when
 * fewer sessions counted this pattern than the version has (a pattern that shipped later).
 */
function versionPatternRows(
  patterns: readonly ImePatternHealthPattern[], cells: readonly ImePatternHealthCell[], versionSessions: number | undefined,
): Record<string, unknown>[] {
  const byPattern = new Map(cells.map((cell) => [cell.patternId, cell]));
  const change = ({ patternId, baselineRate }: ImePatternHealthPattern): number => {
    const cell = byPattern.get(patternId);
    return cell === undefined || baselineRate === undefined ? Infinity : cell.rate - baselineRate;
  };
  return [...patterns].sort((a, b) => {
    const [x, y] = [change(a), change(b)];
    return x === y ? a.patternId.localeCompare(b.patternId) : x - y;
  }).map((pattern) => {
    const cell = byPattern.get(pattern.patternId);
    if (cell === undefined) return patternRow(pattern);
    const { version: _version, patternId: _patternId, sessions, rate, ...counts } = cell;
    return { ...patternRow(pattern), rate: hitRate(rate), ...counts, ...(sessions === versionSessions ? {} : { sessions }) };
  });
}

/**
 * get_metrics(metric="ime_patterns") with the hit-rate matrix (one cell per IME version and pattern,
 * 1,344 cells and 179k characters measured) only for one version or one pattern. The open drift alerts
 * always come. Without a filter every version and pattern comes; a filter keeps of its own axis only the
 * entry it names (the cells' other axis stays whole, since each cell needs its row) and says how many
 * entries it left out and which call lists them all. A filter that matches no cell keeps both axes
 * whole, so the right version or patternId can be taken from them.
 */
export function shapeImePatternHealth(
  data: ImePatternHealthResponse,
  filter: { imeAgentVersion?: string; patternId?: string },
): Record<string, unknown> {
  const { imeAgentVersion, patternId } = filter;
  const { cells: allCells = [], versions: allVersions = [], patterns: allPatterns = [], alerts = [], ...head } = data;
  const rest = { ...head, alerts: alerts.map((alert) => ({ ...alert, baselineRate: hitRate(alert.baselineRate) })) };
  if (imeAgentVersion === undefined && patternId === undefined) {
    return {
      ...rest,
      versions: allVersions,
      patterns: allPatterns.map(patternRow),
      cellsNote: `${allCells.length} cells (hit rate per IME version and pattern) omitted: pass imeAgentVersion or patternId.`,
    };
  }
  const cells = allCells.filter((cell) =>
    (imeAgentVersion === undefined || cell.version === imeAgentVersion) && (patternId === undefined || cell.patternId === patternId));
  if (cells.length === 0) {
    return {
      ...rest, versions: allVersions, patterns: allPatterns.map(patternRow), cells,
      cellsNote: 'No cell matches: take the version from versions[] and the patternId from patterns[].',
    };
  }
  const versions = imeAgentVersion === undefined ? allVersions : allVersions.filter((v) => v.version === imeAgentVersion);
  const patterns = patternId === undefined ? allPatterns : allPatterns.filter((p) => p.patternId === patternId);
  // The statistics keep a retired pattern that the catalog count above no longer has.
  const others = allPatterns.filter((p) => !patterns.includes(p));
  const retired = others.filter((p) => !p.enabled).length;
  const left = [
    ...(versions.length < allVersions.length ? [`${allVersions.length - versions.length} other versions`] : []),
    ...(others.length > 0 ? [`${others.length} other patterns${retired > 0 ? ` (${retired} retired)` : ''}`] : []),
  ];
  return {
    ...rest,
    versions,
    ...(imeAgentVersion === undefined
      ? {
          patterns: patterns.map(patternRow),
          cells: cells.map(({ patternId: _patternId, rate, ...cell }) => ({ ...cell, rate: hitRate(rate) })),
        }
      : { patterns: versionPatternRows(patterns, cells, versions[0]?.sessions) }),
    ...(left.length > 0 ? { axesNote: `${left.join(' and ')} omitted: the call without the filter lists them all.` } : {}),
  };
}

/** Payload keys that carry an error code, in the order a reader wants them explained. */
const ERROR_CODE_KEYS: ReadonlyArray<[code: string, info: string]> = [
  ['errorCode', 'errorCodeInfo'],
  ['hresult', 'hresultInfo'],
  ['exitCode', 'exitCodeInfo'],
  ['hresultFromWin32', 'hresultFromWin32Info'],
];

/**
 * `source` the agent stamps on gather-rule output. Those payload keys are author-chosen and the
 * codes come from third-party logs/commands (HP Image Assistant, Dell Command Update, custom
 * scripts) with their own numbering, so neither the backend enricher nor the local catalog
 * fallback may explain them unless the rule opted in via `enrichErrorCodes` (the agent then
 * stamps `enrichErrorCodes: true` into the data). The raw code always travels.
 */
const GATHER_RULE_SOURCE = 'GatherRuleExecutor';
const ENRICH_OPT_IN_KEY = 'enrichErrorCodes';

function isOptedOutGatherEvent(data: Record<string, unknown>, source: string | null | undefined): boolean {
  if (typeof source !== 'string' || source.toLowerCase() !== GATHER_RULE_SOURCE.toLowerCase()) return false;
  const marker = data[ENRICH_OPT_IN_KEY];
  return !(marker === true || (typeof marker === 'string' && marker.toLowerCase() === 'true'));
}

/**
 * `errorCode` + `errorText` for a key event, only when the payload carries a code. The text
 * comes from the backend-enriched `*Info` sibling (symbol + catalog meaning); an older
 * response without the sibling falls back to the server's own catalog. A code the catalog
 * does not know is still surfaced as errorCode, without errorText. Gather-rule events
 * (`source === GatherRuleExecutor`) get catalog text only when their rule opted in.
 */
export function keyEventErrorCode(
  data: Record<string, unknown> | undefined,
  source?: string | null,
): { errorCode?: string; errorText?: string } {
  if (!data) return {};
  const suppressCatalogText = isOptedOutGatherEvent(data, source);
  for (const [codeKey, infoKey] of ERROR_CODE_KEYS) {
    const raw = data[codeKey];
    if (raw === undefined || raw === null || raw === '' || raw === 0 || raw === '0') continue;
    const errorCode = String(raw);
    if (suppressCatalogText) return { errorCode };
    const info = data[infoKey] as { description?: unknown; symbol?: unknown } | undefined;
    let symbol: string | undefined;
    let description: string | undefined;
    if (info && typeof info === 'object' && typeof info.description === 'string') {
      description = info.description;
      symbol = typeof info.symbol === 'string' ? info.symbol : undefined;
    } else {
      try {
        const hit = lookupErrorCode(errorCode);
        if (hit.found && 'description' in hit) { description = hit.description; symbol = hit.symbol; }
      } catch {
        // Catalog unavailable: the raw code still travels.
      }
    }
    if (!symbol && codeKey === 'hresult' && typeof data.hresultSymbol === 'string' && data.hresultSymbol !== 'WU_E_UNKNOWN') {
      symbol = data.hresultSymbol;
    }
    const errorText = [symbol, description].filter(Boolean).join(' — ');
    return errorText ? { errorCode, errorText } : { errorCode };
  }
  return {};
}
