import { describe, it, expect, vi, beforeEach } from "vitest";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import type { MaintenanceTaskInfo, MaintenanceTasksResponse } from "@/lib/generated/wire-types.generated";
import type { MaintenanceTasksState } from "../useMaintenanceTasks";

const mocks = vi.hoisted(() => ({
  user: null as { isGlobalAdmin?: boolean; isGlobalReader?: boolean } | null,
  tasks: null as MaintenanceTasksState | null,
}));

// The section gates its controls on the signed-in role and reads GET maintenance/tasks through its hook;
// the hook's polling is covered by the pure module's tests.
vi.mock("@/contexts/AuthContext", () => ({ useAuth: () => ({ user: mocks.user }) }));
vi.mock("../useMaintenanceTasks", () => ({ useMaintenanceTasks: () => mocks.tasks }));

import { MaintenanceRunBar, MaintenanceTriggerSection } from "../MaintenanceTriggerSection";

const NOW = Date.parse("2026-12-02T12:00:00Z");

function task(name: string, over: Partial<MaintenanceTaskInfo>): MaintenanceTaskInfo {
  return { name, group: "cleanup", description: "", periodHours: 2, anchorHourUtc: 0, acceptsDate: false, consecutiveFailures: 0, ...over };
}

// Run order; deliberately not in group order, the card groups them.
const TASKS: MaintenanceTaskInfo[] = [
  task("ensureTables", {
    group: "platform",
    description: "Creates every table that is missing.",
    periodHours: 24,
    anchorHourUtc: 2,
    nextDueAt: "2026-12-03T02:00:00Z",
    lastRun: { runId: "r1", triggeredBy: "Timer", startedAt: "2026-12-02T10:00:01Z", durationMs: 200, outcome: "succeeded" },
  }),
  task("usageData", {
    group: "cleanup",
    description: "Deletes usage logs past their retention.",
    nextDueAt: "2026-12-02T14:00:00Z",
    consecutiveFailures: 1,
    lastRun: { runId: "r1", triggeredBy: "Timer", startedAt: "2026-12-02T10:00:02Z", durationMs: 900, outcome: "failed", error: "Table timed out" },
  }),
  task("platformStats", { group: "platform", description: "Rolls the counters up into the public figures.", nextDueAt: "2026-12-02T14:00:00Z" }),
  task("sessionIndexBackfill", { group: "repair", description: "Adds sessions missing from the session index.", periodHours: undefined }),
];

const DATA: MaintenanceTasksResponse = {
  runActive: false,
  lastRun: {
    runId: "r1",
    triggeredBy: "Timer",
    requested: ["due"],
    startedAt: "2026-12-02T10:00:00Z",
    finishedAt: "2026-12-02T10:00:03Z",
    interrupted: false,
  },
  tasks: TASKS,
};

function hookState(data: MaintenanceTasksResponse | null): MaintenanceTasksState {
  return { data, fetchedAtMs: NOW, error: null, queued: null, ownRunId: null, refresh: () => {}, trackQueued: () => {} };
}

const render = () =>
  renderToStaticMarkup(createElement(MaintenanceTriggerSection, {
    getAccessToken: async () => null,
    setError: () => {},
    setSuccessMessage: () => {},
  }));

const count = (html: string, needle: string) => html.split(needle).length - 1;

describe("MaintenanceTriggerSection", () => {
  beforeEach(() => {
    mocks.user = { isGlobalAdmin: true };
    mocks.tasks = hookState(DATA);
  });

  it("offers the Entra tenant check next to the version cache reload, both on the same card", () => {
    const html = render();
    expect(html).toContain("Refresh Latest Agent / Bootstrap Version Cache");
    expect(html).toContain("Reload Now");
    expect(html).toContain("Check Tenants in Microsoft Entra");
    expect(html).toContain("Check Now");
    // Says what the mark does and does not do, and where to find the tenants.
    expect(html).toContain("(AADSTS90002)");
    expect(html).toContain("nothing is restricted");
    expect(html).toContain("Region filter &quot;Not in Entra&quot;");
  });

  it("lists the tasks by group in the manifest's order, one row each with cadence, last result and next run", () => {
    const html = render();
    // platform before cleanup before repair, whatever the run order.
    expect(html.indexOf(">Platform<")).toBeGreaterThan(-1);
    expect(html.indexOf(">Platform<")).toBeLessThan(html.indexOf(">Cleanup<"));
    expect(html.indexOf(">Cleanup<")).toBeLessThan(html.indexOf(">Repair<"));
    expect(html.indexOf(">ensureTables<")).toBeLessThan(html.indexOf(">platformStats<"));
    expect(html.indexOf(">platformStats<")).toBeLessThan(html.indexOf(">usageData<"));
    expect(count(html, "<li ")).toBe(TASKS.length);

    expect(html).toContain("Creates every table that is missing.");
    expect(html).toContain(">daily at 02:00 UTC<");
    expect(html).toContain(">every 2 h<");
    expect(html).toContain(">on request<");
    expect(html).toContain(">Succeeded<");
    expect(html).toContain(">Failed<");
    expect(html).toContain("Table timed out"); // the failed row's hover text
    expect(html).toContain(">next 14:00 UTC<");
    expect(html).toContain("not run yet");
    // The status line sums up the last run.
    expect(html).toContain("Last timer run finished 1h ago after 3s: 1 succeeded, 1 failed.");
  });

  it("drops the outdated task lists and date explanation", () => {
    const html = render();
    expect(html).not.toContain("Standard tasks");
    expect(html).not.toContain("Manual-only tasks");
    expect(html).not.toContain("Clean up ghost SessionsIndex entries");
    expect(html).not.toContain("Target Date");
  });

  it("gives a Global Admin a checkbox per task, Run all, and a run button that waits for a selection", () => {
    const html = render();
    expect(count(html, 'type="checkbox"')).toBe(TASKS.length + 1);
    expect(html).toContain("Run all");
    expect(html).toContain("0 of 4 selected");
    expect(html).toMatch(/<button type="button" disabled="" title="Select at least one task\."/);
    expect(html).toContain("Run selected");
    // No task is selected, so none that takes a date.
    expect(html).not.toContain('type="date"');
  });

  it("keeps the run button off while a run holds the lease", () => {
    mocks.tasks = hookState({ ...DATA, runActive: true });
    expect(render()).toMatch(/disabled="" title="A maintenance run is active\."/);
  });

  it("shows a Global Reader the list read-only, without controls the backend would refuse", () => {
    mocks.user = { isGlobalReader: true };
    const html = render();
    expect(html).toContain(">ensureTables<");
    expect(html).toContain(">Failed<");
    expect(html).toContain("Last timer run finished");
    expect(html).not.toContain('type="checkbox"');
    expect(html).not.toContain("Run selected");
    expect(html).not.toContain("Run all");
    expect(html).not.toContain("Runs across all tenants.");
    // The Entra check is Global Admin only; the version cache reload is open to every signed-in user.
    expect(html).not.toContain("Check Tenants in Microsoft Entra");
    expect(html).toContain("Reload Now");
  });

  it("says so while the list loads, and shows a load failure in place of the list", () => {
    mocks.tasks = hookState(null);
    expect(render()).toContain("Loading the maintenance tasks...");

    mocks.tasks = { ...hookState(null), error: "Forbidden (Ref abcd1234)" };
    const html = render();
    expect(html).toContain("Forbidden (Ref abcd1234)");
    expect(html).not.toContain("Loading the maintenance tasks");
  });
});

describe("MaintenanceRunBar", () => {
  const props = {
    selectedCount: 2,
    taskCount: 4,
    dateTasks: [] as string[],
    date: "",
    maxDate: "2026-12-01",
    onToggleAll: () => {},
    onDateChange: () => {},
    onRun: () => {},
    blockedReason: null,
    queuing: false,
  };
  const bar = (over: Partial<Parameters<typeof MaintenanceRunBar>[0]> & { state: "none" | "some" | "all" }) =>
    renderToStaticMarkup(createElement(MaintenanceRunBar, { ...props, ...over }));

  it("marks Run all as mixed while some tasks are selected", () => {
    const html = bar({ state: "some" });
    expect(html).toContain('aria-checked="mixed"');
    expect(html).not.toContain('checked=""');
    expect(html).toContain("Run selected");
  });

  it("checks Run all and names the button so once every task is selected", () => {
    const html = bar({ state: "all", selectedCount: 4 });
    expect(html).toContain('checked=""');
    expect(html).not.toContain("mixed");
    expect(html).toContain("<span>Run all</span>");
  });

  it("shows the day only for a selected task that takes one, capped at yesterday", () => {
    expect(bar({ state: "some" })).not.toContain('type="date"');
    const html = bar({ state: "some", dateTasks: ["aggregateMetrics"], date: "2026-11-20" });
    expect(html).toContain('type="date"');
    expect(html).toContain('value="2026-11-20"');
    expect(html).toContain('max="2026-12-01"');
    expect(html).toContain("for aggregateMetrics; empty = their usual day");
  });

  it("lets the run through once nothing blocks it", () => {
    const html = bar({ state: "some" });
    expect(html).not.toContain('disabled=""');
    expect(bar({ state: "some", blockedReason: "A maintenance run is active." })).toContain('disabled=""');
  });
});
