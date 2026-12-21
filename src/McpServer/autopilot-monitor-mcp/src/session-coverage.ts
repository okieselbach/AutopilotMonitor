/**
 * Observation coverage of one session — a pure projection of events the agent already emits.
 *
 * The agent only sees an enrollment from the moment the IME bootstrapped it, and even inside
 * that window only as well as its IME log tracker, collectors, spool and upload path worked.
 * Every one of those degradations is an event today (`agent_late_start`, `ime_tracker_degraded`,
 * `collector_degraded`, `telemetry_upload_poisoned`, …), but the triage timeline ranks them as
 * ordinary warnings — first to fall off the 50-entry cap on a noisy session, and the Info-severity
 * ones (`agent_late_start` on a successful session, `diagnostics_uploaded`) never make it at all.
 *
 * `buildSessionCoverage` folds them into one block that `get_session(view="summary")` places BEFORE the
 * key events, so a reader knows what was and was not observable before interpreting findings —
 * in particular before trusting the absence of an event. No backend field, no new event type:
 * the block is computed from the same event list the summary already fetches.
 */
import type { EnrollmentEvent, SessionSummary } from './generated/wire-types.generated.js';
import type { DeviceBlockAction, SessionBlockCause } from './generated/wire-vocabularies.generated.js';
import { lastAppTrackingSummary } from './session-app-installs.js';

/** Event types the coverage block reads. Guarded against the catalog by event-types-drift.test.ts. */
export const COVERAGE_EVENT_TYPES: ReadonlySet<string> = new Set([
  'agent_started',
  'agent_late_start',
  'historic_ime_replay_detected',
  'ime_tracker_degraded',
  'ime_pattern_hits',
  'collector_degraded',
  'spool_pressure_detected',
  'telemetry_upload_poisoned',
  'telemetry_upload_blocked',
  'ingress_backpressure',
  'disk_space_low',
  'diagnostics_collecting',
  'diagnostics_uploaded',
  'diagnostics_upload_failed',
  'app_tracking_summary',
  'download_progress_throttled',
  'script_started',
  'script_completed',
  'script_failed',
  'system_clock_changed',
]);

/**
 * `data.<key>` slices the coverage block needs from the events endpoint, appended to
 * SUMMARY_EVENT_FIELDS so the backend never ships whole payloads for a summary.
 */
export const COVERAGE_EVENT_FIELDS =
  'data.previousExitType,data.oobeStateAtAgentStart,' +
  'data.bootToAgentStartSeconds,data.agentUptimeSeconds,data.outcome,data.note,' +
  'data.earliestRejectedSourceTimestamp,' +
  'data.file,data.firstSkippedPattern,data.lineBudgetBreaks,data.regexTimeouts,data.oversizedLines,data.unanchoredPatterns,data.linesRead,' +
  'data.overwriteRewinds,data.overwriteBytesReprocessed,data.passMaxMs,data.passGapMaxMs,' +
  'data.collector,data.reason,data.errorType,' +
  'data.pendingItemCount,data.pendingBytes,data.kind,data.itemCount,data.disk_free_gb,' +
  'data.pageTitle,data.serverCertIssuer,data.firstBlockedAtUtc,' +
  'data.priorRegistrationFailedRuns,data.priorRegistrationInterceptedRuns,data.priorRegistrationLastOutcome,data.priorRegistrationNetworkChanged,' +
  'data.truncated,data.includedFiles,data.includedBytes,data.skippedFiles,data.skippedByReason,data.problemsByKind,' +
  'data.installingNames,data.downloadingNames,' +
  'data.stage,data.intervalSeconds,data.liveStartSeconds,' +
  // Scripts block; scriptType/script_type already ride in SUMMARY_EVENT_FIELDS' own list.
  'data.policyId,data.policy_id,' +
  // Clock steps; data.reason (the numeric fallback) rides above with the collectors.
  'data.timeDeltaMs,data.reasonText,data.processName';

export interface CoverageWindow {
  /** Timestamp of the first `agent_started` — the earliest moment anything was observed live. */
  observedFrom: string | null;
  /** `session.startedAt` — back-dated to the earliest replayed IME log line when the agent arrived late. */
  sessionStartedAt: string | null;
  /** Seconds between `sessionStartedAt` and `observedFrom`; > 0 means the start was reconstructed from IME logs, not observed. */
  startedAtBackdatedSeconds: number | null;
  /** Number of `agent_started` events — every restart is a gap in observation. */
  agentStarts: number;
  /** Distinct `previousExitType` values reported by restarts (the first start has none). */
  previousExitTypes: string[];
  /**
   * Starts that registered only after earlier starts of the same session had failed to register
   * (`agent_started.priorRegistration*`). Those earlier boots observed nothing.
   */
  registrationRetries?: RegistrationRetry[];
  lateStart: {
    bootToAgentStartSeconds: number | null;
    agentUptimeSeconds: number | null;
    outcome: string | null;
    note: string | null;
  } | null;
  historicReplaySuppressed: { earliestRejectedSourceTimestamp: string | null } | null;
}

export interface ImeTrackerCoverage {
  degraded: boolean;
  file?: string | null;
  firstSkippedPattern?: string | null;
  lineBudgetBreaks?: number | null;
  regexTimeouts?: number | null;
  oversizedLines?: number | null;
  unanchoredPatterns?: number | null;
  /** Whole-session counters from `ime_pattern_hits` (emitted at termination), when present. */
  sessionTotals?: {
    linesRead: number | null;
    lineBudgetBreaks: number | null;
    regexTimeouts: number | null;
    oversizedLines: number | null;
    /**
     * Times the tracker re-read a log block a concurrent IME process had written over bytes
     * it had already read (agents ≥ 2.0.1458). Recovered data — never a gap and not degradation.
     */
    overwriteRewinds: number | null;
    overwriteBytesReprocessed: number | null;
    /**
     * Longest poll pass and longest pause between two passes, ms (agents after 2.0.1460). The
     * loop sleeps 100 ms between passes; a pause of seconds means it was not scheduled — lines
     * written meanwhile were read late, never lost (every event keeps its log line's timestamp).
     */
    passMaxMs: number | null;
    passGapMaxMs: number | null;
  };
  /**
   * Present when overwriteRewinds > 0 or the poll loop paused for 5 s or longer: says in words
   * that those blocks were recovered / those lines were read late — not lost.
   */
  note?: string;
}

export interface CollectorDegradation {
  collector: string;
  reason: string;
  errorType: string | null;
  at: string | null;
}

export interface RegistrationRetry {
  /** The `agent_started` that finally registered. */
  at: string | null;
  failedRuns: number;
  /** Failed starts whose answer did not come from our backend (platform or proxy page). */
  interceptedRuns: number | null;
  lastOutcome: string | null;
  /** Network fingerprint (connection type + gateway) differed from the last failed start; null = unknown. */
  networkChanged: boolean | null;
}

/** Answer reasons of `telemetry_upload_blocked` that mean "something on the network path answered, not the backend". */
const INTERCEPTION_REASONS: ReadonlySet<string> = new Set(['client_certificate_required', 'foreign_response']);

export interface UploadInterception {
  /**
   * `client_certificate_required`: the platform answered "Client Certificate Required" — the
   * device certificate did not reach the backend. `foreign_response`: a page from something else
   * on the path, e.g. a proxy's block page.
   */
  reason: string;
  /** First such answer, agent clock. */
  firstBlockedAtUtc: string | null;
  pageTitle: string | null;
  /** Issuer of the server certificate the agent saw; a proxy's own CA proves TLS inspection. */
  serverCertIssuer: string | null;
}

export interface UploadCoverage {
  spoolPressure: boolean;
  poisonedItems: number;
  blocked: boolean;
  /** Present when the block was an interception on the network path (the event arrives only once the path cleared). */
  intercepted?: UploadInterception;
  backpressureEpisodes: number;
  diskSpaceLow: boolean;
  /** Present when the platform blocked the session's device (event limit or platform operator) — from the session record. */
  platformBlock?: PlatformBlock;
}

export interface PlatformBlock {
  blockedAt: string;
  blockedUntil: string | null;
  action: string | null;
  cause: string | null;
  eventCount: number | null;
  eventThreshold: number | null;
}

export type DiagnosticsStatus = 'uploaded' | 'failed' | 'skipped' | 'not_collected';

export interface DiagnosticsCoverage {
  status: DiagnosticsStatus;
  errorCode?: string;
  /** Present once the agent reports packaging counters (never file paths — those live in the ZIP). */
  truncated?: boolean;
  includedFiles?: number;
  skippedFiles?: number;
  skippedByReason?: Record<string, number>;
  problemsByKind?: Record<string, number>;
}

export interface AppsCoverage {
  /** Apps the agent's last summary still listed as installing when observation ended (terminal session only). */
  stillInstalling: string[];
  /** Same for downloading. */
  stillDownloading: string[];
}

export interface ScriptsCoverage {
  /** Scripts whose start line was seen but no result before observation ended (terminal session only). */
  stillRunning: { policyId: string; scriptType: string }[];
}

export interface SessionCoverage {
  window: CoverageWindow;
  imeTracker: ImeTrackerCoverage;
  collectors: CollectorDegradation[];
  upload: UploadCoverage;
  diagnostics: DiagnosticsCoverage;
  apps: AppsCoverage;
  scripts: ScriptsCoverage;
  /**
   * One line per device clock step of 5 minutes or more (`system_clock_changed`), earliest first:
   * which times around the step are off and by how much. Absent when the clock never stepped that far.
   */
  clockSteps?: string[];
  /** One calibrated line per observation gap; empty means nothing reported a gap. */
  gaps: string[];
}

type Ev = Partial<EnrollmentEvent>;

function str(v: unknown): string | null {
  if (v === undefined || v === null) return null;
  const s = String(v).trim();
  return s.length > 0 ? s : null;
}

function num(v: unknown): number | null {
  if (v === undefined || v === null || v === '') return null;
  const n = typeof v === 'number' ? v : Number(v);
  return Number.isFinite(n) ? n : null;
}

function bool(v: unknown): boolean {
  if (typeof v === 'boolean') return v;
  return String(v ?? '').toLowerCase() === 'true';
}

/** true / false / null (absent or unparseable) — for flags where "unknown" must not read as false. */
function triBool(v: unknown): boolean | null {
  if (typeof v === 'boolean') return v;
  const s = String(v ?? '').trim().toLowerCase();
  return s === 'true' ? true : s === 'false' ? false : null;
}

function countMap(v: unknown): Record<string, number> | undefined {
  if (!v || typeof v !== 'object' || Array.isArray(v)) return undefined;
  const out: Record<string, number> = {};
  for (const [k, raw] of Object.entries(v as Record<string, unknown>)) {
    const n = num(raw);
    if (n !== null && n > 0) out[k] = n;
  }
  return Object.keys(out).length > 0 ? out : undefined;
}

function ms(ts: unknown): number | null {
  const s = str(ts);
  if (!s) return null;
  const t = Date.parse(s);
  return Number.isFinite(t) ? t : null;
}

function byTime(a: Ev, b: Ev): number {
  return (ms(a.timestamp) ?? 0) - (ms(b.timestamp) ?? 0) || ((a.sequence ?? 0) - (b.sequence ?? 0));
}

function fmtCounts(m: Record<string, number>): string {
  return Object.entries(m).map(([k, n]) => `${k}: ${n}`).join(', ');
}

function names(v: unknown): string[] {
  return Array.isArray(v) ? v.map(str).filter((s): s is string => s !== null) : [];
}

/** Mirror of the backend SessionStatus terminal set (utils/sessionStatus.ts in the web app). */
function isTerminalSessionStatus(status: unknown): boolean {
  return status === 'Succeeded' || status === 'Failed' || status === 'Incomplete';
}

/** The agent's Warning threshold for a clock step, and the portal's time-jump marker. */
const CLOCK_STEP_MIN_MS = 5 * 60_000;
const CLOCK_STEP_LINES = 5;
/**
 * Ingest stores the arrival time instead of a device time more than 24 h ahead or 7 days behind
 * (the backend's EventTimestampValidator); such rows keep the device's value in originalTimestamp.
 */
const CLAMP_AHEAD_MS = 24 * 3_600_000;
const CLAMP_BEHIND_MS = 168 * 3_600_000;

/** The agent's own rendering in its message: "9h 00m" from an hour on, "12m 05s" below. */
function stepDuration(absMs: number): string {
  const totalSeconds = Math.floor(absMs / 1000);
  const hours = Math.floor(totalSeconds / 3600);
  const minutes = Math.floor((totalSeconds % 3600) / 60);
  const pad = (n: number): string => String(n).padStart(2, '0');
  return hours >= 1 ? `${hours}h ${pad(minutes)}m` : `${minutes}m ${pad(totalSeconds % 60)}s`;
}

/**
 * How to read the times around one step. The event's own time is the record's, i.e. the moment
 * after the step. A correction (application_set, typically the time service) leaves every time
 * stamped before it off by the step; a forward sync from the firmware clock is sleep or power-off,
 * time that really passed. Any other step does not say which of its sides is wrong.
 */
function clockStepLine(e: Ev, deltaMs: number): string {
  const size = stepDuration(Math.abs(deltaMs));
  const t = ms(e.timestamp);
  const at = t !== null ? new Date(t).toISOString().replace(/\.\d{3}Z$/, 'Z') : 'an unknown time';
  const code = num(e.data?.reason);
  const reason = str(e.data?.reasonText) ?? (code === 1 ? 'application_set' : code === 2 ? 'hardware_clock_sync' : 'unknown');
  const back = deltaMs < 0;
  if (reason === 'hardware_clock_sync' && !back) {
    return `System clock moved forward ${size} at ${at} (hardware_clock_sync): the device slept or was off, so this time really passed; the step alone does not make the times around it wrong.`;
  }
  const process = str(e.data?.processName)?.split(/[\\/]/).pop() || null;
  const step = `System clock set ${back ? 'back' : 'forward'} ${size} at ${at} (${reason}${process ? ` by ${process}` : ''})`;
  if (reason !== 'application_set') {
    return `${step}: the rows on one side of this step show times about ${size} off; the step alone does not say which side.`;
  }
  const clamped = back ? -deltaMs > CLAMP_AHEAD_MS : deltaMs > CLAMP_BEHIND_MS;
  return (
    `${step}: rows the device stamped before this step, including rows read back from logs later, show times about ` +
    `${size} too ${back ? 'late' : 'early'}; ${back ? 'take the step off' : 'add the step'} for their real time.` +
    (clamped ? " Rows with timestampClamped=true show their arrival time instead (originalTimestamp keeps the device's)." : '')
  );
}

/**
 * Folds the session's events (already stripped of historic-replay rows by the caller) into the
 * coverage block. Pure: no fetch, no clock.
 */
type CoverageSession = { startedAt?: string | null; status?: string | null } & Partial<
  Pick<SessionSummary, 'blockedAt' | 'blockedUntil' | 'blockAction' | 'blockCause' | 'blockEventCount' | 'blockEventThreshold'>
>;

const KILL: DeviceBlockAction = 'Kill';
const OPERATOR: SessionBlockCause = 'operator';

export function buildSessionCoverage(
  session: CoverageSession,
  events: readonly Ev[],
): SessionCoverage {
  const byType = new Map<string, Ev[]>();
  for (const e of events) {
    const et = String(e.eventType ?? '');
    if (!COVERAGE_EVENT_TYPES.has(et)) continue;
    const list = byType.get(et);
    if (list) list.push(e);
    else byType.set(et, [e]);
  }
  for (const list of byType.values()) list.sort(byTime);
  const of = (type: string): Ev[] => byType.get(type) ?? [];
  const first = (type: string): Ev | undefined => of(type)[0];
  const last = (type: string): Ev | undefined => of(type)[of(type).length - 1];

  const gaps: string[] = [];

  // ── Observation window ──────────────────────────────────────────────────────
  const starts = of('agent_started');
  const observedFrom = str(starts[0]?.timestamp);
  const sessionStartedAt = str(session.startedAt);
  const observedMs = ms(observedFrom);
  const startedMs = ms(sessionStartedAt);
  const startedAtBackdatedSeconds =
    observedMs !== null && startedMs !== null ? Math.max(0, Math.round((observedMs - startedMs) / 1000)) : null;
  const previousExitTypes = [...new Set(starts.slice(1).map((e) => str(e.data?.previousExitType)).filter((x): x is string => !!x))];

  const late = last('agent_late_start');
  const lateStart = late
    ? {
        bootToAgentStartSeconds: num(late.data?.bootToAgentStartSeconds),
        agentUptimeSeconds: num(late.data?.agentUptimeSeconds),
        outcome: str(late.data?.outcome),
        note: str(late.data?.note),
      }
    : null;

  const replay = first('historic_ime_replay_detected');
  const historicReplaySuppressed = replay
    ? { earliestRejectedSourceTimestamp: str(replay.data?.earliestRejectedSourceTimestamp) }
    : null;

  if (!observedFrom) {
    gaps.push('No agent_started event in this session: the live observation window cannot be established (events may stem from a partial or replayed upload).');
  } else if (startedAtBackdatedSeconds !== null && startedAtBackdatedSeconds > 60) {
    gaps.push(
      `Session start is ${startedAtBackdatedSeconds} s before the first agent_started (${observedFrom}): the earlier part was reconstructed from IME log replay, not observed live.`,
    );
  }
  if (lateStart) {
    const detail = [
      lateStart.bootToAgentStartSeconds !== null ? `agent started ${lateStart.bootToAgentStartSeconds} s after boot` : null,
      lateStart.agentUptimeSeconds !== null ? `ran ${lateStart.agentUptimeSeconds} s` : null,
    ].filter(Boolean).join(', ');
    gaps.push(`Low observation coverage${detail ? ` (${detail})` : ''}: ${lateStart.note ?? 'the agent observed only the end state of this enrollment.'}`);
  }
  if (historicReplaySuppressed) {
    gaps.push(
      `IME log content from a previous enrollment (earliest ${historicReplaySuppressed.earliestRejectedSourceTimestamp ?? 'unknown'}) was suppressed; app and script events from before this enrollment are intentionally absent.`,
    );
  }
  if (starts.length > 1) {
    const exits = previousExitTypes.length > 0 ? ` (previous exit: ${previousExitTypes.join(', ')})` : '';
    gaps.push(`The agent started ${starts.length} times${exits}: signals during the restart gaps were not observed.`);
  }
  // A start that failed to register exits before any collector runs and leaves no event of its
  // own; the start that finally registers reports the failed ones (agents after 2026-10).
  const registrationRetries: RegistrationRetry[] = [];
  for (const s of starts) {
    const failedRuns = num(s.data?.priorRegistrationFailedRuns);
    if (failedRuns === null || failedRuns <= 0) continue;
    registrationRetries.push({
      at: str(s.timestamp),
      failedRuns,
      interceptedRuns: num(s.data?.priorRegistrationInterceptedRuns),
      lastOutcome: str(s.data?.priorRegistrationLastOutcome),
      networkChanged: triBool(s.data?.priorRegistrationNetworkChanged),
    });
  }
  for (const r of registrationRetries) {
    const intercepted = (r.interceptedRuns ?? 0) > 0 ? `, ${r.interceptedRuns} of them answered by something on the network path instead of the backend` : '';
    const network = r.networkChanged === true ? '; the network differed from the failed start' : r.networkChanged === false ? '; same network as the failed start' : '';
    gaps.push(
      `Before the agent start at ${r.at ?? 'an unknown time'}, ${r.failedRuns} start(s) of this session failed to register${intercepted}${network}: nothing was observed during those boots.`,
    );
  }

  // ── IME log tracker ─────────────────────────────────────────────────────────
  const degradedEv = first('ime_tracker_degraded');
  const hits = last('ime_pattern_hits');
  const sessionTotals = hits
    ? {
        linesRead: num(hits.data?.linesRead),
        lineBudgetBreaks: num(hits.data?.lineBudgetBreaks),
        regexTimeouts: num(hits.data?.regexTimeouts),
        oversizedLines: num(hits.data?.oversizedLines),
        overwriteRewinds: num(hits.data?.overwriteRewinds),
        overwriteBytesReprocessed: num(hits.data?.overwriteBytesReprocessed),
        passMaxMs: num(hits.data?.passMaxMs),
        passGapMaxMs: num(hits.data?.passGapMaxMs),
      }
    : undefined;
  // IME processes append to AgentExecutor.log and IntuneManagementExtension.log with independent
  // stream positions and overwrite each other; the tracker re-reads what changed. That is
  // recovered data — it must never read as a gap or as a degraded tracker.
  const rewinds = sessionTotals?.overwriteRewinds ?? 0;
  const overwriteNote =
    rewinds > 0
      ? `${rewinds} log block(s) a concurrent IME process had overwritten were re-read` +
        `${sessionTotals?.overwriteBytesReprocessed ? ` (${Math.round(sessionTotals.overwriteBytesReprocessed / 1024)} KB)` : ''}` +
        ' — script results and exit codes in them are complete, not missing.'
      : undefined;
  // The poll loop sleeps 100 ms between passes; a pause of seconds (session c3ecb568: 26 s at
  // 100 % VM CPU while the rest of the agent ran) delays the reading of every log line written
  // meanwhile. Late, not lost: events keep their log line's timestamp and a result read before
  // its executor end block waits for it — a note, never a gap.
  const stallNoteMs = 5_000;
  const passMaxMs = sessionTotals?.passMaxMs ?? 0;
  const passGapMaxMs = sessionTotals?.passGapMaxMs ?? 0;
  const stallNote =
    Math.max(passMaxMs, passGapMaxMs) >= stallNoteMs
      ? `The IME log tracker paused for up to ${Math.round(Math.max(passMaxMs, passGapMaxMs) / 1000)} s` +
        ` (longest pass ${(passMaxMs / 1000).toFixed(1)} s, longest gap between passes ${(passGapMaxMs / 1000).toFixed(1)} s)` +
        " — lines written meanwhile were read late, not lost: every event keeps its log line's own timestamp."
      : undefined;
  let imeTracker: ImeTrackerCoverage;
  if (degradedEv) {
    imeTracker = {
      degraded: true,
      file: str(degradedEv.data?.file),
      firstSkippedPattern: str(degradedEv.data?.firstSkippedPattern),
      lineBudgetBreaks: num(degradedEv.data?.lineBudgetBreaks),
      regexTimeouts: num(degradedEv.data?.regexTimeouts),
      oversizedLines: num(degradedEv.data?.oversizedLines),
      unanchoredPatterns: num(degradedEv.data?.unanchoredPatterns),
      ...(sessionTotals ? { sessionTotals } : {}),
    };
    const parts: string[] = [];
    const totals = sessionTotals ?? {
      linesRead: null,
      lineBudgetBreaks: imeTracker.lineBudgetBreaks,
      regexTimeouts: imeTracker.regexTimeouts,
      oversizedLines: imeTracker.oversizedLines,
    };
    if ((totals.lineBudgetBreaks ?? 0) > 0) {
      parts.push(`skipped the remaining patterns on ${totals.lineBudgetBreaks} line(s)${imeTracker.firstSkippedPattern ? ` (first skipped: ${imeTracker.firstSkippedPattern})` : ''}`);
    }
    if ((totals.regexTimeouts ?? 0) > 0) parts.push(`gave up on ${totals.regexTimeouts} line(s) after a regex timeout`);
    if ((totals.oversizedLines ?? 0) > 0) parts.push(`dropped ${totals.oversizedLines} oversized line(s)`);
    if (parts.length === 0) parts.push('skipped work on at least one line');
    gaps.push(
      `IME log tracker ${parts.join(', ')} in ${imeTracker.file ?? 'an IME log'}: the absence of an IME-derived event is not fully provable for this session.`,
    );
  } else {
    imeTracker = { degraded: false, ...(sessionTotals ? { sessionTotals } : {}) };
  }
  const notes = [overwriteNote, stallNote].filter((n): n is string => !!n);
  if (notes.length > 0) imeTracker.note = notes.join(' ');

  // ── Collectors ──────────────────────────────────────────────────────────────
  const collectors: CollectorDegradation[] = [];
  const seen = new Set<string>();
  for (const e of of('collector_degraded')) {
    const collector = str(e.data?.collector) ?? str(e.source) ?? 'unknown';
    const reason = str(e.data?.reason) ?? 'unknown';
    const key = `${collector}|${reason}`;
    if (seen.has(key)) continue;
    seen.add(key);
    collectors.push({ collector, reason, errorType: str(e.data?.errorType), at: str(e.timestamp) });
  }
  for (const c of collectors) {
    gaps.push(`Collector ${c.collector} degraded (${c.reason}${c.errorType ? `, ${c.errorType}` : ''}): its signals are missing from this session, not proven negative.`);
  }

  // ── Spool / upload ──────────────────────────────────────────────────────────
  const spool = last('spool_pressure_detected');
  const poisoned = of('telemetry_upload_poisoned');
  const poisonedItems = poisoned.reduce((n, e) => n + (num(e.data?.itemCount) ?? 1), 0);
  const blockedEvents = of('telemetry_upload_blocked');
  const blocked = blockedEvents.length > 0;
  const isInterception = (e: Ev): boolean => INTERCEPTION_REASONS.has(str(e.data?.reason) ?? '');
  const interceptedEv = blockedEvents.find(isInterception);
  const rejectedByBackend = blockedEvents.some((e) => !isInterception(e));
  const intercepted: UploadInterception | undefined = interceptedEv
    ? {
        reason: str(interceptedEv.data?.reason) ?? 'foreign_response',
        firstBlockedAtUtc: str(interceptedEv.data?.firstBlockedAtUtc) ?? str(interceptedEv.timestamp),
        pageTitle: str(interceptedEv.data?.pageTitle),
        serverCertIssuer: str(interceptedEv.data?.serverCertIssuer),
      }
    : undefined;
  const backpressureEpisodes = of('ingress_backpressure').length;
  const disk = last('disk_space_low');
  const upload: UploadCoverage = {
    spoolPressure: !!spool,
    poisonedItems,
    blocked,
    ...(intercepted ? { intercepted } : {}),
    backpressureEpisodes,
    diskSpaceLow: !!disk,
  };
  const blockedAt = str(session.blockedAt);
  if (blockedAt) {
    const platformBlock: PlatformBlock = {
      blockedAt,
      blockedUntil: str(session.blockedUntil),
      action: str(session.blockAction),
      cause: str(session.blockCause),
      eventCount: num(session.blockEventCount),
      eventThreshold: num(session.blockEventThreshold),
    };
    upload.platformBlock = platformBlock;
    const by =
      platformBlock.cause === OPERATOR
        ? 'the platform operator'
        : `the platform's event limit${platformBlock.eventCount !== null && platformBlock.eventThreshold !== null ? ` (${platformBlock.eventCount} events, limit ${platformBlock.eventThreshold})` : ''}`;
    const until = platformBlock.blockedUntil ? ` until ${platformBlock.blockedUntil}` : '';
    gaps.push(
      platformBlock.action === KILL
        ? `Monitoring was ended at ${blockedAt} by ${by}: the agent removed itself and the device stays unmonitored${until}, so nothing after that point was observed.`
        : `Uploads were paused at ${blockedAt}${until} by ${by}: no events reached the backend after that point while the pause lasted, so their absence proves nothing.`,
    );
  }
  if (spool) {
    const pending = num(spool.data?.pendingItemCount);
    gaps.push(`Telemetry spool pressure${pending !== null ? ` (${pending} items pending)` : ''}: events reached the backend late; anything after the last upload may still be on the device.`);
  }
  if (poisonedItems > 0) {
    const kinds = [...new Set(poisoned.map((e) => str(e.data?.kind)).filter((x): x is string => !!x))];
    gaps.push(`${poisonedItems} telemetry item(s) were quarantined as poison and never uploaded${kinds.length > 0 ? ` (${kinds.join(', ')})` : ''}; they remain in the spool inside the diagnostics ZIP.`);
  }
  if (rejectedByBackend) {
    gaps.push('Telemetry upload was blocked by a permanent backend rejection at some point; later events reached the backend only once the block cleared.');
  }
  if (intercepted) {
    const issuer = intercepted.serverCertIssuer ? `; the server certificate the agent saw was issued by "${intercepted.serverCertIssuer}"` : '';
    const what =
      intercepted.reason === 'client_certificate_required'
        ? 'the platform answered "Client Certificate Required", so the device certificate did not reach the backend (TLS inspection or a proxy on the network path)'
        : `something on the network path answered instead of the backend${intercepted.pageTitle ? ` (page "${intercepted.pageTitle}")` : ''}, typically a proxy or security gateway`;
    gaps.push(
      `Telemetry uploads were intercepted from ${intercepted.firstBlockedAtUtc ?? 'an unknown time'}: ${what}${issuer}. Events from that period reached the backend only after the path cleared.`,
    );
  }
  if (disk) {
    const free = num(disk.data?.disk_free_gb);
    gaps.push(`System drive ran low on space${free !== null ? ` (${free} GB free)` : ''}: spool and diagnostics writes may have failed.`);
  }

  // ── Diagnostics package ─────────────────────────────────────────────────────
  const uploaded = last('diagnostics_uploaded');
  const failed = last('diagnostics_upload_failed');
  const collecting = last('diagnostics_collecting');
  let diagnostics: DiagnosticsCoverage;
  if (uploaded) {
    diagnostics = { status: 'uploaded' };
    const d = uploaded.data ?? {};
    if (d.truncated !== undefined || d.includedFiles !== undefined) {
      diagnostics.truncated = bool(d.truncated);
      const included = num(d.includedFiles);
      const skipped = num(d.skippedFiles);
      if (included !== null) diagnostics.includedFiles = included;
      if (skipped !== null) diagnostics.skippedFiles = skipped;
      const byReason = countMap(d.skippedByReason);
      const problems = countMap(d.problemsByKind);
      if (byReason) diagnostics.skippedByReason = byReason;
      if (problems) diagnostics.problemsByKind = problems;
      if (diagnostics.truncated) {
        gaps.push(`Diagnostics ZIP is truncated: ${skipped ?? 'some'} file(s) skipped by the packaging caps${byReason ? ` (${fmtCounts(byReason)})` : ''}; the full list is in _TRUNCATED.txt inside the ZIP.`);
      }
      if (problems) {
        gaps.push(`Diagnostics packaging hit problems (${fmtCounts(problems)}): those files are missing from the ZIP; package-manifest.txt names them.`);
      }
    }
  } else if (failed) {
    const errorCode = str(failed.data?.errorCode) ?? 'unknown';
    if (errorCode.startsWith('diagnostics_skipped_')) {
      diagnostics = { status: 'skipped', errorCode };
      gaps.push(`No diagnostics ZIP for this session: collection was skipped by configuration (${errorCode}).`);
    } else {
      diagnostics = { status: 'failed', errorCode };
      gaps.push(`Diagnostics upload failed (${errorCode}): no ZIP is available for this session.`);
    }
  } else {
    diagnostics = { status: 'not_collected' };
    if (collecting) {
      gaps.push('Diagnostics collection started but neither an upload nor a failure was reported: the agent may have died while packaging.');
    }
  }

  // ── Apps without a terminal state ───────────────────────────────────────────
  // The agent's last app_tracking_summary (the shutdown emit) names what was still in flight.
  // Only a terminal session turns that into a gap — while the session is live those apps are
  // simply still installing. Apps that never started are the starved rule's finding, not a gap.
  const apps: AppsCoverage = { stillInstalling: [], stillDownloading: [] };
  if (isTerminalSessionStatus(session.status)) {
    const summary = lastAppTrackingSummary(events);
    apps.stillInstalling = names(summary?.data?.installingNames);
    apps.stillDownloading = names(summary?.data?.downloadingNames);
    const inFlight = (verb: string, list: string[]): void => {
      if (list.length === 0) return;
      gaps.push(
        `${list.length} app(s) still ${verb} when the agent stopped observing (${list.join(', ')}): outcome unknown — not observed to fail, not observed to finish.`,
      );
    };
    inFlight('installing', apps.stillInstalling);
    inFlight('downloading', apps.stillDownloading);
  }

  // ── Download progress reported less often ───────────────────────────────────
  // Long downloads: from a session-wide threshold on the agent sends download_progress less often
  // per app (one download_progress_throttled per stage). Sparse ticks after that are by design.
  const throttled = of('download_progress_throttled');
  if (throttled.length > 0) {
    const highest = throttled.reduce((a, b) => ((num(b.data?.stage) ?? 0) > (num(a.data?.stage) ?? 0) ? b : a));
    const interval = num(highest.data?.intervalSeconds);
    const live = num(highest.data?.liveStartSeconds);
    gaps.push(
      `Download progress was reported less often from ${str(throttled[0].timestamp) ?? 'an unknown time'} on (long downloads, kept below the event limit)` +
        `${interval !== null ? `: at most every ${interval} s per app` : ''}` +
        `${live !== null ? `, each download's first ${live} s still every 3 s` : ''}` +
        '. Sparse download_progress after that point is by design, not missing data.',
    );
  }

  // ── Scripts without a terminal state ────────────────────────────────────────
  // The agent has no shutdown summary for scripts, so the stream itself is the evidence — the
  // same rule as the web panel's running placeholder: a script_started with no
  // script_completed/script_failed for the same policy (and type) at or after it.
  const scripts: ScriptsCoverage = { stillRunning: [] };
  if (isTerminalSessionStatus(session.status)) {
    const identity = (e: Ev): { key: string; policyId: string; scriptType: string } | null => {
      const policyId = str(e.data?.policyId) ?? str(e.data?.policy_id);
      if (!policyId) return null;
      const scriptType = str(e.data?.scriptType) ?? str(e.data?.script_type) ?? 'platform';
      return { key: `${policyId}-${scriptType}`, policyId, scriptType };
    };
    const finalsByKey = new Map<string, number[]>();
    for (const e of [...of('script_completed'), ...of('script_failed')]) {
      const id = identity(e);
      const t = ms(e.timestamp);
      if (!id || t === null) continue;
      const list = finalsByKey.get(id.key);
      if (list) list.push(t);
      else finalsByKey.set(id.key, [t]);
    }
    const listed = new Set<string>();
    for (const e of of('script_started')) {
      const id = identity(e);
      const t = ms(e.timestamp);
      if (!id || t === null || listed.has(id.key)) continue;
      if ((finalsByKey.get(id.key) ?? []).some((f) => f >= t)) continue;
      listed.add(id.key);
      scripts.stillRunning.push({ policyId: id.policyId, scriptType: id.scriptType });
    }
    if (scripts.stillRunning.length > 0) {
      const names = scripts.stillRunning.map((s) => `${s.scriptType} ${s.policyId}`).join(', ');
      gaps.push(
        `${scripts.stillRunning.length} script(s) still running when the agent stopped observing (${names}): outcome unknown — not observed to fail, not observed to finish.`,
      );
    }
  }

  // ── Device clock steps ──────────────────────────────────────────────────────
  // A step of 5 minutes or more is what makes a timeline look broken; each line says which
  // times around it are off. Not a gap: nothing went unobserved.
  const steps = of('system_clock_changed').flatMap((e) => {
    const deltaMs = num(e.data?.timeDeltaMs);
    return deltaMs !== null && Math.abs(deltaMs) >= CLOCK_STEP_MIN_MS ? [{ e, deltaMs }] : [];
  });
  const clockSteps = steps.slice(0, CLOCK_STEP_LINES).map(({ e, deltaMs }) => clockStepLine(e, deltaMs));
  if (steps.length > CLOCK_STEP_LINES) {
    clockSteps.push(
      `${steps.length - CLOCK_STEP_LINES} more clock step(s) of 5 minutes or more: query_events(mode="timeline", sessionId, eventType="system_clock_changed").`,
    );
  }

  return {
    window: {
      observedFrom,
      sessionStartedAt,
      startedAtBackdatedSeconds,
      agentStarts: starts.length,
      previousExitTypes,
      ...(registrationRetries.length > 0 ? { registrationRetries } : {}),
      lateStart,
      historicReplaySuppressed,
    },
    imeTracker,
    collectors,
    upload,
    diagnostics,
    apps,
    scripts,
    ...(clockSteps.length > 0 ? { clockSteps } : {}),
    gaps,
  };
}
