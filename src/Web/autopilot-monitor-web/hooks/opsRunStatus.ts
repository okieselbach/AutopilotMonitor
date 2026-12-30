/**
 * Status of a background run that reports through ops events (the trigger answers 202, there is no job row). Free of
 * React so it is tested without a DOM: useOpsRunStatus loads the events, this decides what they mean.
 */
import type { OpsEventEntry } from "@/lib/generated/wire-types.generated";
import { parseUtcMs } from "@/lib/osUpdateLive";

/** The ops event types that make up one background run's lifecycle, and how long one run can last. */
export interface OpsRunLifecycle {
  category: string;
  started: string;
  completed: string;
  failed: string;
  /**
   * How long a Started without a terminal event counts as active: the run's upper bound plus a margin. A run the host
   * stopped (deploy, restart, timeout) writes no terminal event; past this age its Started counts as interrupted.
   */
  maxActiveMs: number;
  /** Only for a run that can have several parts, each with its own Started and Completed. */
  parts?: {
    /** Whether a Completed (its details) announces another part. */
    continues: (details: string | null | undefined) => boolean;
    /** How long the next part may take to start; past this the run counts as interrupted between two parts. */
    maxGapMs: number;
  };
}

export type OpsRunStatus =
  | { kind: "loading" }
  | { kind: "active"; since: string; triggeredBy: string; part: number }
  | { kind: "interrupted"; since: string; triggeredBy: string; part: number }
  | { kind: "failed"; at: string; message: string }
  | { kind: "completed"; at: string; details: string | null }
  | { kind: "none" }; // no lifecycle events in the window

export function parseOpsDetails<T>(raw: string | null | undefined): T {
  if (!raw) return {} as T;
  try {
    return JSON.parse(raw) as T;
  } catch {
    return {} as T;
  }
}

/**
 * The latest Started newer than the latest terminal event (Completed/Failed) is a run without an end: active while it
 * is younger than `lifecycle.maxActiveMs`, interrupted after that. A Completed that announces another part has not
 * ended the run either. Otherwise the latest terminal event is the last run's outcome. `nowMs` is the time the events
 * were loaded.
 */
export function deriveOpsRunStatus(events: readonly OpsEventEntry[], lifecycle: OpsRunLifecycle, nowMs: number): OpsRunStatus {
  // Backend returns newest-first; keep it defensive anyway.
  const sorted = [...events].sort((a, b) => (a.timestamp < b.timestamp ? 1 : -1));
  const started = sorted.find((e) => e.eventType === lifecycle.started);
  const terminal = sorted.find((e) => e.eventType === lifecycle.completed || e.eventType === lifecycle.failed);

  // `last` is the event the run was last heard from, `maxQuietMs` how long it may stay quiet after it.
  const unfinished = (last: OpsEventEntry, maxQuietMs: number): OpsRunStatus => {
    const { triggeredBy = "unknown", part = 1 } = parseOpsDetails<{ triggeredBy?: string; part?: number }>(started?.details);
    // An unreadable timestamp cannot age out: the run stays active, as it did before the cap.
    const lastMs = parseUtcMs(last.timestamp);
    const kind = lastMs !== null && nowMs - lastMs > maxQuietMs ? "interrupted" : "active";
    return { kind, since: (started ?? last).timestamp, triggeredBy, part };
  };

  if (started && (!terminal || started.timestamp > terminal.timestamp)) return unfinished(started, lifecycle.maxActiveMs);
  if (terminal?.eventType === lifecycle.completed && lifecycle.parts?.continues(terminal.details)) {
    return unfinished(terminal, lifecycle.parts.maxGapMs);
  }

  if (!terminal) return { kind: "none" };
  return terminal.eventType === lifecycle.failed
    ? { kind: "failed", at: terminal.timestamp, message: terminal.message }
    : { kind: "completed", at: terminal.timestamp, details: terminal.details ?? null };
}
