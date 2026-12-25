import type { ToolAnnotations } from '@modelcontextprotocol/server';
import { z } from 'zod';
import { PRETTY_JSON } from '../config.js';
import { buildQuery, effectivePageSize, extractItems, followNextLink, getCurrentOperation, isPrettyJsonRequested, nextLinkParam, scanWithTimeoutFallback, withQueryOverrides, type OperationCall, type ScanMarks } from '../client.js';
import { COVERAGE_EVENT_FIELDS } from '../session-coverage.js';
import { APP_SUMMARY_EVENT_FIELDS } from '../session-app-installs.js';

/**
 * Projection sent by query_events(mode="timeline") when the caller omits `fields`: everything an event
 * carries EXCEPT the `data` payload (a single app_install_failed event can be tens of KB).
 * Callers that need the payload list `data` (whole) or `data.<key>` entries (a slice).
 */
export const LEAN_EVENT_FIELDS = 'eventType,severity,source,phase,phaseName,timestamp,message,sequence';

/**
 * Raw-events counterpart (query_events(mode="raw")): every stored column except DataJson. The raw
 * projection is a keep-list over literal column names, so "all but one" has to be spelled out;
 * a column added to the Events row later must be added here to appear by default.
 */
export const LEAN_RAW_EVENT_FIELDS =
  'PartitionKey,RowKey,Timestamp,OccurredUtc,EventId,SessionId,TenantId,EventType,Severity,Source,Phase,Message,Sequence,' +
  'ReceivedAt,SentAt,OriginalTimestamp,TimestampClamped,CausedByTransitionStepIndex,CausedBySignalOrdinal';

/**
 * In-band marker merged into a lean-default first page: a caller reading the RESULT (not the
 * schema) learns what was left out and the exact argument that brings it back. The model
 * must never have to guess whether a payload exists — omission is announced, not silent.
 *
 * The lean default applies to UNFILTERED reads only (a timeline skim). Usage telemetry
 * (30 days, 2026-09-02) shows callers project explicitly in >90 % of calls and, when they
 * filter by eventType, keep the payload about half the time — so a filtered read stays
 * complete and this marker never appears on it.
 */
export const LEAN_EVENT_OMISSION = {
  omittedFields: ['data'],
  omittedNote:
    'The per-event payload ("data", up to tens of KB per event) is omitted on an unfiltered timeline read. ' +
    `Re-run with fields="${LEAN_EVENT_FIELDS},data" for the whole payload, or add "data.<key>" entries ` +
    '(e.g. "data.errorCode") for just those keys; a read filtered by eventType/severity/source includes ' +
    'the payload by default, and a nextLink keeps whatever projection you chose.',
} as const;

/** Raw-events counterpart of LEAN_EVENT_OMISSION. */
export const LEAN_RAW_EVENT_OMISSION = {
  omittedFields: ['DataJson'],
  omittedNote:
    'DataJson (the raw per-event payload string) is omitted on an unfiltered read. ' +
    `Re-run with fields="${LEAN_RAW_EVENT_FIELDS},DataJson" to include it; a read filtered by ` +
    'eventType/severity/source includes it by default, and a nextLink keeps whatever projection you chose.',
} as const;

const EVENT_LOG_TIME_NOTE =
  'data.entry_N of an event-log read (data.log_name) begin with the device\'s local time, its UTC offset not ' +
  'recorded; the event times are UTC.';

/** An event-log entry key: the agent's event-log collector writes the only entry_N keys. */
const EVENT_LOG_ENTRY_KEY = /^entry_\d+$/;

/**
 * An event that carries event-log entries, parsed (`data`, also when a projection names single entries) or in the raw
 * DataJson string.
 */
function isEventLogRead(item: unknown): boolean {
  if (!item || typeof item !== 'object') return false;
  const row = item as Record<string, unknown>;
  const data = row.data;
  if (data && typeof data === 'object' && Object.keys(data).some((key) => EVENT_LOG_ENTRY_KEY.test(key))) return true;
  return typeof row.DataJson === 'string' && /"entry_\d+"\s*:/.test(row.DataJson);
}

/**
 * The agent writes each event-log entry with the Windows record's local time and no offset, while every event time
 * is UTC: a page that holds such a read says so where the entries are read.
 */
export function withEventLogTimeNote<T extends object>(page: T): T & { eventLogTimeNote?: string } {
  const items = extractItems(page as Record<string, unknown>);
  return items?.some(isEventLogRead) ? { ...page, eventLogTimeNote: EVENT_LOG_TIME_NOTE } : page;
}

/**
 * The default projection of an event read follows intent (30-day usage telemetry, 2026-09-02):
 * an UNFILTERED first page is a timeline skim and leaves the payload out (the lean fields); a
 * read filtered by eventType/severity/source targets specific events and stays complete; an
 * explicit `fields` wins either way; a follow-up call keeps whatever projection the nextLink
 * carries (same rule as pageSize). `leanDefaultApplied` tells the caller to announce the omission.
 */
export function leanFieldSelection(
  explicitFields: string | undefined,
  continuation: string | undefined,
  targeted: boolean,
  leanFields: string,
): { fields: string | undefined; leanDefaultApplied: boolean } {
  const leanDefaultApplied = explicitFields === undefined && !continuation && !targeted;
  return { fields: explicitFields ?? (leanDefaultApplied ? leanFields : undefined), leanDefaultApplied };
}

/** Why a tenant's data is for its own support case only; both support-only notices carry it. */
export const OPT_OUT_REASON = 'withdrew the instruction for detection-improvement analysis (DPA purpose 4)';

/**
 * Detection-improvement opt-out (DPA purpose 4): the backend marks a session whose tenant withdrew the
 * instruction (platform roles only). Spread first into a session tool's result so the notice leads it.
 */
export function supportOnlyNotice(resp: { tenantDetectionImprovementOptOut?: boolean } | null | undefined): { notice?: string } {
  return resp?.tenantDetectionImprovementOptOut
    ? {
        notice:
          `Support only: this tenant ${OPT_OUT_REASON}. ` +
          "Use this session only for that tenant's own support case, never to develop rules, IME log patterns or the decision engine.",
      }
    : {};
}

/**
 * Platform scope finds a session by its id alone, so the backend answers it whatever tenantId says. A tenantId that
 * is not the session's is named; otherwise the caller takes the session for one of that tenant.
 */
export function otherTenantNote(asked: string | undefined, owner: unknown): { tenantNote?: string } {
  return asked && typeof owner === 'string' && owner !== '' && owner.toLowerCase() !== asked.toLowerCase()
    ? { tenantNote: `This session belongs to tenant ${owner}, not to the tenantId of this call (${asked}).` }
    : {};
}

/** The line under a result whose read named an opted-out tenant. */
export const SUPPORT_ONLY_READ =
  `Support only: the tenant this read names ${OPT_OUT_REASON}. ` +
  "Use its data only for that tenant's own support case, never to develop rules, IME log patterns or the decision engine.";

/**
 * What get_session(view="summary") reads per event, and nothing more: the triage fields plus the
 * handful of payload keys its two guards inspect (isBenignHealthDetectionReport,
 * isHistoricImeReplay) and the error-code keys with their backend-enriched `*Info`
 * siblings (errorCode/errorText on the key events), requested as `data.<key>` slices so the
 * backend never ships the full payload for a summary that drops it anyway.
 */
export const SUMMARY_EVENT_FIELDS =
  'eventType,severity,source,phase,timestamp,message,sequence,' +
  'data.scriptType,data.script_type,data.scriptPart,data.script_part,data.result,' +
  // Platform-run corrections from IME's saved result (foreignSuccessRunIds below).
  'data.runId,data.outcome,' +
  // What a start and its outcome share, and a detection with nothing to fix (session-key-events.ts).
  'data.appId,data.complianceResult,' +
  'data.rejectedSourceTimestamp,data.rejected_source_timestamp,' +
  'data.errorCode,data.exitCode,data.hresult,data.hresultFromWin32,data.hresultSymbol,' +
  'data.errorCodeInfo,data.exitCodeInfo,data.hresultInfo,data.hresultFromWin32Info,' +
  // Observation-coverage slices (session-coverage.ts): the health/lifecycle payload keys the
  // `coverage` block folds — still per-key, never the whole payload.
  COVERAGE_EVENT_FIELDS + ',' +
  // The app counts of stats.appInstalls (session-app-installs.ts).
  APP_SUMMARY_EVENT_FIELDS;

/**
 * Zod validator for session IDs. Sessions are UUIDs and the value is
 * interpolated unencoded into backend URL paths (`/api/sessions/{id}/...`).
 * WHATWG-URL normalization collapses `..` segments before fetch sends the
 * request, so an unvalidated value like `../admin/foo` would silently route
 * to a different endpoint. The strict GUID pattern blocks both that path-
 * traversal vector and accidental garbage inputs.
 */
const GUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export const SessionIdSchema = z
  .string()
  .regex(GUID_PATTERN, 'sessionId must be a UUID (e.g. "e259c121-1234-4abc-9def-0123456789ab")');

/**
 * Read-side guard for the historical / in-flight `script_failed` rows that the agent
 * mis-stamped `Severity=Error`. A health-script DETECTION / post-detection event is a
 * *compliance report*, not a crash: its authoritative outcome is the compliance verdict,
 * and detection PowerShell routinely leaks benign probe errors to stderr while still
 * reporting compliant. The agent historically routed those to `script_failed` / Error,
 * which inflated `errorCount` and ranked them #1 in `query_events(mode="search")` on green sessions.
 *
 * Returns true when an event is one of those benign detection/post-detection reports and
 * should therefore NOT be treated as an error for ranking or counting. Mirrors the agent's
 * post-fix routing (detection/post-detection are non-failures unless IME reported
 * `result === "Failed"`). The agent emit was corrected at the source; this guard de-pollutes
 * the rows already stored before that build rolls out per-enrollment — without mutating them.
 */
export function isBenignHealthDetectionReport(
  eventType: string | undefined,
  data: Record<string, unknown> | undefined,
): boolean {
  if (eventType !== 'script_failed' || !data) return false;
  const scriptType = String(data.scriptType ?? data.script_type ?? '').toLowerCase();
  if (scriptType !== 'remediation') return false;
  const scriptPart = String(data.scriptPart ?? data.script_part ?? '').toLowerCase();
  if (scriptPart !== 'detection' && scriptPart !== 'post-detection') return false;
  // Explicit IME failure verdict is authoritative — keep it as an error.
  if (String(data.result ?? '').toLowerCase() === 'failed') return false;
  return true;
}

/**
 * Run ids of platform runs whose `script_failed` came from another script's end block while IME
 * itself reported Success: `script_output_reconciliation` with outcome "foreign" and result Success
 * (D-316 — the agent had attributed a foreign executor's exit code and output; IME's saved result
 * proved it). The stored `script_failed` stays as written; read sides treat it like the benign
 * detection reports above: no error count, info-level rank, no exit-code catalog text.
 */
export function foreignSuccessRunIds(
  events: ReadonlyArray<{ eventType?: string | null; data?: Record<string, unknown> }>,
): Set<string> {
  const runs = new Set<string>();
  for (const e of events) {
    if (e.eventType !== 'script_output_reconciliation' || !e.data) continue;
    if (String(e.data.outcome ?? '') !== 'foreign') continue;
    if (String(e.data.result ?? '').toLowerCase() !== 'success') continue;
    const runId = e.data.runId;
    if (typeof runId === 'string' && runId.length > 0) runs.add(runId);
  }
  return runs;
}

/** True for a `script_failed` whose run `foreignSuccessRunIds` names. */
export function isCorrectedForeignFailure(
  eventType: string | undefined,
  data: Record<string, unknown> | undefined,
  foreignRuns: ReadonlySet<string>,
): boolean {
  if (eventType !== 'script_failed' || !data || foreignRuns.size === 0) return false;
  const runId = data.runId;
  return typeof runId === 'string' && foreignRuns.has(runId);
}

/**
 * Builds the role-aware description for a tenant-boundable tool's `tenantId` argument. MCP clients weigh
 * the per-arg schema heavily, so a delegated (MSP) caller — for whom omitting tenantId is REJECTED, not
 * defaulted — must see "required, name a managed tenant" here, not the optional/home-tenant wording that
 * applies to GA (optional cross-tenant filter) or a plain tenant user (defaults to own tenant). Pass the
 * existing GA / tenant-user texts; the delegated text is shared so the contract reads identically
 * everywhere.
 */
export function tenantIdDescription(
  ga: boolean,
  delegated: boolean,
  gaText = 'Scope to one tenant; omit for cross-tenant.',
  tenantText = 'Optional; defaults to your tenant.',
): string {
  if (delegated) {
    // Says nothing about pagination: every follow-up page carries the tenantId inside its nextLink
    // (enforceDelegatedTenantForPage checks it there). Short on purpose: the instructions carry the
    // managed-tenant list, get_tenants(view="list") and get_metrics(metric="fleet").
    return 'REQUIRED: one of your managed tenants (or your own home tenant if you are a member); there is no default.';
  }
  return ga ? gaText : tenantText;
}

/**
 * Zod validator for every tenantId argument. In a backend URL path (`/api/config/{tenantId}/...`) the
 * same path-traversal rationale as SessionIdSchema applies. As a query filter the backend compares it
 * with a partition key: a domain or an upper-case id matches no row there, and the empty answer reads as
 * "nothing found". Hence the refusal and the lower case, the form every stored tenant id has.
 */
export const TenantGuidSchema = z
  .string()
  .regex(GUID_PATTERN, 'tenantId must be a GUID (e.g. "e259c121-1234-4abc-9def-0123456789ab"), not a name or a domain')
  .toLowerCase();

/**
 * Zod validator for an account's Entra object id interpolated into a backend URL path
 * (`/api/metrics/mcp-usage/user/{userId}`) — same path-traversal rationale as SessionIdSchema. It also
 * turns a UPN passed by mistake into an error instead of an empty answer that reads as "no usage".
 */
export const ObjectIdSchema = z
  .string()
  .regex(GUID_PATTERN, 'userId must be an Entra object id (a GUID such as "e259c121-1234-4abc-9def-0123456789ab"), not a UPN');

/**
 * Thrown by an operation for arguments its zod shape cannot express (two arguments that exclude
 * each other, a value that depends on another argument). The operation tool answers it like a
 * schema refusal (-32602), and withToolTelemetry writes no tool_call line for it: the transport
 * sniffer logs it as tool_call_rejected, a confused model rather than a failed call.
 */
export class InvalidArgumentsError extends Error {}

/**
 * A fields= list checked against the keys an operation can return: case-insensitive, given back in
 * canonical spelling and order. An unknown key is refused instead of missing silently from every row.
 * `alternative` ends the sentence that lists the keys.
 */
export function parseFieldKeys(raw: string, known: readonly string[], alternative = ''): string[] {
  const items = raw.split(',').map((item) => item.trim()).filter((item) => item.length > 0);
  const wanted = new Set(items.map((item) => item.toLowerCase()));
  const unknown = items.filter((item) => !known.some((key) => key.toLowerCase() === item.toLowerCase()));
  if (items.length === 0 || unknown.length > 0) {
    throw new InvalidArgumentsError(
      `fields: ${items.length === 0 ? 'no key given' : `unknown key ${unknown.map((key) => `"${key}"`).join(', ')}`}. ` +
      `Keys: ${known.join(', ')}${alternative}.`);
  }
  return known.filter((key) => wanted.has(key.toLowerCase()));
}

/** Read-only query tool — no side effects, idempotent, closed-world (our backend only). */
export const READ_ONLY: ToolAnnotations = {
  readOnlyHint: true,
  destructiveHint: false,
  idempotentHint: true,
  openWorldHint: false,
};

/**
 * Config-mutating tool — writes tenant configuration via the backend's
 * transactional endpoints (PATCH fields / POST revert). destructiveHint is
 * true because the write overwrites prior values (clients may ask the user
 * to confirm); NOT idempotent — repeating a revert after further changes
 * restores a different state. Every write is preceded by a fail-closed
 * snapshot server-side, so the operation is always revertible.
 */
export const MUTATING: ToolAnnotations = {
  readOnlyHint: false,
  destructiveHint: true,
  idempotentHint: false,
  openWorldHint: false,
};

/** KQL / raw log query — read-only but open-world (arbitrary KQL against App Insights). */
export const READ_ONLY_OPEN: ToolAnnotations = {
  readOnlyHint: true,
  destructiveHint: false,
  idempotentHint: true,
  openWorldHint: true,
};

/**
 * Calibrated maximum response size (in characters) per tool. Communicated to
 * the MCP client via the per-response <c>_meta.anthropic/maxResultSizeChars</c>
 * annotation; the Anthropic client respects it and does not truncate below the
 * declared cap.
 *
 * Without this annotation, the client falls back to its default cap (~25–30k
 * chars) and silently truncates large responses mid-page — the LLM then
 * follows nextLink without realizing it lost rows in the middle of the prior
 * page. Sizing rule: each tool's cap must comfortably hold a full
 * default-pageSize response of typical record density, plus headroom for the
 * occasional fat row.
 */
export const MAX_RESULT_SIZE_CHARS = {
  /** ~200 SessionSummaries (~1.5KB each) + headroom for wide DeviceProperties. */
  sessions: 300_000,
  /** ~200 EnrollmentEvents — moderate density, few wide payloads. */
  events: 250_000,
  /** Audit / ops / report streams — compact rows. */
  adminStream: 150_000,
  /** Cross-session session lookups via index (event/CVE) — SessionSummary density. */
  indexSessions: 200_000,
  /** Generic raw table — TableEntity columns are unbounded; paranoid headroom. */
  rawTable: 500_000,
  /** Cross-tenant aggregates with one row per tenant or per location: they grow with the fleet. */
  fleetAggregate: 150_000,
  /** Compact metadata responses (single objects, summaries, lists < 50 items). */
  small: 50_000,
} as const;

/**
 * Serializes a tool result or resource body. Compact by default: the text lands verbatim in
 * a language model's context, which — unlike the gzipped wire — pays for every indentation
 * character (measured with an OpenAI-family tokenizer: +14–46 % tokens, 2–2.7 tokens per line).
 * Indented output is available per client via the `X-MCP-Pretty: 1` request header (humans
 * reading results in an interactive client) or globally via MCP_PRETTY_JSON=true.
 */
export function stringifyResult(data: unknown): string {
  return PRETTY_JSON || isPrettyJsonRequested() ? JSON.stringify(data, null, 2) : JSON.stringify(data);
}

/**
 * `_meta` key of an overflow answer (see toolResultText). The telemetry reads it to log the
 * page at the size it WOULD have had, so the size distribution keeps naming the offending calls.
 */
export const OVERFLOW_META_KEY = 'autopilotmonitor.com/overflow';

/** Share of the cap an overflow advice aims at, so the re-sent page lands under it with headroom. */
const OVERFLOW_TARGET_RATIO = 0.9;

/** Fewest rows a page needs before its per-row size is worth projecting into a pageSize advice. */
const OVERFLOW_MIN_ROWS_FOR_ADVICE = 2;

export interface ToolResult {
  // Index signature: the SDK's CallToolResult is indexable, and an interface without one is not
  // assignable to it (an inline object type would be, implicitly).
  [x: string]: unknown;
  isError?: true;
  content: Array<{ type: 'text'; text: string }>;
  _meta: Record<string, unknown>;
}

/**
 * Wraps a tool response payload with the Anthropic <c>maxResultSizeChars</c>
 * annotation and a single text content block. Use in preference to bare
 * <c>{ content: [...] }</c> so the cap travels with every call without
 * client-side configuration.
 *
 * The cap is ENFORCED here, not merely advertised: the hint only tells an Anthropic host how
 * much to accept — other hosts cut the JSON somewhere in the middle, and even that host has a
 * ceiling. Either way the model would read a page with rows missing and no way to tell which
 * (the nextLink at the end is usually the first casualty). So a page above the cap is not sent
 * at all: the answer is an error carrying what the page held and, when the payload is a list,
 * the exact pageSize that fits — computed from THIS page's measured bytes per row, not guessed.
 * Nothing is lost because backend pages are re-requestable: the same continuation with the
 * smaller pageSize returns the first rows plus a nextLink to the rest. The oversized page's
 * own nextLink is deliberately withheld — following it would skip the rows that were dropped.
 */
export function toolResultText(data: unknown, maxResultSizeChars: number): ToolResult {
  const text = stringifyResult(withoutSuccessFlag(data));
  if (text.length <= maxResultSizeChars) {
    return {
      content: [{ type: 'text' as const, text }],
      _meta: { 'anthropic/maxResultSizeChars': maxResultSizeChars },
    };
  }
  return overflowResult(data, text.length, maxResultSizeChars);
}

/**
 * The backend puts `success: true` on about half of its answers. On a read it says nothing, since a failure is an
 * error result, and beside a session it reads like the enrollment's outcome: a reading operation leaves it out. A
 * write keeps it, there it is the confirmation.
 */
function withoutSuccessFlag(data: unknown): unknown {
  if (getCurrentOperation()?.readOnly !== true) return data;
  if (typeof data !== 'object' || data === null || (data as { success?: unknown }).success !== true) return data;
  const { success: _success, ...rest } = data as Record<string, unknown>;
  return rest;
}

/** The top-level list a page carries (its largest array-valued property), if any. */
function largestTopLevelList(data: unknown): { field: string; rows: number } | undefined {
  if (typeof data !== 'object' || data === null || Array.isArray(data)) return undefined;
  let best: { field: string; rows: number } | undefined;
  for (const [field, value] of Object.entries(data as Record<string, unknown>)) {
    if (Array.isArray(value) && (best === undefined || value.length > best.rows)) best = { field, rows: value.length };
  }
  return best;
}

function overflowResult(data: unknown, responseChars: number, maxResultSizeChars: number): ToolResult {
  const list = largestTopLevelList(data);
  const rowAdvice = list !== undefined && list.rows >= OVERFLOW_MIN_ROWS_FOR_ADVICE;
  // Inside an operation tool the advice names only what the running operation takes; a page
  // count is no help to an operation without pageSize, so it gets the arguments that narrow it.
  const operation = getCurrentOperation();
  const paged = operation === undefined || operation.declared.has('pageSize');
  const rowsThatFit = rowAdvice && paged ? rowsThatFitCap(responseChars / list.rows, maxResultSizeChars) : undefined;
  const held = rowAdvice
    ? `This page held ${list.rows} rows in "${list.field}" at about ${Math.round(responseChars / list.rows)} characters each; `
    : '';
  let advice: string;
  if (operation === undefined) {
    advice = rowAdvice
      ? `${held}${rowsThatFit} rows fit the cap. If this tool takes pageSize, re-send the SAME call (same filters, same ` +
        `continuation if any) with pageSize=${rowsThatFit} and follow its nextLink for the rest — nothing is skipped. ` +
        'Otherwise narrow the query: tighter filters, a fields= projection without the payload column, a smaller date window.'
      : 'Narrow the query: tighter filters, a fields= projection without the payload column, a smaller date window, ' +
        'or a smaller pageSize if this tool takes one.';
  } else if (rowsThatFit !== undefined) {
    advice =
      `${held}${rowsThatFit} rows fit the cap. Re-send the SAME call (same filters, same continuation if any) with ` +
      `pageSize=${rowsThatFit} and follow its nextLink for the rest — nothing is skipped.`;
  } else {
    const hint = narrowingHint(operation);
    if (paged) {
      advice = hint ? `Narrow the query (${hint}) or send a smaller pageSize.` : 'Send a smaller pageSize.';
    } else {
      // Nothing to narrow means the result outgrew the cap on its own: only the operator can change that.
      advice = `${held}${held ? 'this' : 'This'} operation has no pageSize: ` +
        (hint ? `narrow it with ${hint}.` : 'no argument narrows it either, so report the overflow to the operator.');
    }
  }
  const body = {
    overflow: true,
    error:
      `Result too large: ${responseChars} characters exceed this tool's ${maxResultSizeChars}-character response cap. ` +
      'The page was NOT sent — a cut page would have lost rows without telling you which.',
    responseChars,
    maxResultSizeChars,
    ...(rowAdvice ? { rowsField: list.field, rowsFetched: list.rows, ...(rowsThatFit !== undefined ? { rowsThatFit } : {}) } : {}),
    advice,
  };
  return {
    isError: true,
    content: [{ type: 'text' as const, text: stringifyResult(body) }],
    _meta: {
      'anthropic/maxResultSizeChars': maxResultSizeChars,
      [OVERFLOW_META_KEY]: { responseChars },
    },
  };
}

/** Rows of about `rowChars` characters that fit under the cap with the overflow advice's headroom. */
function rowsThatFitCap(rowChars: number, maxResultSizeChars: number): number {
  return Math.max(1, Math.floor((maxResultSizeChars * OVERFLOW_TARGET_RATIO) / rowChars));
}

/** The marker of a page whose pageSize the tool lowered before the call (capPageSize). */
export interface PageSizeCapMark {
  cappedPageSize: number;
  capNote: string;
}

/**
 * The request path with its pageSize lowered to what fits the response cap at about `rowChars`
 * characters a row, and the marker for a page that continues; the path unchanged when its pageSize
 * fits or no estimate applies (`rowChars` undefined: rows of a projection the caller chose). The
 * backend echoes the pageSize into its nextLink, so the following pages keep the lowered size. The
 * overflow refusal stays the guard for a page whose rows are larger than the estimate.
 * `takesFields`: the operation has a fields= argument, so the note may point at a projection.
 */
export function capPageSize(
  path: string,
  rowChars: number | undefined,
  maxResultSizeChars: number,
  takesFields = true,
): { path: string; pageSize?: number; mark?: PageSizeCapMark } {
  const requested = Number(nextLinkParam(path, 'pageSize'));
  if (rowChars === undefined || !Number.isInteger(requested)) return { path };
  const fits = rowsThatFitCap(rowChars, maxResultSizeChars);
  if (requested <= fits) return { path };
  return {
    path: withQueryOverrides(path, { pageSize: fits }),
    pageSize: fits,
    mark: {
      cappedPageSize: fits,
      capNote:
        `pageSize ${requested} was lowered to ${fits}: about that many of these rows fit the response cap. The ` +
        `nextLink continues at ${fits}` +
        (takesFields ? '; a fields= projection with fewer keys takes larger pages.' : '.'),
    },
  };
}

/**
 * scanWithTimeoutFallback for a list whose rows have a size estimate: the pageSize lowered to what
 * fits the response cap first (capPageSize). Only a page with a nextLink carries the marker: a page
 * that ends the list held no row back, and its note would name a nextLink the page does not have.
 */
export async function scanCappedPage<T extends object = Record<string, unknown>>(
  path: string,
  basePath: string,
  pageSize: number,
  rowChars: number | undefined,
  maxResultSizeChars: number,
  takesFields = true,
): Promise<T & ScanMarks & Partial<PageSizeCapMark>> {
  const capped = capPageSize(path, rowChars, maxResultSizeChars, takesFields);
  const page = await scanWithTimeoutFallback<T>(capped.path, basePath, capped.pageSize ?? pageSize);
  return (page as { nextLink?: unknown }).nextLink ? { ...page, ...capped.mark } : page;
}

// ---------------------------------------------------------------------------
// Shared argument descriptions. The catalog is always-on model context (D-269): mechanics that
// every paginated tool shares are said once here (and once in the server instructions), so a
// tool's own text carries only what is specific to it.
// ---------------------------------------------------------------------------

/** pageSize: the follow-up-call rule lives in the instructions; only the bounds are per tool. */
export function pageSizeDescription(defaultSize: number, max = 1000, note?: string): string {
  return `Rows per page (1-${max}; default ${defaultSize} on the first page).${note ? ` ${note}` : ''}`;
}

/** continuation: the nextLink is preferred because it echoes the backend-resolved filters. */
export const CONTINUATION_DESCRIPTION =
  'The whole nextLink string from the previous response (preferred — it carries the resolved filters) or its opaque continuation value.';

/**
 * continuation: a server-emitted nextLink or its opaque token; real ones stay under 1 KB. The bound
 * matters: a pageSize/fields override re-sets params on the caller's link (withQueryOverrides), and
 * URLSearchParams.set drops duplicate keys one at a time — quadratic in a forged link's duplicates.
 */
export const ContinuationSchema = z.string().max(4096);

/** The longest name, id, version or prefix an argument takes; real ones stay far below. */
const MAX_NAME_CHARS = 256;

/** The longest fields= list: the widest projection takes well under half of it. */
export const MAX_FIELDS_CHARS = 4096;

/** The longest note or reason, the backend's SessionAnnotation.MaxNoteLength. */
export const MAX_NOTE_CHARS = 4096;

/**
 * A text argument with an upper length. Every argument needs a bound (arg-policy.test.ts): what a caller sends goes
 * into log lines, error texts and backend URLs, and an oversized value has to be refused before any of them sees it.
 * The bound is a refinement, which leaves it out of the wire schema: the catalog is always-on context for the model,
 * and no real value comes near it.
 */
export function boundedText(max = MAX_NAME_CHARS) {
  return z.string().refine((s) => s.length <= max, { message: `Must be at most ${max} characters.` });
}

/** A list argument with an upper number of entries, bounded like boundedText. */
export function boundedList<T extends z.ZodType>(item: T, max: number) {
  return z.array(item).refine((list) => list.length <= max, { message: `Must have at most ${max} entries.` });
}

/** Characters of a value as JSON; Infinity for one nested too deep to serialize, for a log line as for the backend. */
function jsonChars(value: unknown): number {
  try {
    return JSON.stringify(value).length;
  } catch {
    return Infinity;
  }
}

/** A JSON object argument with an upper size, bounded like boundedText. */
export function boundedObject(max: number) {
  return z.record(z.string(), z.unknown())
    .refine((value) => jsonChars(value) <= max, { message: `Must be at most ${max} characters as JSON, without excessive nesting.` });
}

// ---------------------------------------------------------------------------
// Lists the backend answers whole: the tool slices them and pages by offset.
// ---------------------------------------------------------------------------

/** The tool's own position parameter in the nextLink of a sliced list; it never reaches the backend. */
const OFFSET_PARAM = 'offset';

/** One page of a list the backend answers whole (no server cursor) and the tool slices. */
export interface OffsetPage {
  /** The backend request: path and filters, without the tool's offset and pageSize. */
  path: string;
  offset: number;
  pageSize: number;
}

/**
 * The page a call asks for: page 1 from the arguments, a follow-up from its nextLink alone. That
 * nextLink is the backend path with the first page's filters plus the tool's `offset` and
 * `pageSize`, so every guard of a server nextLink applies to it unchanged: the path check of
 * followNextLink, the pageSize carry-over, the delegated tenant check and the `link` log class,
 * which shows parameter names only (a city or location key never reaches the log).
 */
export function offsetPageRequest(
  basePath: string,
  filters: Record<string, string | number | boolean | undefined | null>,
  continuation: string | undefined,
  pageSize: number | undefined,
  firstPageSize: number,
): OffsetPage {
  if (!continuation) return { path: `${basePath}${buildQuery(filters)}`, offset: 0, pageSize: pageSize ?? firstPageSize };
  const link = continuation.startsWith('/api/') ? followNextLink(basePath, {}, continuation) : undefined;
  const offset = Number(nextLinkParam(link, OFFSET_PARAM));
  if (link === undefined || !Number.isInteger(offset) || offset < 0) {
    throw new InvalidArgumentsError(
      'continuation is not the nextLink of a previous page of this list: pass that nextLink whole, or omit continuation to start from the first page.');
  }
  const query = new URLSearchParams(link.slice(link.indexOf('?') + 1));
  query.delete(OFFSET_PARAM);
  query.delete('pageSize');
  const backendQuery = query.toString();
  return {
    path: backendQuery ? `${basePath}?${backendQuery}` : basePath,
    offset,
    pageSize: pageSize ?? effectivePageSize(undefined, link, firstPageSize),
  };
}

/**
 * The nextLink after a page, or null at the end. `advanced` is how far the page moved: its size
 * for a slice; the rows that arrived for a backend that serves fewer than asked for, where an
 * empty page ends the list instead of repeating the same position.
 */
export function offsetNextLink(page: OffsetPage, total: number, advanced = page.pageSize): string | null {
  const next = page.offset + advanced;
  return advanced > 0 && next < total ? withQueryOverrides(page.path, { [OFFSET_PARAM]: next, pageSize: page.pageSize }) : null;
}

// ---------------------------------------------------------------------------
// Advice that fits the running operation (overflow and timeout answers).
// ---------------------------------------------------------------------------

/**
 * Arguments that shrink a result, in the order an advice names them. tenantId, sessionId and
 * section help only while the call has not set them; the include flags only once it has.
 */
const NARROWING_ARGS: ReadonlyArray<readonly [arg: string, advice: string, when: 'unset' | 'set' | 'always']> = [
  ['tenantId', 'tenantId (one tenant)', 'unset'],
  ['sessionId', 'sessionId (one session)', 'unset'],
  ['groupBy', 'a coarser groupBy', 'always'],
  ['days', 'a shorter window (days or from)', 'always'],
  ['fields', 'a leaner fields projection', 'always'],
  ['section', 'one section', 'unset'],
  ['enrollmentClass', 'one enrollmentClass', 'unset'],
  ['imeAgentVersion', 'one imeAgentVersion', 'unset'],
  ['patternId', 'one patternId', 'unset'],
  ['includeTrends', 'no includeTrends', 'set'],
  ['includeDaily', 'no includeDaily', 'set'],
  ['includeTenants', 'no includeTenants', 'set'],
  ['top', 'a smaller top', 'always'],
  ['topN', 'a smaller topN', 'always'],
  ['topK', 'a smaller topK', 'always'],
  ['maxSessions', 'a smaller maxSessions', 'always'],
];

/** The arguments that would narrow this call of the operation, as advice text; undefined when none would. */
export function narrowingHint(operation: OperationCall): string | undefined {
  const isSet = (v: unknown) => v !== undefined && v !== false;
  const named = NARROWING_ARGS
    .filter(([arg, , when]) => operation.declared.has(arg)
      && (when === 'always' || (when === 'set') === isSet(operation.args[arg])))
    .map(([, advice]) => advice);
  return named.length > 0 ? named.join(', ') : undefined;
}

// ---------------------------------------------------------------------------
// Time windows. Every operation with a window takes both forms, days or from/to, under one rule:
// from wins over days; days counts back from to, or from now. The backends differ (a start and
// an end; only days back from now; a telemetry timespan), so each class has its helper.
// ---------------------------------------------------------------------------

const DAY_MS = 86_400_000;

/** How far before now a `to` may lie on an operation that counts back from now (clock skew, rounding). */
const TO_NOW_TOLERANCE_MS = 3_600_000;

const FROM_IN_FUTURE = 'from lies in the future.';

/** Milliseconds of an ISO 8601 date or date-time (NaN when unparseable); a date-time without a zone is UTC, as the backend reads it. */
export function parseInstant(value: string): number {
  const zoneless = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d+)?)?$/.test(value);
  return Date.parse(zoneless ? `${value}Z` : value);
}

/** Longer than any ISO 8601 date-time with fraction and offset. */
const MAX_INSTANT_CHARS = 64;

/**
 * A window bound: an ISO 8601 date or date-time. Unparseable text is refused here: a backend
 * would read it as no bound at all. The length is bounded because Date.parse skips a comment in parentheses of any size.
 */
export const IsoInstantSchema = z.string().refine(
  (s) => s.length <= MAX_INSTANT_CHARS && !Number.isNaN(parseInstant(s)),
  { message: 'Must be a parseable ISO 8601 date/datetime, e.g. "2024-01-15" or "2024-01-15T00:00:00Z".' },
);

export interface WindowArgs {
  days?: number;
  from?: string;
  to?: string;
}

function instant(name: string, value: string): number {
  const ms = parseInstant(value);
  if (Number.isNaN(ms)) throw new InvalidArgumentsError(`${name} must be an ISO 8601 date or date-time.`);
  return ms;
}

/** The bounds of a window as given, or resolved from days. */
function resolveBounds(args: WindowArgs, now: number): { from?: string; to?: string } {
  if (args.from !== undefined || args.days === undefined) return { from: args.from, to: args.to };
  const end = args.to !== undefined ? instant('to', args.to) : now;
  return { from: new Date(end - args.days * DAY_MS).toISOString(), to: args.to };
}

/**
 * Refuses a window that holds no time: its answer is always empty and would read as "nothing happened".
 * That includes one date given as both ends, because a date names its first instant.
 */
function refuseEmptyWindow(args: WindowArgs, now: number): void {
  if (args.from === undefined) return;
  const start = instant('from', args.from);
  if (args.to === undefined) {
    if (start > now + TO_NOW_TOLERANCE_MS) throw new InvalidArgumentsError(FROM_IN_FUTURE);
  } else if (start >= instant('to', args.to)) {
    throw new InvalidArgumentsError('from must lie before to; a date without a time is its 00:00 UTC, so one whole day ends at the next date.');
  }
}

/**
 * For a backend that takes a start and an end: the bounds to send (undefined leaves the backend's
 * default). days resolves here, not in the backend: the resolved bound goes into the nextLink, while
 * a backend-side "days" would re-resolve now on every page and break the continuation fingerprint.
 */
export function windowBounds(args: WindowArgs, now = Date.now()): { from?: string; to?: string } {
  refuseEmptyWindow(args, now);
  return resolveBounds(args, now);
}

/**
 * windowBounds as UTC calendar days (yyyy-MM-dd), for a backend that keys its rows by day and counts the last
 * day in full. A date-time ends the window at that instant, so midnight ends it with the day before; a plain
 * date names its day, so the same date as both ends is that one day.
 */
export function windowDates(args: WindowArgs, now = Date.now()): { from?: string; to?: string } {
  const bounds = resolveBounds(args, now);
  const day = (ms: number) => new Date(ms).toISOString().slice(0, 10);
  const from = bounds.from === undefined ? undefined : day(instant('from', bounds.from));
  const to = bounds.to === undefined ? undefined : day(instant('to', bounds.to) - (/^\d{4}-\d{2}-\d{2}$/.test(bounds.to) ? 0 : 1));
  if (from !== undefined && to !== undefined && from > to) throw new InvalidArgumentsError('from must not lie after to.');
  if (from !== undefined && to === undefined && from > day(now)) throw new InvalidArgumentsError(FROM_IN_FUTURE);
  return { from, to };
}

/**
 * For a backend that only counts back from now: the days to send. from becomes the whole days
 * back to it (rounded up). A `to` in the past is refused: the backend cannot end a window there.
 */
export function windowDays(args: WindowArgs, maxDays: number, now = Date.now()): number | undefined {
  if (args.to !== undefined && instant('to', args.to) < now - TO_NOW_TOLERANCE_MS) {
    throw new InvalidArgumentsError('this operation counts back from now: drop to, or use days.');
  }
  if (args.from === undefined) return args.days;
  const start = instant('from', args.from);
  if (start > now + TO_NOW_TOLERANCE_MS) throw new InvalidArgumentsError(FROM_IN_FUTURE);
  const days = Math.max(1, Math.ceil((now - start) / DAY_MS));
  if (days > maxDays) throw new InvalidArgumentsError(`from lies ${days} days back; this operation covers at most ${maxDays}.`);
  return days;
}

/**
 * For a telemetry query: from/to become an ISO 8601 interval; days a duration that ends at to or
 * now; without either, the caller's timespan (default PT1H), ending at to when given. The query
 * API takes start/end, start/duration and duration/end alike.
 */
export function windowTimespan(args: WindowArgs & { timespan?: string }, now = Date.now()): string {
  refuseEmptyWindow(args, now);
  const end = args.to === undefined ? undefined : new Date(instant('to', args.to)).toISOString();
  if (args.from !== undefined) return `${new Date(instant('from', args.from)).toISOString()}/${end ?? new Date(now).toISOString()}`;
  const length = args.days !== undefined ? `P${args.days}D` : (args.timespan ?? 'PT1H');
  return end === undefined ? length : `${length}/${end}`;
}

/**
 * The window arguments of an operation whose backend counts back from now: `days` with the
 * operation's bounds, plus from/to resolved onto it by `days(args)` (never undefined when the
 * operation has a default).
 */
export function trailingWindow<D extends number | undefined = undefined>(maxDays: number, defaultDays?: D) {
  const days = z.coerce.number().int().min(1).max(maxDays).optional();
  return {
    input: {
      days: defaultDays === undefined ? days : days.default(defaultDays),
      from: IsoInstantSchema.optional(),
      to: IsoInstantSchema.optional(),
    },
    days: (args: WindowArgs) => (windowDays(args, maxDays) ?? defaultDays) as D extends number ? number : number | undefined,
    /** The operation's notesFor: a from that became whole days says so (see windowDaysNote). */
    note: (args: WindowArgs) => windowDaysNote(args, maxDays),
  };
}

/** What windowDays made of a `from`: whole days, so the window can begin earlier than the instant asked for. */
export function windowDaysNote(args: WindowArgs, maxDays: number, now = Date.now()): string | undefined {
  if (args.from === undefined) return undefined;
  const days = windowDays(args, maxDays, now)!;
  return `from=${args.from} became days=${days}: this operation takes whole days only, so its window can begin before from.`;
}

/**
 * `{ window }` for the `days` x 24 h that end at `end`, ready to spread into a result; nothing when either is
 * unknown (the API leaves out null fields). `end` is the answer's computedAt where it has one, otherwise the time
 * of the request: the backend counts back from its own clock, which is the same to within the request time. Only
 * for operations whose backend counts back in hours; calendarWindow is the one for whole days.
 */
export function rollingWindow(
  days: number | undefined,
  end: number,
): { window?: { start: string; end: string } } {
  if (typeof days !== 'number' || !Number.isFinite(days) || !Number.isFinite(end)) return {};
  return { window: { start: new Date(end - days * DAY_MS).toISOString(), end: new Date(end).toISOString() } };
}

/** `{ window }` for `days` whole UTC days up to today, first and last day included; nothing without days. */
export function calendarWindow(days: number | undefined, now: number): { window?: { start: string; through: string } } {
  if (typeof days !== 'number' || !Number.isFinite(days)) return {};
  const day = (t: number) => new Date(t).toISOString().slice(0, 10);
  return { window: { start: day(now - (days - 1) * DAY_MS), through: day(now) } };
}

/**
 * Ranks of a list sorted by `value`, highest first: rows with the same value share the rank of the first of them
 * (1, 2, 2, 4). A rank by position would turn a tie into an order the data does not have.
 */
export function sharedRanks<T>(sorted: readonly T[], value: (row: T) => number): number[] {
  const ranks: number[] = [];
  sorted.forEach((row, i) => {
    ranks.push(i > 0 && value(row) === value(sorted[i - 1]) ? ranks[i - 1] : i + 1);
  });
  return ranks;
}

const BOOLEAN_TEXT: Readonly<Record<string, boolean>> = { true: true, false: false };

/**
 * A boolean argument that also takes "true" and "false" as text: a client whose session still holds the tool list
 * of an earlier build does not know the argument's type and sends every value as text. The schema a client reads
 * stays a boolean, like the numbers, which coerce the same way.
 */
export const FlagSchema = z.preprocess(
  (value) => (typeof value === 'string' && value in BOOLEAN_TEXT ? BOOLEAN_TEXT[value] : value), z.boolean());

/** The window arguments of an operation whose backend takes a start and an end. */
export function boundedWindowInput(maxDays = 365) {
  return {
    days: z.coerce.number().int().min(1).max(maxDays).optional(),
    from: IsoInstantSchema.optional(),
    to: IsoInstantSchema.optional(),
  };
}

/**
 * The wire form of days/from/to, one per tool. A client sees only these texts; the bounds each
 * operation declares (maximum, default) apply when it runs. A tool where not every operation has a window
 * lists the three in its scopedArgs, or days names the exceptions; from and to refer to days.
 */
export function windowWireArgs(text: { days: string; to: string }) {
  const upper = (s: string) => s.charAt(0).toUpperCase() + s.slice(1);
  return {
    days: z.coerce.number().int().min(1).max(365).optional().describe(upper(text.days)),
    from: z.string().optional().describe('Window start instead of days (ISO 8601, UTC).'),
    to: z.string().optional().describe(upper(text.to)),
  };
}
