import type { EnrollmentEvent, SessionTimeBreakdown } from "@/lib/generated/wire-types.generated";
import { SHARED_MANIFEST } from "@/lib/generated/shared-manifests.generated";
import { parseUtcMs } from "@/lib/osUpdateLive";
import { isTerminalStatus } from "@/lib/sessionStatus";
import { REALMJOIN_SEGMENT, WAITING_FOR_REALMJOIN_SEGMENT } from "@/components/timeAttributionSegments";

/**
 * RealmJoin as its own step of Enrollment Progress, in sessions where the agent found RealmJoin.
 * The step is the time after Windows setup is done in which only RealmJoin keeps the session open,
 * read the way the backend time attribution (v6) reads it:
 *
 * - rest: the first `completion_waiting` whose missing prerequisites are RealmJoin alone;
 * - start: the first RealmJoin deployment phase from 100 on (`realmjoin_phase_changed`, or
 *   `realmjoin_detected` after an agent restart);
 * - end: `realmjoin_resolved`, `realmjoin_first_deployment_incomplete` or `realmjoin_timeout`.
 *
 * What RealmJoin does before the rest runs beside Intune and stays in the phases. A finished
 * session takes its minutes from the time-attribution segments when they exist, so the step and
 * the lane below it show the same numbers.
 */

type EventTypeName = (typeof SHARED_MANIFEST.eventTypes)[number];

const EVENT = {
  detected: "realmjoin_detected",
  phaseChanged: "realmjoin_phase_changed",
  packageStarted: "realmjoin_package_started",
  packageCompleted: "realmjoin_package_completed",
  resolved: "realmjoin_resolved",
  firstDeploymentIncomplete: "realmjoin_first_deployment_incomplete",
  timeout: "realmjoin_timeout",
  completionWaiting: "completion_waiting",
} as const satisfies Record<string, EventTypeName>;

const READ_EVENTS: ReadonlySet<string> = new Set(Object.values(EVENT));

/** The prerequisite RealmJoin holds while it has not finished (backend `CompletionPrerequisites`). */
const REALMJOIN_PREREQUISITE = "realmjoin_resolution" satisfies (typeof SHARED_MANIFEST.diagnosis.prerequisites)[number];

/** RealmJoin's first deployment phase: from here on RealmJoin itself runs (100/101 first deployment, 110 done, 200/210 regular). */
const FIRST_DEPLOYMENT_PHASE = 100;

/** How RealmJoin's step ended; null while it has not. */
export type RealmJoinOutcome = "completed" | "aborted" | "timed_out_after_start" | "not_started";

export interface RealmJoinFacts {
  /** Windows setup was done and only RealmJoin held the session. */
  restMs: number | null;
  /** RealmJoin's own deployment began. */
  startMs: number | null;
  /** RealmJoin finished, left its first deployment, or the agent stopped waiting. */
  endMs: number | null;
  outcome: RealmJoinOutcome | null;
  /** Packages RealmJoin finished in this session. */
  packagesDone: number;
  /** The package RealmJoin works on: the latest one started and not finished. */
  currentPackage: string | null;
}

/** The event fields the derivation reads. */
export type RealmJoinEvent = Pick<EnrollmentEvent, "eventType" | "timestamp" | "sequence" | "data">;

function dataText(event: RealmJoinEvent, key: string): string | null {
  const value = event.data?.[key];
  if (value == null) return null;
  return Array.isArray(value) ? value.join(",") : String(value);
}

function dataNumber(event: RealmJoinEvent, key: string): number | null {
  const text = dataText(event, key);
  if (text === null || text.trim() === "") return null;
  const n = Number(text);
  return Number.isFinite(n) ? n : null;
}

function packageKey(event: RealmJoinEvent): string | null {
  const id = dataText(event, "packageId");
  return id ? `${dataText(event, "scope") ?? ""}|${id}` : null;
}

/** RealmJoin's facts from the session's events, or null when the agent did not find RealmJoin. */
export function deriveRealmJoinFacts(events: readonly RealmJoinEvent[]): RealmJoinFacts | null {
  const relevant = events.filter((e) => READ_EVENTS.has(e.eventType)).sort((a, b) => a.sequence - b.sequence);
  if (!relevant.some((e) => e.eventType === EVENT.detected)) return null;

  let restMs: number | null = null;
  let startMs: number | null = null;
  let end: { ms: number | null; event: RealmJoinEvent } | null = null;
  const started = new Map<string, RealmJoinEvent>();
  const done = new Set<string>();

  for (const e of relevant) {
    const ms = parseUtcMs(e.timestamp);
    switch (e.eventType) {
      case EVENT.completionWaiting: {
        const missing = (dataText(e, "missingPrerequisites") ?? "").split(",").map((p) => p.trim()).filter(Boolean);
        if (restMs === null && missing.length === 1 && missing[0] === REALMJOIN_PREREQUISITE) restMs = ms;
        break;
      }
      case EVENT.detected:
      case EVENT.phaseChanged:
        if (startMs === null && (dataNumber(e, "deploymentPhase") ?? -1) >= FIRST_DEPLOYMENT_PHASE) startMs = ms;
        break;
      case EVENT.packageStarted: {
        const key = packageKey(e);
        if (key) started.set(key, e);
        break;
      }
      case EVENT.packageCompleted: {
        const key = packageKey(e);
        if (key) done.add(key);
        break;
      }
      case EVENT.resolved:
      case EVENT.firstDeploymentIncomplete:
      case EVENT.timeout:
        if (end === null) end = { ms, event: e };
        break;
    }
  }

  let outcome: RealmJoinOutcome | null = null;
  if (end?.event.eventType === EVENT.resolved) outcome = "completed";
  else if (end?.event.eventType === EVENT.firstDeploymentIncomplete) outcome = "aborted";
  else if (end) {
    // An agent restart can hide the phase change; the timeout names the last phase it saw.
    const ran = startMs !== null || (dataNumber(end.event, "lastSeenPhase") ?? -1) >= FIRST_DEPLOYMENT_PHASE;
    outcome = ran ? "timed_out_after_start" : "not_started";
  }

  let current: RealmJoinEvent | null = null;
  for (const [key, e] of started) {
    if (!done.has(key) && (current === null || e.sequence > current.sequence)) current = e;
  }

  return {
    restMs,
    startMs,
    endMs: end?.ms ?? null,
    outcome,
    packagesDone: done.size,
    currentPackage: current ? (dataText(current, "displayName") || dataText(current, "packageId")) : null,
  };
}

/** What the step shows: not reached, waiting for RealmJoin, RealmJoin installing, done, did not start, or stopped after it began. */
export type RealmJoinStepState = "pending" | "waiting" | "running" | "done" | "not_started" | "stopped";

export interface RealmJoinStep {
  state: RealmJoinStepState;
  /** When the step began: no phase before it runs past this moment. */
  beginMs: number | null;
  /** RealmJoin's own time in the step, seconds. */
  runSeconds: number | null;
  /** The wait before RealmJoin began, or until the agent stopped waiting when it never did, seconds. */
  waitSeconds: number | null;
  /** While RealmJoin installs: "Installing Notepad++ · 11 done". */
  activity: string | null;
}

function stepState(facts: RealmJoinFacts, sessionStatus: string | undefined): RealmJoinStepState {
  switch (facts.outcome) {
    case "completed":
    case "aborted":
      return "done";
    case "not_started":
      return "not_started";
    case "timed_out_after_start":
      return "stopped";
  }
  if (sessionStatus === "Succeeded") return "done";
  if (sessionStatus === "Failed" || sessionStatus === "Pending" || facts.restMs === null) return "pending";
  return facts.startMs !== null ? "running" : "waiting";
}

function segmentSeconds(breakdown: SessionTimeBreakdown, key: string): number {
  return (breakdown.segments ?? []).filter((s) => s.segmentKey === key).reduce((sum, s) => sum + s.seconds, 0);
}

/** The step's minutes: from the time attribution when it has the step's segments, otherwise from the events. */
function stepSeconds(facts: RealmJoinFacts, breakdown: SessionTimeBreakdown | null): { run: number | null; wait: number | null } {
  if (breakdown && (breakdown.segments ?? []).some((s) => s.segmentKey === REALMJOIN_SEGMENT || s.segmentKey === WAITING_FOR_REALMJOIN_SEGMENT)) {
    return { run: segmentSeconds(breakdown, REALMJOIN_SEGMENT), wait: segmentSeconds(breakdown, WAITING_FOR_REALMJOIN_SEGMENT) };
  }
  const { restMs, startMs, endMs } = facts;
  if (restMs === null || endMs === null) return { run: null, wait: null };
  // RealmJoin that began before the rest ran beside Intune: no wait, and its time counts from the rest.
  const waitEndMs = startMs === null ? endMs : Math.min(startMs, endMs);
  const wait = startMs !== null && startMs <= restMs ? 0 : waitEndMs - restMs;
  const run = startMs === null ? 0 : endMs - Math.max(startMs, restMs);
  return { run: Math.max(0, run) / 1000, wait: Math.max(0, wait) / 1000 };
}

function activityText(facts: RealmJoinFacts): string | null {
  const doneText = facts.packagesDone > 0 ? `${facts.packagesDone} done` : null;
  if (facts.currentPackage) return doneText ? `Installing ${facts.currentPackage} · ${doneText}` : `Installing ${facts.currentPackage}`;
  return doneText;
}

/** The RealmJoin step of a session; `breakdown` is the session's time attribution, null while it runs. */
export function realmJoinStep(facts: RealmJoinFacts, sessionStatus: string | undefined, breakdown: SessionTimeBreakdown | null): RealmJoinStep {
  const state = stepState(facts, sessionStatus);
  const seconds = stepSeconds(facts, breakdown);
  return {
    state,
    beginMs: facts.restMs,
    runSeconds: seconds.run,
    waitSeconds: seconds.wait,
    activity: state === "running" ? activityText(facts) : null,
  };
}

// ── The line under Enrollment Progress ──────────────────────────────────────

export interface RealmJoinHintText {
  /** "live" while the session waits for RealmJoin or RealmJoin installs; "attention" once it did not start. */
  tone: "live" | "attention";
  /** What is happening — announced when it changes, so it carries no clock. */
  phrase: string;
  detail: string;
}

/** Whole minutes in a sentence: "<1 min", "4 min", "75 min". */
function minutesText(ms: number): string {
  const minutes = Math.floor(Math.max(0, ms) / 60_000);
  return minutes < 1 ? "<1 min" : `${minutes} min`;
}

/**
 * The line below the steps at `nowMs` (the device clock: the later of the browser clock and the
 * device's last report), or null: while the session waits for RealmJoin or RealmJoin installs, and
 * once RealmJoin did not start.
 */
export function realmJoinHintText(facts: RealmJoinFacts, step: RealmJoinStep, sessionStatus: string | undefined, nowMs: number): RealmJoinHintText | null {
  if (step.state === "not_started") {
    return {
      tone: "attention",
      phrase: "RealmJoin did not start",
      detail: "It was found on this device. The agent waited for it until its 60-minute limit, then closed the session.",
    };
  }
  if (isTerminalStatus(sessionStatus)) return null;
  if (step.state === "waiting" && facts.restMs !== null) {
    return { tone: "live", phrase: "Waiting for RealmJoin to start", detail: `Windows setup is done · waiting for ${minutesText(nowMs - facts.restMs)}` };
  }
  if (step.state === "running" && facts.startMs !== null) {
    const detail = [
      facts.packagesDone > 0 ? `${facts.packagesDone} done` : null,
      facts.currentPackage ? `current: ${facts.currentPackage}` : null,
      `running for ${minutesText(nowMs - facts.startMs)}`,
    ].filter(Boolean).join(" · ");
    return { tone: "live", phrase: "RealmJoin is installing packages", detail };
  }
  return null;
}
