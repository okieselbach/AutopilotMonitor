/**
 * The maintenance card's logic without React, so it is tested without a DOM (D-460): the task selection and the
 * request it makes, when the date field shows, the cadence and outcome labels, and the status line of the latest
 * run. GET maintenance/tasks lists the tasks in catalog order, which is also the order a run works through them.
 */
import { SHARED_MANIFEST } from "@/lib/generated/shared-manifests.generated";
import type {
  MaintenanceRunInfo,
  MaintenanceTaskInfo,
  MaintenanceTasksResponse,
  TriggerMaintenanceRequest,
} from "@/lib/generated/wire-types.generated";
import { formatDuration } from "@/lib/formatting";
import { formatRelativeTime } from "@/lib/push/pushFormat";
import { utcDateDaysAgo } from "@/lib/timeWindow";

export type MaintenanceTaskOutcome = (typeof SHARED_MANIFEST.maintenanceTaskOutcomes)[number];

/** What MaintenanceRunInfo.requested holds for a run of every task and for a timer run (its wire doc). */
const REQUESTED_ALL = "all";
const REQUESTED_DUE = "due";

/** A run this page queued stops counting as queued after this long without GET showing it, so a lost run cannot keep the poll going. */
export const QUEUED_GIVE_UP_MS = 5 * 60_000;

// ── Selection and request ─────────────────────────────────────────────────────

/** The selected tasks in catalog order; a name the catalog no longer has drops out. */
export function selectedNames(tasks: readonly MaintenanceTaskInfo[], selected: ReadonlySet<string>): string[] {
  return tasks.filter((t) => selected.has(t.name)).map((t) => t.name);
}

/** How much of the catalog is selected; "some" is the master checkbox's mixed state. */
export type SelectionState = "none" | "some" | "all";

export function selectionState(tasks: readonly MaintenanceTaskInfo[], selected: ReadonlySet<string>): SelectionState {
  const count = selectedNames(tasks, selected).length;
  if (count === 0) return "none";
  return count === tasks.length ? "all" : "some";
}

/** The master checkbox: from none or some it selects every task, from all it clears the selection. */
export function toggleAll(tasks: readonly MaintenanceTaskInfo[], state: SelectionState): Set<string> {
  return state === "all" ? new Set() : new Set(tasks.map((t) => t.name));
}

export function toggleTask(selected: ReadonlySet<string>, name: string): Set<string> {
  const next = new Set(selected);
  if (!next.delete(name)) next.add(name);
  return next;
}

/** The selected tasks that take a date; the date field shows only while there is one. */
export function dateTaskNames(tasks: readonly MaintenanceTaskInfo[], selected: ReadonlySet<string>): string[] {
  return tasks.filter((t) => t.acceptsDate && selected.has(t.name)).map((t) => t.name);
}

/** The latest day a run may work on: yesterday in UTC, since the current day is still collecting data. */
export function maxTargetDate(now: Date): string {
  return utcDateDaysAgo(1, now);
}

/**
 * The POST body for the selection, null while nothing is selected: `all` when every task is selected, else the
 * names in catalog order. The date goes along only while a selected task takes one.
 */
export function buildTriggerRequest(
  tasks: readonly MaintenanceTaskInfo[],
  selected: ReadonlySet<string>,
  date: string,
): TriggerMaintenanceRequest | null {
  const names = selectedNames(tasks, selected);
  if (names.length === 0) return null;
  const request: TriggerMaintenanceRequest = names.length === tasks.length ? { all: true } : { tasks: names, all: false };
  if (date && dateTaskNames(tasks, selected).length > 0) request.date = date;
  return request;
}

/**
 * Why the run button is off, null while it may run: nothing selected, a run holds the lease (the POST would be a
 * 409), or this page's request is on its way. A run that stopped without finishing holds no lease, so it never blocks.
 */
export function runBlockedReason(state: {
  hasRequest: boolean;
  runActive: boolean;
  queued: boolean;
  queuing: boolean;
}): string | null {
  if (state.queuing) return "Queuing the run.";
  if (state.runActive) return "A maintenance run is active.";
  if (state.queued) return "The queued run has not started yet.";
  return state.hasRequest ? null : "Select at least one task.";
}

// ── Labels ────────────────────────────────────────────────────────────────────

const pad2 = (n: number) => String(n).padStart(2, "0");

/** The cadence in words: null = only on request, 2 = every run of the 2-hour timer, 24 = daily, else every N h from the anchor. */
export function cadenceText(periodHours: number | null | undefined, anchorHourUtc: number): string {
  if (periodHours == null) return "on request";
  if (periodHours === 2) return "every 2 h";
  const anchor = `${pad2(anchorHourUtc)}:00 UTC`;
  return periodHours === 24 ? `daily at ${anchor}` : `every ${periodHours} h from ${anchor}`;
}

/** When the timer runs the task next, as a UTC clock time; null for an on-request task. */
export function nextRunText(nextDueAt: string | null | undefined): string | null {
  const at = nextDueAt ? new Date(nextDueAt) : null;
  if (!at || Number.isNaN(at.getTime())) return null;
  return `next ${pad2(at.getUTCHours())}:${pad2(at.getUTCMinutes())} UTC`;
}

/** Colour of an outcome, from the established families only; the component maps it to classes. */
export type OutcomeTone = "green" | "amber" | "red" | "gray";

const OUTCOMES: Record<MaintenanceTaskOutcome, { label: string; tone: OutcomeTone }> = {
  succeeded: { label: "Succeeded", tone: "green" },
  // Ran to the end, but some elements failed.
  partial: { label: "Partial", tone: "amber" },
  // Did nothing on purpose (kill switch, nothing configured, missing input).
  skipped: { label: "Skipped", tone: "gray" },
  failed: { label: "Failed", tone: "red" },
  // Not started: the run ran out of time, lost its lease or the host shut down; the task stays due.
  deferred: { label: "Deferred", tone: "amber" },
};

function isKnownOutcome(outcome: string): outcome is MaintenanceTaskOutcome {
  return (SHARED_MANIFEST.maintenanceTaskOutcomes as readonly string[]).includes(outcome);
}

/** Label and tone of an outcome; one a newer backend added shows its own name in gray. */
export function outcomeView(outcome: string): { label: string; tone: OutcomeTone } {
  return isKnownOutcome(outcome) ? OUTCOMES[outcome] : { label: outcome, tone: "gray" };
}

/** A duration; under a second reads "<1s" rather than "0s". */
function durationText(ms: number): string {
  return ms < 1000 ? "<1s" : formatDuration(ms / 1000);
}

/** Hover text of a task's last result: outcome, who ran it, when and how long, failures in a row, then its summary or error. */
export function lastRunTitle(task: MaintenanceTaskInfo): string {
  const last = task.lastRun;
  if (!last) return "Not run since the task catalog exists.";
  const lines = [
    `${outcomeView(last.outcome).label}: ${new Date(last.startedAt).toLocaleString()} by ${last.triggeredBy}, ${durationText(last.durationMs)}.`,
  ];
  if (task.consecutiveFailures > 1) lines.push(`Failed or partial ${task.consecutiveFailures} runs in a row.`);
  const detail = last.error ?? last.summary;
  if (detail) lines.push(detail);
  return lines.join("\n");
}

/** The tasks grouped in the manifest's group order, run order inside a group; a group a newer backend added comes last. */
export function groupTasks(tasks: readonly MaintenanceTaskInfo[]): { group: string; tasks: MaintenanceTaskInfo[] }[] {
  const order: string[] = [...SHARED_MANIFEST.maintenanceTaskGroups];
  for (const task of tasks) if (!order.includes(task.group)) order.push(task.group);
  return order
    .map((group) => ({ group, tasks: tasks.filter((t) => t.group === group) }))
    .filter((g) => g.tasks.length > 0);
}

export function groupLabel(group: string): string {
  return group.charAt(0).toUpperCase() + group.slice(1);
}

// ── Run status ────────────────────────────────────────────────────────────────

/** A run this page queued: its id from the 202 and when, so the wait for it can give up. */
export interface QueuedRun {
  runId: string;
  sinceMs: number;
}

/** GET shows the run: it started (latest run) or the lease turned it away (latest skipped request). */
export function requestShownUp(data: MaintenanceTasksResponse, runId: string): boolean {
  return data.lastRun?.runId === runId || data.lastSkipped?.runId === runId;
}

/** Whether a queued run is still awaited after a GET (`data` null when it failed): not shown up and not given up on. */
export function isQueuedPending(data: MaintenanceTasksResponse | null, queued: QueuedRun, nowMs: number): boolean {
  return !(data && requestShownUp(data, queued.runId)) && nowMs - queued.sinceMs < QUEUED_GIVE_UP_MS;
}

/** Poll while a run holds the lease or a queued run has not shown up yet; otherwise nothing changes on its own. */
export function shouldPoll(data: MaintenanceTasksResponse | null, queued: QueuedRun | null): boolean {
  return (data?.runActive ?? false) || queued !== null;
}

export type StatusTone = "normal" | "warn" | "error";

export interface MaintenanceStatus {
  text: string;
  tone: StatusTone;
}

/** The runs this page queued: the one GET has not shown yet, and the latest at all (for "your request" wording). */
export interface OwnRuns {
  queued: QueuedRun | null;
  ownRunId: string | null;
}

const isLabel = (run: MaintenanceRunInfo, label: string) => run.requested.length === 1 && run.requested[0] === label;

/** The tasks a run works through, in run order; null for a timer run, which picks the due ones as it starts. */
function plannedTasks(run: MaintenanceRunInfo, catalog: readonly MaintenanceTaskInfo[]): string[] | null {
  if (isLabel(run, REQUESTED_DUE)) return null;
  if (isLabel(run, REQUESTED_ALL)) return catalog.map((t) => t.name);
  return catalog.filter((t) => run.requested.includes(t.name)).map((t) => t.name);
}

function runningText(run: MaintenanceRunInfo | undefined, catalog: readonly MaintenanceTaskInfo[], nowMs: number): string {
  // The lease is held but no row names a task: a run that has not written its row yet, or one that wrote its
  // finish and has not released the lease yet.
  if (!run || run.finishedAt || !run.currentTask) return "A maintenance run is active.";
  const started = `started ${formatRelativeTime(run.startedAt, nowMs)}`;
  const planned = plannedTasks(run, catalog);
  if (!planned) return `Timer run on ${run.currentTask} (${started}).`;
  const position = planned.indexOf(run.currentTask) + 1;
  const step = position > 0 ? `task ${position} of ${planned.length}: ${run.currentTask}` : run.currentTask;
  return `Running ${step} (${started} by ${run.triggeredBy}).`;
}

function finishedStatus(
  run: MaintenanceRunInfo,
  finishedAt: string,
  catalog: readonly MaintenanceTaskInfo[],
  nowMs: number,
): MaintenanceStatus {
  const counts = new Map<string, number>();
  const ranHere = new Set<string>();
  for (const task of catalog) {
    if (task.lastRun?.runId !== run.runId) continue;
    ranHere.add(task.name);
    counts.set(task.lastRun.outcome, (counts.get(task.lastRun.outcome) ?? 0) + 1);
  }
  // A task the run did not get to (deferred) writes no row of this run.
  const notRun = (plannedTasks(run, catalog) ?? []).filter((name) => !ranHere.has(name)).length;

  const known: string[] = [...SHARED_MANIFEST.maintenanceTaskOutcomes];
  const order = [...known, ...[...counts.keys()].filter((o) => !known.includes(o))];
  const parts = order.filter((o) => counts.has(o)).map((o) => `${counts.get(o)} ${outcomeView(o).label.toLowerCase()}`);
  if (notRun > 0) parts.push(`${notRun} not run`);

  const kind = isLabel(run, REQUESTED_DUE) ? "Last timer run" : "Last run";
  const took = durationText(Date.parse(finishedAt) - Date.parse(run.startedAt));
  const text = `${kind} finished ${formatRelativeTime(finishedAt, nowMs)} after ${took}${parts.length > 0 ? `: ${parts.join(", ")}` : ""}.`;
  const unclear = notRun > 0 || [...counts.keys()].some((o) => o !== "succeeded" && o !== "skipped");
  return { text, tone: counts.has("failed") ? "error" : unclear ? "warn" : "normal" };
}

/**
 * The status line of the card: a run this page queued until GET shows it, then the run that holds the lease (task n
 * of m), a request the lease turned away, a run that stopped without finishing, or the counts of the last run.
 * Null while there is nothing to say (no data yet). Relative times read against `nowMs`, the time of the GET.
 */
export function maintenanceStatus(data: MaintenanceTasksResponse | null, own: OwnRuns, nowMs: number): MaintenanceStatus | null {
  if (own.queued && !data?.runActive && !(data && requestShownUp(data, own.queued.runId))) {
    return { text: "Run queued; waiting for it to start.", tone: "normal" };
  }
  if (!data) return null;
  if (data.runActive) return { text: runningText(data.lastRun, data.tasks, nowMs), tone: "normal" };

  // Present only while it is newer than the latest run: nothing has run since.
  const skipped = data.lastSkipped;
  if (skipped) {
    const when = formatRelativeTime(skipped.startedAt, nowMs);
    return {
      text:
        skipped.runId === own.ownRunId
          ? `Your request was skipped because another run was active (${when}). Run it again.`
          : `A request by ${skipped.triggeredBy} was skipped because another run was active (${when}).`,
      tone: "warn",
    };
  }

  const run = data.lastRun;
  if (!run) return { text: "No run recorded yet.", tone: "normal" };
  // No finish while no run holds the lease: a host restart or timeout stopped it at its current task.
  if (run.interrupted || !run.finishedAt) {
    const at = run.currentTask ? ` at ${run.currentTask}` : "";
    return { text: `Last run interrupted${at} (started ${formatRelativeTime(run.startedAt, nowMs)}).`, tone: "warn" };
  }
  return finishedStatus(run, run.finishedAt, data.tasks, nowMs);
}
