import { describe, expect, it } from "vitest";
import { SHARED_MANIFEST } from "@/lib/generated/shared-manifests.generated";
import type {
  MaintenanceRunInfo,
  MaintenanceTaskInfo,
  MaintenanceTaskLastRun,
  MaintenanceTasksResponse,
} from "@/lib/generated/wire-types.generated";
import {
  QUEUED_GIVE_UP_MS,
  buildTriggerRequest,
  cadenceText,
  dateTaskNames,
  groupTasks,
  isQueuedPending,
  lastRunTitle,
  maintenanceStatus,
  maxTargetDate,
  nextRunText,
  outcomeView,
  requestShownUp,
  runBlockedReason,
  selectedNames,
  selectionState,
  shouldPoll,
  toggleAll,
  toggleTask,
} from "../maintenanceTaskSelection";

const NOW = Date.parse("2026-12-02T12:00:00Z");
const minutesAgo = (m: number) => new Date(NOW - m * 60_000).toISOString();

function task(name: string, over: Partial<MaintenanceTaskInfo> = {}): MaintenanceTaskInfo {
  return {
    name,
    group: "cleanup",
    description: `${name} does its part.`,
    periodHours: 2,
    anchorHourUtc: 0,
    acceptsDate: false,
    consecutiveFailures: 0,
    ...over,
  };
}

function lastRun(runId: string, outcome: string, over: Partial<MaintenanceTaskLastRun> = {}): MaintenanceTaskLastRun {
  return { runId, triggeredBy: "Timer", startedAt: minutesAgo(2), durationMs: 1200, outcome, ...over };
}

// A small catalog in run order; GET maintenance/tasks lists the tasks the same way.
const CATALOG: MaintenanceTaskInfo[] = [
  task("ensureTables", { group: "platform", periodHours: 24, anchorHourUtc: 2 }),
  task("aggregateMetrics", { group: "aggregation", acceptsDate: true }),
  task("deviceJourneys", { group: "analyses", periodHours: 4, anchorHourUtc: 2 }),
  task("usageData", { group: "cleanup" }),
  task("sessionIndexBackfill", { group: "repair", periodHours: undefined }),
];

function response(over: Partial<MaintenanceTasksResponse> = {}): MaintenanceTasksResponse {
  return { runActive: false, tasks: CATALOG, ...over };
}

function run(runId: string, over: Partial<MaintenanceRunInfo> = {}): MaintenanceRunInfo {
  return { runId, triggeredBy: "ops@example.com", requested: ["all"], startedAt: minutesAgo(3), interrupted: false, ...over };
}

describe("task selection", () => {
  it("reads none, some (the mixed state) and all against the catalog", () => {
    expect(selectionState(CATALOG, new Set())).toBe("none");
    expect(selectionState(CATALOG, new Set(["usageData"]))).toBe("some");
    expect(selectionState(CATALOG, new Set(CATALOG.map((t) => t.name)))).toBe("all");
  });

  it("drops a selected name the catalog no longer has", () => {
    expect(selectionState(CATALOG, new Set(["retiredTask"]))).toBe("none");
    expect(selectionState(CATALOG, new Set([...CATALOG.map((t) => t.name), "retiredTask"]))).toBe("all");
    expect(selectedNames(CATALOG, new Set(["retiredTask", "usageData"]))).toEqual(["usageData"]);
  });

  it("the master checkbox selects every task from none or some, and clears from all", () => {
    const every = CATALOG.map((t) => t.name);
    expect([...toggleAll(CATALOG, "none")]).toEqual(every);
    expect([...toggleAll(CATALOG, "some")]).toEqual(every);
    expect(toggleAll(CATALOG, "all").size).toBe(0);
  });

  it("a row checkbox toggles its task without touching the previous selection", () => {
    const before = new Set(["usageData"]);
    expect([...toggleTask(before, "ensureTables")].sort()).toEqual(["ensureTables", "usageData"]);
    expect([...toggleTask(before, "usageData")]).toEqual([]);
    expect([...before]).toEqual(["usageData"]);
  });
});

describe("buildTriggerRequest", () => {
  it("asks for nothing while nothing is selected", () => {
    expect(buildTriggerRequest(CATALOG, new Set(), "")).toBeNull();
  });

  it("sends all: true when every task is selected", () => {
    expect(buildTriggerRequest(CATALOG, new Set(CATALOG.map((t) => t.name)), "")).toEqual({ all: true });
  });

  it("names a partial selection in catalog order, whatever order it was clicked in", () => {
    expect(buildTriggerRequest(CATALOG, new Set(["sessionIndexBackfill", "ensureTables"]), "")).toEqual({
      tasks: ["ensureTables", "sessionIndexBackfill"],
      all: false,
    });
  });

  it("sends the date only while a selected task takes one", () => {
    expect(buildTriggerRequest(CATALOG, new Set(["aggregateMetrics", "usageData"]), "2026-11-20")).toEqual({
      tasks: ["aggregateMetrics", "usageData"],
      all: false,
      date: "2026-11-20",
    });
    // The field is hidden then, and a value left in it from before must not go along.
    expect(buildTriggerRequest(CATALOG, new Set(["usageData"]), "2026-11-20")).toEqual({ tasks: ["usageData"], all: false });
    expect(buildTriggerRequest(CATALOG, new Set(["aggregateMetrics"]), "")).toEqual({ tasks: ["aggregateMetrics"], all: false });
    expect(buildTriggerRequest(CATALOG, new Set(CATALOG.map((t) => t.name)), "2026-11-20")).toEqual({ all: true, date: "2026-11-20" });
  });
});

describe("date field", () => {
  it("shows only for the selected tasks that take a date", () => {
    expect(dateTaskNames(CATALOG, new Set())).toEqual([]);
    expect(dateTaskNames(CATALOG, new Set(["usageData", "deviceJourneys"]))).toEqual([]);
    expect(dateTaskNames(CATALOG, new Set(["usageData", "aggregateMetrics"]))).toEqual(["aggregateMetrics"]);
  });

  it("offers yesterday in UTC as the latest day, across day, month and year ends", () => {
    expect(maxTargetDate(new Date("2026-12-02T00:30:00Z"))).toBe("2026-12-01");
    expect(maxTargetDate(new Date("2026-12-01T23:59:00Z"))).toBe("2026-11-30");
    expect(maxTargetDate(new Date("2026-03-01T12:00:00Z"))).toBe("2026-02-28");
    expect(maxTargetDate(new Date("2027-01-01T08:00:00Z"))).toBe("2026-12-31");
  });
});

describe("labels", () => {
  it("names every cadence the catalog uses", () => {
    expect(cadenceText(undefined, 0)).toBe("on request");
    expect(cadenceText(null, 0)).toBe("on request");
    expect(cadenceText(2, 0)).toBe("every 2 h");
    expect(cadenceText(24, 2)).toBe("daily at 02:00 UTC");
    expect(cadenceText(4, 2)).toBe("every 4 h from 02:00 UTC");
    expect(cadenceText(12, 10)).toBe("every 12 h from 10:00 UTC");
  });

  it("shows the next timer run as a UTC clock time, nothing for an on-request task", () => {
    expect(nextRunText("2026-12-02T14:00:00Z")).toBe("next 14:00 UTC");
    expect(nextRunText("2026-12-03T02:00:00Z")).toBe("next 02:00 UTC");
    expect(nextRunText(undefined)).toBeNull();
    expect(nextRunText("not a date")).toBeNull();
  });

  it.each([...SHARED_MANIFEST.maintenanceTaskOutcomes])("labels the outcome %s itself (every manifest value)", (outcome) => {
    const view = outcomeView(outcome);
    expect(view.label).toBe(outcome.charAt(0).toUpperCase() + outcome.slice(1));
    expect(["green", "amber", "red", "gray"]).toContain(view.tone);
  });

  it("colours outcomes by meaning: success green, failure red, unclear amber, on purpose gray", () => {
    expect(outcomeView("succeeded").tone).toBe("green");
    expect(outcomeView("failed").tone).toBe("red");
    expect(outcomeView("partial").tone).toBe("amber");
    expect(outcomeView("deferred").tone).toBe("amber");
    expect(outcomeView("skipped").tone).toBe("gray");
  });

  it("shows an outcome a newer backend added as its own name in gray", () => {
    expect(outcomeView("paused")).toEqual({ label: "paused", tone: "gray" });
    expect(outcomeView("constructor")).toEqual({ label: "constructor", tone: "gray" });
  });

  it("puts the summary or the error of the last run into its hover text", () => {
    expect(lastRunTitle(task("usageData"))).toBe("Not run since the task catalog exists.");

    const failed = lastRunTitle(
      task("usageData", { consecutiveFailures: 3, lastRun: lastRun("r1", "failed", { error: "Table timed out", summary: "removed 4" }) }),
    );
    expect(failed).toContain("Failed:");
    expect(failed).toContain("by Timer, 1s.");
    expect(failed).toContain("Failed or partial 3 runs in a row.");
    expect(failed).toContain("Table timed out");
    expect(failed).not.toContain("removed 4");

    const ok = lastRunTitle(task("usageData", { consecutiveFailures: 0, lastRun: lastRun("r1", "succeeded", { durationMs: 200, summary: "removed 4" }) }));
    expect(ok).toContain("<1s.");
    expect(ok).toContain("removed 4");
    expect(ok).not.toContain("in a row");
  });
});

describe("groupTasks", () => {
  it("orders the groups as the manifest does and keeps run order inside a group", () => {
    const tasks = [
      task("usageData", { group: "cleanup" }),
      task("ensureTables", { group: "platform" }),
      task("opsEvents", { group: "cleanup" }),
      task("platformStats", { group: "platform" }),
    ];
    expect(groupTasks(tasks).map((g) => [g.group, g.tasks.map((t) => t.name)])).toEqual([
      ["platform", ["ensureTables", "platformStats"]],
      ["cleanup", ["usageData", "opsEvents"]],
    ]);
  });

  it("puts a group a newer backend added last instead of dropping its tasks", () => {
    const tasks = [task("newTask", { group: "future" }), task("ensureTables", { group: "platform" })];
    expect(groupTasks(tasks).map((g) => g.group)).toEqual(["platform", "future"]);
  });
});

describe("run button", () => {
  it("is off while nothing is selected, a run holds the lease, or this page's run is on its way", () => {
    const idle = { hasRequest: true, runActive: false, queued: false, queuing: false };
    expect(runBlockedReason(idle)).toBeNull();
    expect(runBlockedReason({ ...idle, hasRequest: false })).toBe("Select at least one task.");
    expect(runBlockedReason({ ...idle, runActive: true })).toBe("A maintenance run is active.");
    expect(runBlockedReason({ ...idle, queued: true })).toBe("The queued run has not started yet.");
    expect(runBlockedReason({ ...idle, queuing: true })).toBe("Queuing the run.");
  });

  it("is never blocked by a run that stopped without finishing: it holds no lease", () => {
    const data = response({ lastRun: run("r1", { currentTask: "deviceJourneys", interrupted: true }) });
    expect(runBlockedReason({ hasRequest: true, runActive: data.runActive, queued: false, queuing: false })).toBeNull();
  });
});

describe("following a queued run", () => {
  it("sees the run once it started or the lease turned it away", () => {
    expect(requestShownUp(response({ lastRun: run("r1") }), "r1")).toBe(true);
    expect(requestShownUp(response({ lastRun: run("r0"), lastSkipped: run("r1") }), "r1")).toBe(true);
    expect(requestShownUp(response({ lastRun: run("r0") }), "r1")).toBe(false);
  });

  it("waits for a queued run until GET shows it or it is too old, also across failed loads", () => {
    const queued = { runId: "r1", sinceMs: NOW };
    expect(isQueuedPending(response({ lastRun: run("r0") }), queued, NOW + 15_000)).toBe(true);
    expect(isQueuedPending(response({ lastRun: run("r1") }), queued, NOW + 15_000)).toBe(false);
    expect(isQueuedPending(response({ lastRun: run("r0") }), queued, NOW + QUEUED_GIVE_UP_MS)).toBe(false);
    expect(isQueuedPending(null, queued, NOW + 15_000)).toBe(true);
    expect(isQueuedPending(null, queued, NOW + QUEUED_GIVE_UP_MS)).toBe(false);
  });

  it("polls while a run holds the lease or a queued run has not shown up, and stops otherwise", () => {
    const queued = { runId: "r1", sinceMs: NOW };
    expect(shouldPoll(response({ runActive: true }), null)).toBe(true);
    expect(shouldPoll(response(), queued)).toBe(true);
    expect(shouldPoll(null, queued)).toBe(true);
    expect(shouldPoll(response({ lastRun: run("r1", { interrupted: true }) }), null)).toBe(false);
    expect(shouldPoll(null, null)).toBe(false);
  });
});

describe("maintenanceStatus", () => {
  const none = { queued: null, ownRunId: null };

  it("says queued after a 202 until GET shows the run", () => {
    const own = { queued: { runId: "r1", sinceMs: NOW }, ownRunId: "r1" };
    const finishedBefore = run("r0", { finishedAt: minutesAgo(30) });
    expect(maintenanceStatus(response({ lastRun: finishedBefore }), own, NOW)).toEqual({
      text: "Run queued; waiting for it to start.",
      tone: "normal",
    });
    expect(maintenanceStatus(null, own, NOW)?.text).toBe("Run queued; waiting for it to start.");
  });

  it("follows whatever run holds the lease, also while the own request still waits", () => {
    const own = { queued: { runId: "r1", sinceMs: NOW }, ownRunId: "r1" };
    const timer = run("t1", { requested: ["due"], currentTask: "usageData", startedAt: minutesAgo(1), triggeredBy: "Timer" });
    expect(maintenanceStatus(response({ runActive: true, lastRun: timer }), own, NOW)?.text).toBe(
      "Timer run on usageData (started 1m ago).",
    );
  });

  it("counts a named request's progress in its own tasks, in run order", () => {
    // Named out of order: the run works through them in catalog order.
    const named = run("r1", { requested: ["usageData", "ensureTables"], currentTask: "usageData", startedAt: minutesAgo(2) });
    expect(maintenanceStatus(response({ runActive: true, lastRun: named }), none, NOW)).toEqual({
      text: "Running task 2 of 2: usageData (started 2m ago by ops@example.com).",
      tone: "normal",
    });
  });

  it("counts a run of every task in the catalog", () => {
    const all = run("r1", { requested: ["all"], currentTask: "deviceJourneys", startedAt: minutesAgo(5) });
    expect(maintenanceStatus(response({ runActive: true, lastRun: all }), none, NOW)?.text).toBe(
      "Running task 3 of 5: deviceJourneys (started 5m ago by ops@example.com).",
    );
  });

  it("says only that a run is active while the lease is held but no row names its task", () => {
    const previous = run("r0", { finishedAt: minutesAgo(30) });
    expect(maintenanceStatus(response({ runActive: true, lastRun: previous }), none, NOW)?.text).toBe("A maintenance run is active.");
    expect(maintenanceStatus(response({ runActive: true }), none, NOW)?.text).toBe("A maintenance run is active.");
  });

  it("sums up a finished request: outcomes of its rows, its tasks without a row as not run", () => {
    const finished = run("r1", {
      requested: ["ensureTables", "aggregateMetrics", "usageData"],
      startedAt: new Date(NOW - 102_000).toISOString(),
      finishedAt: minutesAgo(1),
    });
    const tasks = CATALOG.map((t) =>
      t.name === "ensureTables"
        ? { ...t, lastRun: lastRun("r1", "succeeded") }
        : t.name === "aggregateMetrics"
          ? { ...t, lastRun: lastRun("r1", "failed", { error: "boom" }) }
          : t.name === "usageData"
            ? { ...t, lastRun: lastRun("r0", "succeeded") }
            : t,
    );
    expect(maintenanceStatus(response({ tasks, lastRun: finished }), none, NOW)).toEqual({
      text: "Last run finished 1m ago after 42s: 1 succeeded, 1 failed, 1 not run.",
      tone: "error",
    });
  });

  it("lists the outcomes in manifest order; partial, deferred and not run read as a warning", () => {
    const finished = run("r3", { requested: ["all"], startedAt: minutesAgo(10), finishedAt: minutesAgo(5) });
    const outcomes: Record<string, string> = { ensureTables: "skipped", aggregateMetrics: "partial", deviceJourneys: "succeeded" };
    const tasks = CATALOG.map((t) => (outcomes[t.name] ? { ...t, lastRun: lastRun("r3", outcomes[t.name]) } : t));
    expect(maintenanceStatus(response({ tasks, lastRun: finished }), none, NOW)).toEqual({
      text: "Last run finished 5m ago after 5m 0s: 1 succeeded, 1 partial, 1 skipped, 2 not run.",
      tone: "warn",
    });
  });

  it("reports a timer run without not-run counts (it only ran what was due)", () => {
    const timer = run("t1", { requested: ["due"], triggeredBy: "Timer", startedAt: minutesAgo(1), finishedAt: minutesAgo(0) });
    const tasks = CATALOG.map((t) => (t.name === "usageData" || t.name === "ensureTables" ? { ...t, lastRun: lastRun("t1", "succeeded") } : t));
    expect(maintenanceStatus(response({ tasks, lastRun: timer }), none, NOW)).toEqual({
      text: "Last timer run finished just now after 1m 0s: 2 succeeded.",
      tone: "normal",
    });
  });

  it("names an outcome a newer backend added after the known ones, as a warning", () => {
    const finished = run("r4", { requested: ["usageData", "ensureTables"], startedAt: minutesAgo(2), finishedAt: minutesAgo(1) });
    const tasks = CATALOG.map((t) =>
      t.name === "usageData" ? { ...t, lastRun: lastRun("r4", "paused") } : t.name === "ensureTables" ? { ...t, lastRun: lastRun("r4", "succeeded") } : t,
    );
    expect(maintenanceStatus(response({ tasks, lastRun: finished }), none, NOW)).toEqual({
      text: "Last run finished 1m ago after 1m 0s: 1 succeeded, 1 paused.",
      tone: "warn",
    });
  });

  it("says where a run stopped that has no finish while no run holds the lease", () => {
    const stopped = run("r1", { currentTask: "deviceJourneys", startedAt: minutesAgo(180), interrupted: true });
    expect(maintenanceStatus(response({ lastRun: stopped }), none, NOW)).toEqual({
      text: "Last run interrupted at deviceJourneys (started 3h ago).",
      tone: "warn",
    });
  });

  it("tells the requester that the lease turned the request away", () => {
    // GET sends the skipped request only while it is newer than the start of the latest run.
    const skipped = run("r9", { startedAt: minutesAgo(0) });
    const previous = run("r0", { startedAt: minutesAgo(10), finishedAt: minutesAgo(1) });
    expect(maintenanceStatus(response({ lastRun: previous, lastSkipped: skipped }), { queued: null, ownRunId: "r9" }, NOW)).toEqual({
      text: "Your request was skipped because another run was active (just now). Run it again.",
      tone: "warn",
    });
    expect(maintenanceStatus(response({ lastRun: previous, lastSkipped: { ...skipped, startedAt: minutesAgo(5) } }), none, NOW)?.text).toBe(
      "A request by ops@example.com was skipped because another run was active (5m ago).",
    );
  });

  it("has nothing to report before the first run or the first load", () => {
    expect(maintenanceStatus(response(), none, NOW)).toEqual({ text: "No run recorded yet.", tone: "normal" });
    expect(maintenanceStatus(null, none, NOW)).toBeNull();
  });
});
