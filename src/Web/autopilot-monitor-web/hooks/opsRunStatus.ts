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
}

export type OpsRunStatus =
  | { kind: "loading" }
  | { kind: "active"; since: string; triggeredBy: string }
  | { kind: "interrupted"; since: string; triggeredBy: string }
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
 * is younger than `lifecycle.maxActiveMs`, interrupted after that. Otherwise the latest terminal event is the last
 * run's outcome. `nowMs` is the time the events were loaded.
 */
export function deriveOpsRunStatus(events: readonly OpsEventEntry[], lifecycle: OpsRunLifecycle, nowMs: number): OpsRunStatus {
  // Backend returns newest-first; keep it defensive anyway.
  const sorted = [...events].sort((a, b) => (a.timestamp < b.timestamp ? 1 : -1));
  const started = sorted.find((e) => e.eventType === lifecycle.started);
  const terminal = sorted.find((e) => e.eventType === lifecycle.completed || e.eventType === lifecycle.failed);

  if (started && (!terminal || started.timestamp > terminal.timestamp)) {
    const triggeredBy = parseOpsDetails<{ triggeredBy?: string }>(started.details).triggeredBy ?? "unknown";
    // An unreadable timestamp cannot age out: the run stays active, as it did before the cap.
    const startedMs = parseUtcMs(started.timestamp);
    const interrupted = startedMs !== null && nowMs - startedMs > lifecycle.maxActiveMs;
    return interrupted
      ? { kind: "interrupted", since: started.timestamp, triggeredBy }
      : { kind: "active", since: started.timestamp, triggeredBy };
  }

  if (!terminal) return { kind: "none" };
  return terminal.eventType === lifecycle.failed
    ? { kind: "failed", at: terminal.timestamp, message: terminal.message }
    : { kind: "completed", at: terminal.timestamp, details: terminal.details ?? null };
}
