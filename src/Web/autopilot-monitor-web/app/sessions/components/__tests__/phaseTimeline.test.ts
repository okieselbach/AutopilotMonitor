import { describe, expect, it } from "vitest";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import type { EnrollmentEvent, SessionTimeBreakdown } from "@/lib/generated/wire-types.generated";
import { makeEvent } from "@/test/factories";
import PhaseTimeline from "../PhaseTimeline";
import { deriveRealmJoinFacts, realmJoinStep } from "../../lib/realmJoinStep";

type Props = Parameters<typeof PhaseTimeline>[0];
type Spec = [phase: number, minute: number, eventType?: string, data?: Record<string, unknown>];

const T0 = Date.parse("2026-11-02T09:00:00Z");

function build(spec: Spec[]): EnrollmentEvent[] {
  return spec.map(([phase, minute, eventType = "info_event", data = {}], i) =>
    makeEvent({ eventId: `e${i + 1}`, sequence: i + 1, phase, timestamp: new Date(T0 + Math.round(minute * 60_000)).toISOString(), eventType, data }),
  );
}

/** The circles' glyphs, the step names and the lines under them, in order. */
function texts(props: Props): string {
  return renderToStaticMarkup(createElement(PhaseTimeline, props)).replace(/<[^>]+>/g, "|").replace(/\|+/g, "|");
}

/** The markup of one step, found by its name. */
function stepMarkup(props: Props, name: string): string {
  const html = renderToStaticMarkup(createElement(PhaseTimeline, props));
  const nodes = html.split('<div class="flex-1 relative flex flex-col items-center min-w-0">');
  return nodes.find((n) => n.includes(`>${name}</div>`)) ?? "";
}

const click = () => {};

describe("PhaseTimeline without RealmJoin", () => {
  const v1 = build([
    [2, 0, "esp_phase_changed"], [2, 1],
    [3, 2, "app_install_started", { appName: "Company Portal" }], [3, 18.5],
    [4, 19, "esp_phase_changed"], [4, 21.25],
    [5, 22, "app_install_started", { appName: "Contoso VPN" }], [5, 27.2],
    [6, 28, "esp_phase_changed"], [6, 29],
    [7, 30, "enrollment_complete"],
  ]);

  const layouts: [string, Props, string][] = [
    [
      "V1 succeeded",
      { currentPhase: 7, completedPhases: [7], events: v1, sessionStatus: "Succeeded", enrollmentType: "v1", onPhaseClick: click },
      "|✓|Start|✓|Device Preparation|✓|Device Setup|19m 0s|✓|Apps (Device)|(16m 30s)|✓|Account Setup|9m 0s|✓|Apps (User)|(5m 12s)|✓|Finalizing|2m 0s|✓|Complete|",
    ],
    [
      "V1 running",
      { currentPhase: 5, completedPhases: [], events: v1.slice(0, 8), sessionStatus: "InProgress", enrollmentType: "v1" },
      "|✓|Start|✓|Device Preparation|✓|Device Setup|19m 0s|✓|Apps (Device)|(16m 30s)|✓|Account Setup|8m 12s|6|Apps (User)|Installing Contoso VPN|7|Finalizing|8|Complete|",
    ],
    [
      "V1 failed",
      { currentPhase: 99, completedPhases: [], events: v1.slice(0, 4), sessionStatus: "Failed", enrollmentType: "v1" },
      "|✓|Start|✓|Device Preparation|✓|Device Setup|18m 30s|✕|Apps (Device)|(16m 30s)|Failed|5|Account Setup|6|Apps (User)|7|Finalizing|8|Complete|",
    ],
    [
      "V2 succeeded",
      {
        currentPhase: 7, completedPhases: [7], sessionStatus: "Succeeded", enrollmentType: "v2",
        events: build([[3, 0, "app_install_started", { appName: "Company Portal" }], [3, 12.5], [6, 13], [7, 14.1, "enrollment_complete"]]),
      },
      "|✓|Start|✓|Device Preparation|✓|Apps|13m 0s|✓|Finalizing|1m 6s|✓|Complete|",
    ],
    [
      "V2 running",
      { currentPhase: 3, completedPhases: [], sessionStatus: "InProgress", enrollmentType: "v2", events: build([[3, 0, "app_install_started", { appName: "Company Portal" }], [3, 6]]) },
      "|✓|Start|✓|Device Preparation|4|Apps|Installing Company Portal|7|Finalizing|8|Complete|",
    ],
    [
      "skip layout succeeded",
      {
        currentPhase: 7, completedPhases: [7], sessionStatus: "Succeeded", enrollmentType: "v1", isSkipUserStatusPage: true,
        events: build([[2, 0], [3, 1, "app_install_started", { appName: "Company Portal" }], [3, 15], [4, 15.5, "esp_phase_changed"], [6, 16], [7, 17, "enrollment_complete"]]),
      },
      "|✓|Start|✓|Device Preparation|✓|Device Setup|16m 0s|✓|Apps (Device)|(14m 0s)|⊘|Account Setup|Skipped|⊘|Apps (User)|Skipped|✓|Finalizing|1m 0s|✓|Complete|",
    ],
    [
      "skip layout running",
      {
        currentPhase: 4, completedPhases: [], sessionStatus: "InProgress", enrollmentType: "v1", isSkipUserStatusPage: true,
        events: build([[2, 0], [3, 1, "app_install_started", { appName: "Company Portal" }], [4, 15.5, "esp_phase_changed"]]),
      },
      "|✓|Start|✓|Device Preparation|✓|Device Setup|1m 0s|4|Apps (Device)|Installing Company Portal|⊘|Account Setup|Skipped|⊘|Apps (User)|Skipped|7|Finalizing|8|Complete|",
    ],
    [
      "pre-provisioning sealed",
      {
        currentPhase: 7, completedPhases: [], sessionStatus: "Pending", enrollmentType: "v1", isPreProvisioned: true,
        events: build([[2, 0], [3, 1], [3, 20], [7, 21, "whiteglove_complete"]]),
      },
      "|Pre-Provisioning|User Enrollment|✓|Start|✓|Device Preparation|✓|Device Setup|20m 0s|✓|Apps (Device)|(19m 0s)|5|Account Setup|6|Apps (User)|7|Finalizing|8|Complete|",
    ],
  ];

  it.each(layouts)("%s keeps its steps, numbers and durations", (_name, props, expected) => {
    expect(texts(props)).toBe(expected);
    expect(renderToStaticMarkup(createElement(PhaseTimeline, { ...props, realmJoin: null }))).toBe(
      renderToStaticMarkup(createElement(PhaseTimeline, props)),
    );
  });
});

describe("PhaseTimeline with RealmJoin", () => {
  // Windows setup is done at 39:49; RealmJoin begins 11m 23s later.
  const realmJoinEvents: Spec[] = [
    [-1, 24, "realmjoin_detected", { deploymentPhase: "0" }],
    [-1, 25, "completion_waiting", { missingPrerequisites: "account_setup_provisioning_complete,hello_resolution,realmjoin_resolution" }],
    [-1, 39 + 49 / 60, "completion_waiting", { missingPrerequisites: "realmjoin_resolution" }],
    [-1, 51.2, "realmjoin_phase_changed", { deploymentPhase: "101" }],
    ...Array.from({ length: 11 }, (_, i): Spec[] => [
      [-1, 52 + i, "realmjoin_package_started", { packageId: `pkg-${i}`, scope: "machine" }],
      [-1, 52.5 + i, "realmjoin_package_completed", { packageId: `pkg-${i}`, scope: "machine" }],
    ]).flat(),
    [-1, 64, "realmjoin_package_started", { packageId: "pkg-np", displayName: "Notepad++", scope: "machine" }],
  ];
  const windowsSetup: Spec[] = [
    [2, 0, "esp_phase_changed"], [3, 0.5, "app_install_started", { appName: "Company Portal" }], [3, 17 + 50 / 60],
    [4, 23 + 25 / 60, "esp_phase_changed"], [5, 32 + 27 / 60, "app_install_started", { appName: "Contoso VPN" }], [5, 38 + 39 / 60],
  ];

  function withStep(props: Omit<Props, "realmJoin">, breakdown: SessionTimeBreakdown | null = null): Props {
    const facts = deriveRealmJoinFacts(props.events ?? []);
    return { ...props, realmJoin: facts && realmJoinStep(facts, props.sessionStatus, breakdown) };
  }

  it("running: its own current step between Apps (User) and Finalizing, the steps before it done", () => {
    const props = withStep({
      currentPhase: 5, completedPhases: [], sessionStatus: "InProgress", enrollmentType: "v1", onPhaseClick: click,
      events: build([...windowsSetup, ...realmJoinEvents]),
    });
    expect(texts(props)).toBe(
      "|✓|Start|✓|Device Preparation|✓|Device Setup|23m 25s|✓|Apps (Device)|(17m 20s)|✓|Account Setup|16m 24s|✓|Apps (User)|(6m 12s)" +
        "|7|RealmJoin|11 done · Notepad++|8|Finalizing|9|Complete|",
    );
    const step = stepMarkup(props, "RealmJoin");
    expect(step).toContain("ring-blue-200");
    // RealmJoin has no section in the event timeline to scroll to.
    expect(step).not.toContain("cursor-pointer");
    expect(stepMarkup(props, "Apps (User)")).toContain("cursor-pointer");
  });

  // Everything else was done at 39:49; the session ends at 90:15.
  const finished: Spec[] = [...windowsSetup, ...realmJoinEvents, [6, 90 + 10 / 60], [7, 90 + 15 / 60, "enrollment_complete"]];
  const restUtc = new Date(T0 + (39 * 60 + 49) * 1000).toISOString();

  /** A finished session's time attribution as the backend reports RealmJoin in it. */
  function reported(outcome: string, waitSeconds: number, runSeconds: number): SessionTimeBreakdown {
    return {
      segments: [
        { segmentKey: "waiting_for_realmjoin", seconds: waitSeconds, startUtc: "", endUtc: "" },
        { segmentKey: "realmjoin", seconds: runSeconds, startUtc: "", endUtc: "" },
      ],
      realmJoin: { outcome, waitSeconds, runSeconds, everythingElseDoneUtc: restUtc, completedPackages: 11 },
    } as unknown as SessionTimeBreakdown;
  }

  const finishedProps = (breakdown: SessionTimeBreakdown) =>
    withStep({ currentPhase: 7, completedPhases: [7], sessionStatus: "Succeeded", enrollmentType: "v1", events: build(finished) }, breakdown);

  const beforeRealmJoin =
    "|✓|Start|✓|Device Preparation|✓|Device Setup|23m 25s|✓|Apps (Device)|(17m 20s)|✓|Account Setup|16m 24s|✓|Apps (User)|(6m 12s)";

  it("done: its minutes and the wait from the time attribution; Account Setup ends when Windows setup was done", () => {
    const props = finishedProps(reported("completed", 683, 2338));
    expect(texts(props)).toBe(beforeRealmJoin + "|✓|RealmJoin|38m 58s|after 11m 23s wait|✓|Finalizing|5s|✓|Complete|");
  });

  it("incomplete and did not finish: amber, how it ended above its minutes", () => {
    const incomplete = finishedProps(reported("first_deployment_incomplete", 683, 1500));
    expect(texts(incomplete)).toBe(beforeRealmJoin + "|!|RealmJoin|Incomplete|25m 0s|after 11m 23s wait|✓|Finalizing|5s|✓|Complete|");
    expect(stepMarkup(incomplete, "RealmJoin")).toContain("bg-amber-500 text-white border-amber-500");

    const unfinished = finishedProps(reported("timed_out", 683, 2338));
    expect(texts(unfinished)).toBe(beforeRealmJoin + "|!|RealmJoin|Did not finish|38m 58s|after 11m 23s wait|✓|Finalizing|5s|✓|Complete|");
    expect(stepMarkup(unfinished, "RealmJoin")).toContain("text-amber-700");
  });

  it("no end reported: neutral grey with its number", () => {
    const props = finishedProps(reported("unknown", 683, 2338));
    expect(texts(props)).toBe(beforeRealmJoin + "|7|RealmJoin|No end reported|38m 58s|after 11m 23s wait|✓|Finalizing|5s|✓|Complete|");
    const step = stepMarkup(props, "RealmJoin");
    expect(step).toContain("bg-gray-400 text-white border-gray-400");
    expect(step).not.toContain("amber");
  });

  it("did not start: amber, with the wait, and the line into Finalizing amber", () => {
    const events = build([
      [2, 0], [3, 0.5], [3, 15 + 25 / 60], [4, 20 + 35 / 60], [5, 26], [5, 29 + 5 / 60],
      [-1, 21, "realmjoin_detected", { deploymentPhase: "0" }],
      [-1, 33, "completion_waiting", { missingPrerequisites: "realmjoin_resolution" }],
      [-1, 85 + 10 / 60, "realmjoin_timeout", { lastSeenPhase: "0", reason: "hard_timeout" }],
      [6, 85 + 10 / 60], [7, 85 + 15 / 60, "enrollment_complete"],
    ]);
    const props = withStep({ currentPhase: 7, completedPhases: [7], sessionStatus: "Succeeded", enrollmentType: "v1", events });
    expect(texts(props)).toBe(
      "|✓|Start|✓|Device Preparation|✓|Device Setup|20m 35s|✓|Apps (Device)|(14m 55s)|✓|Account Setup|12m 25s|✓|Apps (User)|(3m 5s)" +
        "|!|RealmJoin|Did not start|waited 52m 10s|✓|Finalizing|5s|✓|Complete|",
    );
    expect(stepMarkup(props, "RealmJoin")).toContain("bg-amber-500 text-white border-amber-500");
    expect(stepMarkup(props, "Finalizing")).toContain("absolute h-1 bg-amber-500");
  });

  it("waiting in a Device Preparation (V2) session: Apps ends when Windows setup was done", () => {
    const props = withStep({
      currentPhase: 3, completedPhases: [], sessionStatus: "InProgress", enrollmentType: "v2",
      events: build([
        [3, 0, "app_install_started", { appName: "Company Portal" }], [3, 10],
        [-1, 5, "realmjoin_detected", { deploymentPhase: "0" }],
        [-1, 12, "completion_waiting", { missingPrerequisites: "realmjoin_resolution" }],
        [3, 14, "performance_snapshot"],
      ]),
    });
    expect(texts(props)).toBe("|✓|Start|✓|Device Preparation|✓|Apps|12m 0s|7|RealmJoin|Waiting to start|8|Finalizing|9|Complete|");
    expect(stepMarkup(props, "RealmJoin")).toContain("ring-blue-200");
  });

  it("after the skipped user steps of the skip layout, with its minutes from the events", () => {
    const props = withStep({
      currentPhase: 7, completedPhases: [7], sessionStatus: "Succeeded", enrollmentType: "v1", isSkipUserStatusPage: true,
      events: build([
        [2, 0], [3, 1, "app_install_started", { appName: "Company Portal" }], [3, 15], [4, 15.5, "esp_phase_changed"],
        [-1, 2, "realmjoin_detected", { deploymentPhase: "0" }],
        [-1, 16, "completion_waiting", { missingPrerequisites: "realmjoin_resolution" }],
        [-1, 18, "realmjoin_phase_changed", { deploymentPhase: "101" }],
        [-1, 30, "realmjoin_resolved", { deploymentPhase: "110" }],
        [6, 30], [7, 31, "enrollment_complete"],
      ]),
    });
    expect(texts(props)).toBe(
      "|✓|Start|✓|Device Preparation|✓|Device Setup|16m 0s|✓|Apps (Device)|(14m 0s)|⊘|Account Setup|Skipped|⊘|Apps (User)|Skipped" +
        "|✓|RealmJoin|12m 0s|after 2m 0s wait|✓|Finalizing|1m 0s|✓|Complete|",
    );
  });

  it("before Windows setup is done it waits its turn", () => {
    const props = withStep({
      currentPhase: 5, completedPhases: [], sessionStatus: "InProgress", enrollmentType: "v1",
      events: build([...windowsSetup, [-1, 24, "realmjoin_detected", { deploymentPhase: "0" }]]),
    });
    expect(texts(props)).toBe(
      "|✓|Start|✓|Device Preparation|✓|Device Setup|23m 25s|✓|Apps (Device)|(17m 20s)|✓|Account Setup|15m 14s|6|Apps (User)|Installing Contoso VPN|7|RealmJoin|8|Finalizing|9|Complete|",
    );
  });

  it("narrows the steps to fit nine of them; eight keep their width", () => {
    const minWidth = (props: Props) => /min-width:(\d+)px/.exec(renderToStaticMarkup(createElement(PhaseTimeline, props)))?.[1];
    const running: Omit<Props, "realmJoin"> = { currentPhase: 5, completedPhases: [], sessionStatus: "InProgress", enrollmentType: "v1", events: build([...windowsSetup, ...realmJoinEvents]) };
    expect(minWidth(running)).toBe("640");
    expect(minWidth(withStep(running))).toBe("630");
    const sealed: Omit<Props, "realmJoin"> = {
      currentPhase: 7, completedPhases: [], sessionStatus: "InProgress", enrollmentType: "v1", isPreProvisioned: true,
      events: build([[2, 0], [3, 1], [3, 20], [-1, 2, "realmjoin_detected", { deploymentPhase: "0" }]]),
    };
    expect(minWidth(sealed)).toBe("672");
    expect(minWidth(withStep(sealed))).toBe("662");
  });
});
