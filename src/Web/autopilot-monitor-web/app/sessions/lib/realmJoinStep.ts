import type { EnrollmentEvent, RealmJoinAttribution, SessionTimeBreakdown } from "@/lib/generated/wire-types.generated";
import { SHARED_MANIFEST } from "@/lib/generated/shared-manifests.generated";
import { parseUtcMs } from "@/lib/osUpdateLive";
import { isTerminalStatus } from "@/lib/sessionStatus";

/**
 * RealmJoin as its own step of Enrollment Progress, in sessions where the agent found RealmJoin.
 * The step is the time after everything else is done in which only RealmJoin keeps the session
 * open. A finished session takes how the step ended and its minutes from the time attribution
 * (`breakdown.realmJoin`), so the step and the lane below it show the same numbers. A running
 * session, and one whose time attribution predates RealmJoin's segments, reads the events the way
 * the backend reads them:
 *
 * - rest: the first `completion_waiting` whose missing prerequisites are RealmJoin alone;
 * - start: the first RealmJoin deployment phase from 100 on (`realmjoin_phase_changed`, or
 *   `realmjoin_detected` after an agent restart);
 * - end: the first `realmjoin_resolved`, `realmjoin_first_deployment_incomplete` or
 *   `realmjoin_timeout` at or after the rest; an earlier one ended a wait that was armed again.
 *
 * What RealmJoin does before the rest runs beside Intune and stays in the phases.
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

/** How RealmJoin's step ended (backend `RealmJoinOutcomes`); "unknown": the session ended first. */
export type RealmJoinOutcome = (typeof SHARED_MANIFEST.realmJoinOutcomes)[number];

const OUTCOMES: ReadonlySet<string> = new Set(SHARED_MANIFEST.realmJoinOutcomes);

export interface RealmJoinFacts {
  /** Everything else was done and only RealmJoin held the session. */
  restMs: number | null;
  /** RealmJoin's own deployment began. */
  startMs: number | null;
  /** RealmJoin finished, left its first deployment, or the agent stopped waiting. */
  endMs: number | null;
  /** How the step ended by its end event; null without one. */
  outcome: Exclude<RealmJoinOutcome, "unknown"> | null;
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

function earliest(current: number | null, ms: number | null): number | null {
  if (ms === null) return current;
  return current === null || ms < current ? ms : current;
}

/** RealmJoin's facts from the session's events, or null when the agent did not find RealmJoin. */
export function deriveRealmJoinFacts(events: readonly RealmJoinEvent[]): RealmJoinFacts | null {
  const relevant = events.filter((e) => READ_EVENTS.has(e.eventType)).sort((a, b) => a.sequence - b.sequence);
  if (!relevant.some((e) => e.eventType === EVENT.detected)) return null;

  let restMs: number | null = null;
  let startMs: number | null = null;
  const ends: { ms: number; event: RealmJoinEvent }[] = [];
  const started = new Map<string, RealmJoinEvent>();
  const done = new Set<string>();

  for (const e of relevant) {
    const ms = parseUtcMs(e.timestamp);
    switch (e.eventType) {
      case EVENT.completionWaiting: {
        const missing = (dataText(e, "missingPrerequisites") ?? "").split(",").map((p) => p.trim()).filter(Boolean);
        if (missing.length === 1 && missing[0] === REALMJOIN_PREREQUISITE) restMs = earliest(restMs, ms);
        break;
      }
      case EVENT.detected:
      case EVENT.phaseChanged:
        if ((dataNumber(e, "deploymentPhase") ?? -1) >= FIRST_DEPLOYMENT_PHASE) startMs = earliest(startMs, ms);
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
        if (ms !== null) ends.push({ ms, event: e });
        break;
    }
  }

  let end: { ms: number; event: RealmJoinEvent } | null = null;
  for (const candidate of ends) {
    if (restMs !== null && candidate.ms < restMs) continue;
    if (end === null || candidate.ms < end.ms) end = candidate;
  }

  let outcome: RealmJoinFacts["outcome"] = null;
  if (end?.event.eventType === EVENT.resolved) outcome = "completed";
  else if (end?.event.eventType === EVENT.firstDeploymentIncomplete) outcome = "first_deployment_incomplete";
  else if (end) outcome = startMs !== null && startMs < end.ms ? "timed_out" : "not_started";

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

/** What the step shows: not reached, waiting for RealmJoin, RealmJoin installing, or how it ended. */
export type RealmJoinStepState = "pending" | "waiting" | "running" | RealmJoinOutcome;

export interface RealmJoinStep {
  state: RealmJoinStepState;
  /** When everything else was done: no phase before the step runs past this moment. */
  beginMs: number | null;
  /** RealmJoin's own time in the step, seconds. */
  runSeconds: number | null;
  /** The wait before RealmJoin began, or until the agent stopped waiting when it never did, seconds. */
  waitSeconds: number | null;
  /** Under the circle while the step runs: "Waiting to start", "11 done · Notepad++". */
  activity: string | null;
}

function stepState(facts: RealmJoinFacts, sessionStatus: string | undefined, reported: RealmJoinAttribution | null, beginMs: number | null): RealmJoinStepState {
  // A sealed pre-provisioning session waits for its user part; a failed one ended before the step.
  if (sessionStatus === "Pending" || (sessionStatus === "Failed" && beginMs === null)) return "pending";
  if (reported) {
    const outcome = OUTCOMES.has(reported.outcome) ? (reported.outcome as RealmJoinOutcome) : "unknown";
    return outcome === "unknown" && beginMs === null ? "pending" : outcome;
  }
  if (facts.outcome) return facts.outcome;
  if (beginMs === null) return "pending";
  if (isTerminalStatus(sessionStatus)) return "unknown";
  return facts.startMs !== null ? "running" : "waiting";
}

/** The step's minutes from the events: none before the rest or without an end. */
function eventSeconds({ restMs, startMs, endMs }: RealmJoinFacts): { run: number | null; wait: number | null } {
  if (restMs === null || endMs === null) return { run: null, wait: null };
  // RealmJoin that began before the rest ran beside Intune: no wait, and its time counts from the rest.
  const waitEndMs = startMs === null ? endMs : Math.min(startMs, endMs);
  const wait = startMs !== null && startMs <= restMs ? 0 : waitEndMs - restMs;
  const run = startMs === null ? 0 : endMs - Math.max(startMs, restMs);
  return { run: Math.max(0, run) / 1000, wait: Math.max(0, wait) / 1000 };
}

function activityText(facts: RealmJoinFacts): string | null {
  const doneText = facts.packagesDone > 0 ? `${facts.packagesDone} done` : null;
  if (facts.currentPackage) return doneText ? `${doneText} · ${facts.currentPackage}` : `Installing ${facts.currentPackage}`;
  return doneText;
}

/** The RealmJoin step of a session; `breakdown` is the session's time attribution, null while it runs. */
export function realmJoinStep(facts: RealmJoinFacts, sessionStatus: string | undefined, breakdown: SessionTimeBreakdown | null): RealmJoinStep {
  const reported = breakdown?.realmJoin ?? null;
  const beginMs = reported ? parseUtcMs(reported.everythingElseDoneUtc) : facts.restMs;
  const state = stepState(facts, sessionStatus, reported, beginMs);
  // Without the rest nothing waited for RealmJoin: its time lies in the phases.
  const seconds = !reported ? eventSeconds(facts)
    : beginMs === null ? { run: null, wait: null }
    : { run: reported.runSeconds, wait: reported.waitSeconds };
  return {
    state,
    beginMs,
    runSeconds: seconds.run,
    waitSeconds: seconds.wait,
    activity: state === "running" ? activityText(facts) : state === "waiting" ? "Waiting to start" : null,
  };
}

// ── The line under Enrollment Progress ──────────────────────────────────────

export interface RealmJoinHintText {
  /** "live" while the session waits for RealmJoin or RealmJoin installs; "attention" once it did not start or finish. */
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
 * once RealmJoin did not start, did not finish or did not complete its first deployment.
 */
export function realmJoinHintText(facts: RealmJoinFacts, step: RealmJoinStep, sessionStatus: string | undefined, nowMs: number): RealmJoinHintText | null {
  switch (step.state) {
    case "not_started":
      return {
        tone: "attention",
        phrase: "RealmJoin did not start",
        // Without a wait the limit ran out before everything else was done: it held nothing up.
        detail: step.waitSeconds
          ? "It was found on this device. The agent waited up to 60 minutes after finding it, then closed the session."
          : "The agent's 60-minute limit for it ran out while the enrollment was still running.",
      };
    case "timed_out":
      return { tone: "attention", phrase: "RealmJoin did not finish", detail: "The agent stopped waiting for it." };
    case "first_deployment_incomplete":
      return { tone: "attention", phrase: "RealmJoin did not complete its first deployment", detail: "It moved on to its regular deployment." };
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
