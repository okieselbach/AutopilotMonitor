import { describe, expect, it } from "vitest";
import type { OpsEventEntry } from "@/lib/generated/wire-types.generated";
import { deriveOpsRunStatus, parseOpsDetails, type OpsRunLifecycle } from "../opsRunStatus";

/**
 * The pure core of useOpsRunStatus (the session-cleanup banner): a Started without a terminal event is an active run
 * only while it is younger than the run's upper bound; a run the host stopped writes no end and must not keep
 * "Run now" away forever (B-s9v).
 */

const CAP_MS = 65 * 60_000;
const LIFECYCLE: OpsRunLifecycle = {
  category: "Maintenance",
  started: "RunStarted",
  completed: "RunCompleted",
  failed: "RunFailed",
  maxActiveMs: CAP_MS,
};
const NOW = Date.parse("2026-12-02T12:00:00Z");

let seq = 0;
function event(eventType: string, minutesAgo: number, over: Partial<OpsEventEntry> = {}): OpsEventEntry {
  seq += 1;
  return {
    id: `e${seq}`,
    category: "Maintenance",
    eventType,
    severity: "Info",
    message: `${eventType} message`,
    timestamp: new Date(NOW - minutesAgo * 60_000).toISOString(),
    ...over,
  };
}

const startedBy = (minutesAgo: number, triggeredBy = "ops@example.com") =>
  event("RunStarted", minutesAgo, { details: JSON.stringify({ triggeredBy }) });

describe("deriveOpsRunStatus", () => {
  it("reads a fresh Started without an end as the active run", () => {
    const started = startedBy(10);
    expect(deriveOpsRunStatus([started], LIFECYCLE, NOW)).toEqual({
      kind: "active",
      since: started.timestamp,
      triggeredBy: "ops@example.com",
      part: 1,
    });
  });

  it("reads a Started older than the run's upper bound as interrupted, not active", () => {
    const started = startedBy(70, "Timer");
    expect(deriveOpsRunStatus([started, event("RunCompleted", 800)], LIFECYCLE, NOW)).toEqual({
      kind: "interrupted",
      since: started.timestamp,
      triggeredBy: "Timer",
      part: 1,
    });
  });

  it("keeps the run active up to the cap itself", () => {
    expect(deriveOpsRunStatus([startedBy(CAP_MS / 60_000)], LIFECYCLE, NOW).kind).toBe("active");
    expect(deriveOpsRunStatus([startedBy(CAP_MS / 60_000 + 1)], LIFECYCLE, NOW).kind).toBe("interrupted");
  });

  it("reads a Started without a zone as UTC, as the backend writes it", () => {
    const started = event("RunStarted", 0, { timestamp: "2026-12-02T10:50:00" });
    expect(deriveOpsRunStatus([started], LIFECYCLE, NOW).kind).toBe("interrupted");
  });

  it("keeps a Started with an unreadable timestamp active (it cannot age out)", () => {
    expect(deriveOpsRunStatus([event("RunStarted", 0, { timestamp: "not a time" })], LIFECYCLE, NOW).kind).toBe("active");
  });

  it("reports the latest terminal event once a run ended, whatever order the events come in", () => {
    const completed = event("RunCompleted", 5, { details: JSON.stringify({ durationMs: 1000 }) });
    expect(deriveOpsRunStatus([startedBy(20), completed, event("RunFailed", 300)], LIFECYCLE, NOW)).toEqual({
      kind: "completed",
      at: completed.timestamp,
      details: completed.details,
    });

    const failed = event("RunFailed", 5);
    expect(deriveOpsRunStatus([event("RunCompleted", 300), failed, startedBy(20)], LIFECYCLE, NOW)).toEqual({
      kind: "failed",
      at: failed.timestamp,
      message: "RunFailed message",
    });
  });

  it("names nobody when the Started carries no triggeredBy, and nothing without events", () => {
    expect(deriveOpsRunStatus([event("RunStarted", 1)], LIFECYCLE, NOW)).toMatchObject({ kind: "active", triggeredBy: "unknown" });
    expect(deriveOpsRunStatus([], LIFECYCLE, NOW)).toEqual({ kind: "none" });
    expect(deriveOpsRunStatus([event("RunCompleted", 1)], LIFECYCLE, NOW)).toEqual({
      kind: "completed",
      at: new Date(NOW - 60_000).toISOString(),
      details: null,
    });
  });
});

describe("deriveOpsRunStatus for a run with several parts", () => {
  const PARTS: OpsRunLifecycle = {
    ...LIFECYCLE,
    parts: { continues: (details) => parseOpsDetails<{ next?: string }>(details).next != null, maxGapMs: 10 * 60_000 },
  };
  const startedPart = (minutesAgo: number, part: number) =>
    event("RunStarted", minutesAgo, { details: JSON.stringify({ triggeredBy: "Timer", part }) });
  const handedOver = (minutesAgo: number) => event("RunCompleted", minutesAgo, { details: JSON.stringify({ next: "tenant" }) });

  it("stays active between two parts, and names the part once the next one runs", () => {
    const first = startedPart(21, 1);
    expect(deriveOpsRunStatus([first, handedOver(1)], PARTS, NOW)).toEqual({
      kind: "active",
      since: first.timestamp,
      triggeredBy: "Timer",
      part: 1,
    });

    const second = startedPart(2, 2);
    expect(deriveOpsRunStatus([first, handedOver(4), second], PARTS, NOW)).toEqual({
      kind: "active",
      since: second.timestamp,
      triggeredBy: "Timer",
      part: 2,
    });
  });

  it("reads a next part that never started as interrupted", () => {
    expect(deriveOpsRunStatus([startedPart(31, 1), handedOver(11)], PARTS, NOW).kind).toBe("interrupted");
  });

  it("ends with the part that announces no other", () => {
    const last = event("RunCompleted", 1, { details: JSON.stringify({ part: 2 }) });
    expect(deriveOpsRunStatus([startedPart(31, 1), handedOver(11), startedPart(9, 2), last], PARTS, NOW)).toEqual({
      kind: "completed",
      at: last.timestamp,
      details: last.details,
    });
  });
});

describe("parseOpsDetails", () => {
  it("parses the details JSON and falls back to an empty object", () => {
    expect(parseOpsDetails<{ a?: number }>('{"a":1}')).toEqual({ a: 1 });
    expect(parseOpsDetails<{ a?: number }>("{broken")).toEqual({});
    expect(parseOpsDetails<{ a?: number }>(null)).toEqual({});
    expect(parseOpsDetails<{ a?: number }>(undefined)).toEqual({});
  });
});
