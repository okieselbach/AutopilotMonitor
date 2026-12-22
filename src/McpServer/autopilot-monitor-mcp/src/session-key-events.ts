/**
 * The key-event timeline of get_session(view="summary"): which events of a session it keeps, how repeats become one
 * row and what outranks what when the cap cuts. The cap is the reason for all three: 27 times the same warning or
 * 50 scripts with nothing to fix used to take the rows of the one app that hung.
 */
import { lookupErrorCode } from './error-code-catalog.js';
import type { EnrollmentEvent } from './generated/wire-types.generated.js';
import { scriptRefOf } from './script-names.js';
import { isBenignHealthDetectionReport, isCorrectedForeignFailure } from './tools/shared.js';

type Ev = Partial<EnrollmentEvent>;

/** Rows of the timeline. */
export const KEY_EVENTS_CAP = 50;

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
const SCRIPT_EVENT_TYPES = new Set(['script_started', 'script_completed', 'script_failed']);
const SEVERITY_RANK: Record<string, number> = { Trace: -1, Debug: 0, Info: 1, Warning: 2, Error: 3, Critical: 4 };

const typeOf = (e: Ev): string => String(e.eventType ?? '');
const timeOf = (e: Ev): string => String(e.timestamp ?? '');
const severityOf = (e: Ev): number => SEVERITY_RANK[String(e.severity ?? '')] ?? -1;
const byTime = (a: Ev, b: Ev): number => timeOf(a).localeCompare(timeOf(b));

/**
 * Key events that only repeat what the timeline already says, folded out before the cap:
 * - an Info `app_tracking_summary` is a cumulative snapshot (the agent counts every app it has seen), so
 *   the next one supersedes it; the last one before each phase boundary and the last one overall stay;
 * - an `app_install_started` with the same message as the previous one and no app outcome in between is
 *   the same install going on after its download (IME reports Installing before and after Downloading).
 * A Warning or Error event is never folded here (repeatedKeyEvents counts those). Exported for the unit tests.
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

/** The step of a remediation: detection, remediation or post-detection; undefined for any other event. */
export function scriptPartOf(e: Ev): string | undefined {
  const part = e.data?.scriptPart ?? e.data?.script_part;
  return typeof part === 'string' && part !== '' ? part.toLowerCase() : undefined;
}

/** One row of the timeline; `repeated` when later events said the same. */
export interface KeyEventRow<E extends Ev = Ev> {
  event: E;
  repeated?: { count: number; lastAt: string };
}

/** A span inside a message ("after 2,1min idle"): two messages that differ only there say the same. */
const DURATION_IN_MESSAGE = /\b\d+(?:[.,]\d+)?\s?(?:ms|s|sec|min)\b/g;

/**
 * Warnings, errors and script results that say the same as an earlier one become its row: `repeated` counts them all and
 * names the last. "The same" is everything the row shows except the time, so two failures with different codes stay
 * two rows, and so do a script's start that ended and one that did not. A phase event is never merged (its order is the story), nor is any other Info event: when an agent
 * started or an app was installed again is what a reader looks for. `events` in time order.
 */
export function repeatedKeyEvents<E extends Ev>(
  events: readonly E[],
  unfinished: ReadonlySet<Ev>,
  foreignRuns: ReadonlySet<string>,
): Array<KeyEventRow<E>> {
  const rows: Array<KeyEventRow<E>> = [];
  const firstOf = new Map<string, KeyEventRow<E>>();
  for (const event of events) {
    const type = typeOf(event);
    const mergeable = !PHASE_EVENT_TYPES.has(type) && (SCRIPT_EVENT_TYPES.has(type) || severityOf(event) >= 2);
    const key = JSON.stringify([
      type, event.severity, event.source, event.phase, scriptRefOf(event), scriptPartOf(event),
      String(event.message ?? '').replace(DURATION_IN_MESSAGE, '#'),
      keyEventErrorCode(event.data, event.source).errorCode,
      isCorrectedForeignFailure(type, event.data, foreignRuns),
      unfinished.has(event),
    ]);
    const first = mergeable ? firstOf.get(key) : undefined;
    if (first) {
      first.repeated = { count: (first.repeated?.count ?? 1) + 1, lastAt: timeOf(event) };
      continue;
    }
    const row: KeyEventRow<E> = { event };
    rows.push(row);
    if (mergeable) firstOf.set(key, row);
  }
  return rows;
}

/** The app or script a start and its outcome share; undefined for any other event. */
function subjectOf(e: Ev): string | undefined {
  const script = scriptRefOf(e);
  if (script !== undefined) return script;
  const type = typeOf(e);
  if (type !== 'app_install_started' && !APP_OUTCOME_EVENT_TYPES.has(type)) return undefined;
  const appId = e.data?.appId;
  if (typeof appId === 'string' && appId !== '') return appId;
  // "<app name>: Installing" / "<app name>: Installed"
  const message = String(e.message ?? '');
  const end = message.lastIndexOf(': ');
  return end > 0 ? message.slice(0, end) : undefined;
}

/**
 * Starts whose app or script failed or never reported an outcome: where a session hung. Judged on the last word about
 * the subject, so a start that a later attempt completed is an ordinary one. `events` in time order.
 */
function unfinishedStarts<E extends Ev>(events: readonly E[]): Set<E> {
  const open = new Map<string, E[]>();
  for (const e of events) {
    const subject = subjectOf(e);
    if (subject === undefined) continue;
    const type = typeOf(e);
    if (type === 'app_install_started' || type === 'script_started') open.set(subject, [...(open.get(subject) ?? []), e]);
    else if (type !== 'app_install_failed' && type !== 'script_failed') open.delete(subject);
  }
  return new Set([...open.values()].flat());
}

/** A detection that found nothing to fix: the usual result of a remediation, and the least a timeline can say. */
function isCompliantDetection(e: Ev): boolean {
  if (typeOf(e) !== 'script_completed') return false;
  return scriptPartOf(e) === 'detection'
    && String(e.data?.complianceResult ?? '').toLowerCase() === 'true';
}

/**
 * What the timeline keeps when it is cut: errors, phases, warnings, the starts of what never finished, outcomes, other
 * info events, then the detections with nothing to fix, and last the starts of scripts that ended.
 */
function relevanceOf(e: Ev, unfinished: ReadonlySet<Ev>, foreignRuns: ReadonlySet<string>): number {
  const type = typeOf(e);
  // A compliant detection the agent stamped Error, and a failure that was another script's exit code, are no failures.
  if (isBenignHealthDetectionReport(type, e.data) || isCorrectedForeignFailure(type, e.data, foreignRuns)) return 10;
  const severity = severityOf(e);
  if (severity >= 3) return 100;
  if (PHASE_EVENT_TYPES.has(type)) return 60;
  if (severity === 2) return 30;
  if (unfinished.has(e)) return 20;
  if (isCompliantDetection(e)) return 5;
  // Its result says more: cut the other way round, a start stood there without one, as if the script had hung.
  if (type === 'script_started') return 4;
  return INFO_OUTCOME_EVENT_TYPES.has(type) ? 15 : 10;
}

/** What the cap left out of the timeline: how many rows per event type, and their time span. */
export function droppedKeyEvents(dropped: readonly KeyEventRow[]): Record<string, unknown> | undefined {
  if (dropped.length === 0) return undefined;
  const byType: Record<string, number> = {};
  for (const { event } of dropped) byType[typeOf(event)] = (byType[typeOf(event)] ?? 0) + 1;
  const times = dropped.flatMap(({ event, repeated }) => [timeOf(event), repeated?.lastAt ?? '']).filter((t) => t !== '').sort();
  return {
    byType: Object.fromEntries(Object.entries(byType).sort(([a, x], [b, y]) => y - x || a.localeCompare(b))),
    ...(times.length > 0 ? { from: times[0], to: times[times.length - 1] } : {}),
  };
}

export interface KeyEventTimeline<E extends Ev> {
  /** In time order, at most KEY_EVENTS_CAP. */
  rows: Array<KeyEventRow<E>>;
  /** Rows before the cap. */
  total: number;
  /** Events that became part of another row or that the next one superseded. */
  folded: number;
  dropped: Record<string, unknown> | undefined;
}

/** The timeline of one session. `foreignRuns`: foreignSuccessRunIds of the same events. */
export function selectKeyEvents<E extends Ev>(events: readonly E[], foreignRuns: ReadonlySet<string>): KeyEventTimeline<E> {
  const candidates = events
    .filter((e) => !EXCLUDED_EVENT_TYPES.has(typeOf(e)) && (KEY_EVENT_TYPES.has(typeOf(e)) || severityOf(e) >= 2))
    .sort(byTime);
  const superseded = foldableKeyEvents(candidates);
  const unfinished = unfinishedStarts(candidates);
  const rows = repeatedKeyEvents(candidates.filter((e) => !superseded.has(e)), unfinished, foreignRuns);
  // Stable: within one relevance the time order stays, so the cap keeps the earliest.
  const ranked = [...rows].sort((a, b) =>
    relevanceOf(b.event, unfinished, foreignRuns) - relevanceOf(a.event, unfinished, foreignRuns));
  return {
    rows: ranked.slice(0, KEY_EVENTS_CAP).sort((a, b) => byTime(a.event, b.event)),
    total: rows.length,
    folded: candidates.length - rows.length,
    dropped: droppedKeyEvents(ranked.slice(KEY_EVENTS_CAP)),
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
