import { describe, expect, it } from "vitest";
import type { RealmJoinAttribution, SessionTimeBreakdown, TimeAttributionSpan } from "@/lib/generated/wire-types.generated";
import { deriveRealmJoinFacts, realmJoinHintText, realmJoinStep, type RealmJoinEvent } from "../realmJoinStep";

const T0 = Date.parse("2026-11-02T09:00:00Z");
const at = (minutes: number, seconds = 0) => T0 + (minutes * 60 + seconds) * 1000;

let sequence = 0;
function ev(eventType: string, ms: number, data: Record<string, unknown> = {}): RealmJoinEvent {
  sequence += 1;
  return { eventType, timestamp: new Date(ms).toISOString(), sequence, data };
}

const detected = (ms: number, deploymentPhase = "0") => ev("realmjoin_detected", ms, { deploymentPhase, registryKey: "HKLM" });
const waiting = (ms: number, missing: string) => ev("completion_waiting", ms, { missingPrerequisites: missing, trigger: "t", stage: "s" });
const phase = (ms: number, deploymentPhase: string) => ev("realmjoin_phase_changed", ms, { deploymentPhase, deploymentPhaseName: "x", previousPhase: "0", previousPhaseName: "y" });
const started = (ms: number, packageId: string, displayName = "", scope = "machine") => ev("realmjoin_package_started", ms, { packageId, displayName, scope });
const completed = (ms: number, packageId: string, scope = "machine") => ev("realmjoin_package_completed", ms, { packageId, displayName: "", scope, success: "true" });

/** Windows setup done at 39:49, RealmJoin begins 11m 23s later and finishes after 38m 58s. */
function waitThenRun(): RealmJoinEvent[] {
  const events = [
    detected(at(24)),
    waiting(at(25), "account_setup_provisioning_complete,hello_resolution,realmjoin_resolution"),
    waiting(at(39, 49), "realmjoin_resolution"),
    phase(at(51, 12), "101"),
  ];
  for (let i = 1; i <= 11; i++) events.push(started(at(52 + i), `pkg-${i}`), completed(at(52 + i, 30), `pkg-${i}`));
  events.push(started(at(64), "pkg-notepad", "Notepad++"));
  return events;
}

const iso = (ms: number) => new Date(ms).toISOString();

function breakdown(spans: Pick<TimeAttributionSpan, "segmentKey" | "seconds">[], realmJoin?: Partial<RealmJoinAttribution>): SessionTimeBreakdown {
  return {
    segments: spans.map((s) => ({ ...s, startUtc: "", endUtc: "" })),
    ...(realmJoin && { realmJoin: { outcome: "completed", waitSeconds: 0, runSeconds: 0, completedPackages: 0, ...realmJoin } }),
  } as unknown as SessionTimeBreakdown;
}

describe("deriveRealmJoinFacts", () => {
  it("is null when the agent did not find RealmJoin", () => {
    expect(deriveRealmJoinFacts([waiting(at(1), "realmjoin_resolution"), phase(at(2), "101")])).toBeNull();
    expect(deriveRealmJoinFacts([])).toBeNull();
  });

  it("reads the rest, the start, the packages and the package at work", () => {
    const facts = deriveRealmJoinFacts(waitThenRun());
    expect(facts).toEqual({
      restMs: at(39, 49),
      startMs: at(51, 12),
      endMs: null,
      outcome: null,
      packagesDone: 11,
      currentPackage: "Notepad++",
    });
  });

  it("takes the rest only from a wait on RealmJoin alone", () => {
    const facts = deriveRealmJoinFacts([detected(at(0)), waiting(at(1), "hello_resolution,realmjoin_resolution"), waiting(at(2), "desktop_arrival")]);
    expect(facts?.restMs).toBeNull();
  });

  it("reads a start from a detection at phase 100 or later, as after an agent restart", () => {
    expect(deriveRealmJoinFacts([detected(at(0), "101")])?.startMs).toBe(at(0));
    expect(deriveRealmJoinFacts([detected(at(0), "0"), phase(at(1), "1")])?.startMs).toBeNull();
  });

  it("names the outcome from the first end event, in the backend's words", () => {
    const resolved = deriveRealmJoinFacts([detected(at(0)), phase(at(1), "101"), ev("realmjoin_resolved", at(9), { deploymentPhase: "110" })]);
    expect(resolved).toMatchObject({ outcome: "completed", endMs: at(9) });

    const aborted = deriveRealmJoinFacts([detected(at(0)), phase(at(1), "101"), ev("realmjoin_first_deployment_incomplete", at(5), { previousPhase: "101", deploymentPhase: "200" })]);
    expect(aborted).toMatchObject({ outcome: "first_deployment_incomplete", endMs: at(5) });

    const neverStarted = deriveRealmJoinFacts([detected(at(0)), ev("realmjoin_timeout", at(60), { lastSeenPhase: "0", reason: "hard_timeout" })]);
    expect(neverStarted).toMatchObject({ outcome: "not_started", endMs: at(60) });

    const stalled = deriveRealmJoinFacts([detected(at(0)), phase(at(1), "101"), ev("realmjoin_timeout", at(80), { lastSeenPhase: "101", reason: "inactivity" })]);
    expect(stalled?.outcome).toBe("timed_out");

    // After an agent restart the detection carries the phase RealmJoin is in.
    const restarted = deriveRealmJoinFacts([detected(at(0)), detected(at(30), "101"), ev("realmjoin_timeout", at(60), { lastSeenPhase: "101", reason: "hard_timeout" })]);
    expect(restarted?.outcome).toBe("timed_out");

    // RealmJoin that began only after the agent stopped waiting did not start in time.
    const late = deriveRealmJoinFacts([detected(at(0)), ev("realmjoin_timeout", at(60), { lastSeenPhase: "0", reason: "hard_timeout" }), phase(at(70), "101")]);
    expect(late?.outcome).toBe("not_started");
  });

  it("takes the end at or after the rest: an earlier one ended a wait that was armed again", () => {
    const rearmed = deriveRealmJoinFacts([
      detected(at(0)),
      ev("realmjoin_timeout", at(60), { lastSeenPhase: "0", reason: "hard_timeout" }),
      waiting(at(70), "realmjoin_resolution"),
      phase(at(75), "101"),
      ev("realmjoin_resolved", at(90), { deploymentPhase: "110" }),
    ]);
    expect(rearmed).toMatchObject({ restMs: at(70), outcome: "completed", endMs: at(90) });

    const noLaterEnd = deriveRealmJoinFacts([detected(at(0)), ev("realmjoin_timeout", at(60), { lastSeenPhase: "0" }), waiting(at(70), "realmjoin_resolution")]);
    expect(noLaterEnd).toMatchObject({ outcome: null, endMs: null });
  });

  it("keeps the same package id of machine and user apart and falls back to the id without a name", () => {
    const facts = deriveRealmJoinFacts([
      detected(at(0)),
      started(at(1), "same", "", "machine"),
      completed(at(2), "same", "machine"),
      started(at(3), "same", "", "user"),
    ]);
    expect(facts).toMatchObject({ packagesDone: 1, currentPackage: "same" });
  });
});

describe("realmJoinStep", () => {
  it("live: waiting before RealmJoin begins, running once it has, the count first", () => {
    const beforeStart = deriveRealmJoinFacts(waitThenRun().slice(0, 3))!;
    expect(realmJoinStep(beforeStart, "InProgress", null)).toMatchObject({ state: "waiting", beginMs: at(39, 49), activity: "Waiting to start" });

    const running = deriveRealmJoinFacts(waitThenRun())!;
    expect(realmJoinStep(running, "InProgress", null)).toMatchObject({ state: "running", activity: "11 done · Notepad++" });

    const firstPackage = deriveRealmJoinFacts([detected(at(0)), waiting(at(1), "realmjoin_resolution"), phase(at(2), "101"), started(at(3), "pkg-1", "7-Zip")])!;
    expect(realmJoinStep(firstPackage, "InProgress", null).activity).toBe("Installing 7-Zip");
  });

  it("is not reached while the rest of setup still runs, in a parked session, or in a session that failed before it", () => {
    const early = deriveRealmJoinFacts([detected(at(0)), phase(at(1), "101")])!;
    expect(realmJoinStep(early, "InProgress", null).state).toBe("pending");
    expect(realmJoinStep(early, "Failed", null).state).toBe("pending");
    const facts = deriveRealmJoinFacts(waitThenRun())!;
    expect(realmJoinStep(facts, "Pending", null).state).toBe("pending");
    // The session failed during the step, or ended without RealmJoin's end.
    expect(realmJoinStep(facts, "Failed", null).state).toBe("unknown");
    expect(realmJoinStep(facts, "Succeeded", null)).toMatchObject({ state: "unknown", runSeconds: null, waitSeconds: null });
    // RealmJoin ran beside Intune and timed out before the rest of setup failed.
    const beside = deriveRealmJoinFacts([detected(at(0)), ev("realmjoin_timeout", at(60), { lastSeenPhase: "0" })])!;
    expect(realmJoinStep(beside, "Failed", null).state).toBe("pending");
  });

  it("takes how it ended and its minutes from the time attribution", () => {
    const events = [...waitThenRun(), ev("realmjoin_resolved", at(90, 10), { deploymentPhase: "110" })];
    const facts = deriveRealmJoinFacts(events)!;
    const spans = [{ segmentKey: "user_esp", seconds: 372 }, { segmentKey: "waiting_for_realmjoin", seconds: 683 }, { segmentKey: "realmjoin", seconds: 2338 }];
    const step = realmJoinStep(facts, "Succeeded", breakdown(spans, { outcome: "completed", waitSeconds: 683, runSeconds: 2338, everythingElseDoneUtc: iso(at(39, 49)) }));
    expect(step).toMatchObject({ state: "completed", beginMs: at(39, 49), runSeconds: 2338, waitSeconds: 683, activity: null });

    // The backend's reading wins over the events.
    expect(realmJoinStep(facts, "Succeeded", breakdown(spans, { outcome: "first_deployment_incomplete", everythingElseDoneUtc: iso(at(39, 49)) })).state)
      .toBe("first_deployment_incomplete");
    expect(realmJoinStep(facts, "Succeeded", breakdown(spans, { outcome: "something_new", everythingElseDoneUtc: iso(at(39, 49)) })).state).toBe("unknown");
  });

  it("without the rest in the time attribution: no minutes, and not reached without an end", () => {
    const facts = deriveRealmJoinFacts([detected(at(0)), phase(at(1), "101"), ev("realmjoin_resolved", at(9), { deploymentPhase: "110" })])!;
    expect(realmJoinStep(facts, "Succeeded", breakdown([], { outcome: "completed" }))).toMatchObject({
      state: "completed", beginMs: null, runSeconds: null, waitSeconds: null,
    });
    expect(realmJoinStep(facts, "Succeeded", breakdown([], { outcome: "unknown" })).state).toBe("pending");
  });

  it("reads the minutes from the events without RealmJoin in the time attribution", () => {
    const events = [...waitThenRun(), ev("realmjoin_resolved", at(90, 10), { deploymentPhase: "110" })];
    const facts = deriveRealmJoinFacts(events)!;
    expect(realmJoinStep(facts, "Succeeded", breakdown([{ segmentKey: "user_esp", seconds: 600 }]))).toMatchObject({
      runSeconds: 38 * 60 + 58,
      waitSeconds: 11 * 60 + 23,
    });
    expect(realmJoinStep(facts, "Succeeded", null)).toMatchObject({ runSeconds: 2338, waitSeconds: 683 });
  });

  it("counts RealmJoin that began before the rest from the rest on, without a wait", () => {
    const facts = deriveRealmJoinFacts([
      detected(at(0)),
      phase(at(5), "101"),
      waiting(at(20), "realmjoin_resolution"),
      ev("realmjoin_resolved", at(30), { deploymentPhase: "110" }),
    ])!;
    expect(realmJoinStep(facts, "Succeeded", null)).toMatchObject({ runSeconds: 600, waitSeconds: 0 });
  });

  it("did not start: the wait runs until the agent stopped waiting", () => {
    const facts = deriveRealmJoinFacts([
      detected(at(0)),
      waiting(at(5, 24), "realmjoin_resolution"),
      ev("realmjoin_timeout", at(60), { lastSeenPhase: "0", reason: "hard_timeout" }),
    ])!;
    expect(realmJoinStep(facts, "Succeeded", null)).toMatchObject({ state: "not_started", runSeconds: 0, waitSeconds: 54 * 60 + 36 });
  });

  it("timed out after it began, and incomplete when it left its first deployment", () => {
    const stalled = deriveRealmJoinFacts([
      detected(at(0)), waiting(at(10), "realmjoin_resolution"), phase(at(12), "101"),
      ev("realmjoin_timeout", at(80), { lastSeenPhase: "101", reason: "inactivity" }),
    ])!;
    expect(realmJoinStep(stalled, "Succeeded", null)).toMatchObject({ state: "timed_out", runSeconds: 68 * 60, waitSeconds: 120 });
    const aborted = deriveRealmJoinFacts([detected(at(0)), phase(at(1), "101"), ev("realmjoin_first_deployment_incomplete", at(5), { deploymentPhase: "200" })])!;
    expect(realmJoinStep(aborted, "InProgress", null).state).toBe("first_deployment_incomplete");
  });

  it("shows no numbers without the rest", () => {
    const facts = deriveRealmJoinFacts([detected(at(0)), phase(at(1), "101"), ev("realmjoin_resolved", at(9), { deploymentPhase: "110" })])!;
    expect(realmJoinStep(facts, "Succeeded", null)).toMatchObject({ state: "completed", beginMs: null, runSeconds: null, waitSeconds: null });
  });
});

describe("realmJoinHintText", () => {
  it("while the session waits for RealmJoin", () => {
    const facts = deriveRealmJoinFacts(waitThenRun().slice(0, 3))!;
    const step = realmJoinStep(facts, "InProgress", null);
    expect(realmJoinHintText(facts, step, "InProgress", at(43, 59))).toEqual({
      tone: "live",
      phrase: "Waiting for RealmJoin to start",
      detail: "Windows setup is done · waiting for 4 min",
    });
    expect(realmJoinHintText(facts, step, "InProgress", at(39, 50))?.detail).toBe("Windows setup is done · waiting for <1 min");
  });

  it("while RealmJoin installs packages", () => {
    const facts = deriveRealmJoinFacts(waitThenRun())!;
    const step = realmJoinStep(facts, "InProgress", null);
    expect(realmJoinHintText(facts, step, "InProgress", at(77, 30))).toEqual({
      tone: "live",
      phrase: "RealmJoin is installing packages",
      detail: "11 done · current: Notepad++ · running for 26 min",
    });
  });

  it("once RealmJoin did not start, also after the session ended; nothing live in an ended session", () => {
    const notStarted = deriveRealmJoinFacts([
      detected(at(0)), waiting(at(5), "realmjoin_resolution"),
      ev("realmjoin_timeout", at(60), { lastSeenPhase: "0", reason: "hard_timeout" }),
    ])!;
    expect(realmJoinHintText(notStarted, realmJoinStep(notStarted, "Succeeded", null), "Succeeded", at(61))).toEqual({
      tone: "attention",
      phrase: "RealmJoin did not start",
      detail: "It was found on this device. The agent waited up to 60 minutes after finding it, then closed the session.",
    });

    const running = deriveRealmJoinFacts(waitThenRun())!;
    expect(realmJoinHintText(running, realmJoinStep(running, "Incomplete", null), "Incomplete", at(80))).toBeNull();
    expect(realmJoinHintText(running, realmJoinStep(running, "Succeeded", null), "Succeeded", at(80))).toBeNull();
  });

  it("a limit that ran out before everything else was done says so: it held nothing up", () => {
    const ranOut = {
      tone: "attention",
      phrase: "RealmJoin did not start",
      detail: "The agent's 60-minute limit for it ran out while the enrollment was still running.",
    };
    const facts = deriveRealmJoinFacts([detected(at(0)), ev("realmjoin_timeout", at(60), { lastSeenPhase: "0", reason: "hard_timeout" })])!;
    const step = realmJoinStep(facts, "Succeeded", null);
    expect(step.state).toBe("not_started");
    expect(realmJoinHintText(facts, step, "Succeeded", at(90))).toEqual(ranOut);
    const reported = realmJoinStep(facts, "Succeeded", breakdown([], { outcome: "not_started" }));
    expect(realmJoinHintText(facts, reported, "Succeeded", at(90))).toEqual(ranOut);
  });

  it("once RealmJoin did not finish or did not complete its first deployment; nothing when no end was reported", () => {
    const facts = deriveRealmJoinFacts(waitThenRun())!;
    const ended = (outcome: string) => realmJoinStep(facts, "Succeeded", breakdown([], { outcome, everythingElseDoneUtc: iso(at(39, 49)) }));
    expect(realmJoinHintText(facts, ended("timed_out"), "Succeeded", at(200))).toEqual({
      tone: "attention",
      phrase: "RealmJoin did not finish",
      detail: "The agent stopped waiting for it.",
    });
    expect(realmJoinHintText(facts, ended("first_deployment_incomplete"), "Succeeded", at(200))).toEqual({
      tone: "attention",
      phrase: "RealmJoin did not complete its first deployment",
      detail: "It moved on to its regular deployment.",
    });
    expect(realmJoinHintText(facts, ended("unknown"), "Succeeded", at(200))).toBeNull();
    expect(realmJoinHintText(facts, ended("completed"), "Succeeded", at(200))).toBeNull();
  });
});
