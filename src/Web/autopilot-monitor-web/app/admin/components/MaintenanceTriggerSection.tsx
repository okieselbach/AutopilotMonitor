"use client";

import { useState, type ReactNode } from "react";
import { api } from "@/lib/api";
import { ApiError, apiErrorText, fetchJson, jsonBody } from "@/lib/apiClient";
import { CONFIG_PATH_PREFIX, invalidateCachedAuthFetch } from "@/lib/cachedAuthFetch";
import { formatRelativeTime } from "@/lib/push/pushFormat";
import { useCanMutatePlatform } from "@/hooks/useCanMutatePlatform";
import { SectionCardHeader } from "@/components/SectionCardHeader";
import { ContextPill } from "@/components/diagnostics/DiagnosticsPathRow";
import type {
  CheckEntraTenantsResponse,
  GetLatestVersionsResponse,
  MaintenanceTaskInfo,
  TriggerMaintenanceRequest,
  TriggerMaintenanceResponse,
} from "@/lib/generated/wire-types.generated";
import { entraTenantCheckNotice } from "./entraTenantCheckResult";
import {
  buildTriggerRequest,
  cadenceText,
  dateTaskNames,
  groupLabel,
  groupTasks,
  lastRunTitle,
  maintenanceStatus,
  maxTargetDate,
  nextRunText,
  outcomeView,
  runBlockedReason,
  selectedNames,
  selectionState,
  toggleAll,
  toggleTask,
  type OutcomeTone,
  type SelectionState,
  type StatusTone,
} from "./maintenanceTaskSelection";
import { useMaintenanceTasks } from "./useMaintenanceTasks";

// The Entra check runs inside the request: seconds as a rule, at most its 100 s budget on the backend.
const ENTRA_CHECK_TIMEOUT_MS = 150_000;

const CHECKBOX = "h-4 w-4 flex-shrink-0 rounded border-gray-300 dark:border-gray-600 text-purple-600 accent-purple-600 focus:ring-purple-500";

const OUTCOME_PILL: Record<OutcomeTone, string> = {
  green: "bg-green-100 text-green-800 dark:bg-green-900/40 dark:text-green-300",
  amber: "bg-amber-100 text-amber-800 dark:bg-amber-900/40 dark:text-amber-300",
  red: "bg-red-100 text-red-800 dark:bg-red-900/40 dark:text-red-300",
  // One step lighter than the row (dark:bg-gray-700) so the pill keeps its shape there.
  gray: "bg-gray-100 text-gray-800 dark:bg-gray-600 dark:text-gray-200",
};

const STATUS_TEXT: Record<StatusTone, string> = {
  normal: "text-purple-900 dark:text-gray-200",
  warn: "text-amber-800 dark:text-amber-300",
  error: "text-red-700 dark:text-red-300",
};

interface MaintenanceTriggerSectionProps {
  getAccessToken: () => Promise<string | null>;
  setError: (error: string | null) => void;
  setSuccessMessage: (message: string | null) => void;
}

interface MaintenanceActionCardProps {
  title: string;
  children: ReactNode;
  busy: boolean;
  busyLabel: string;
  label: string;
  /** SVG path of the button icon (24×24 outline). */
  iconPath: string;
  onRun: () => void;
}

/** One synchronous maintenance action: what it does on the left, its button on the right. */
function MaintenanceActionCard({ title, children, busy, busyLabel, label, iconPath, onRun }: MaintenanceActionCardProps) {
  return (
    <div className="bg-white dark:bg-gray-700 border border-purple-300 dark:border-purple-600 rounded-lg p-4">
      <div className="flex items-start justify-between gap-4">
        <div className="flex-1">
          <p className="text-sm font-semibold text-purple-900 dark:text-purple-100 mb-1">{title}</p>
          <p className="text-xs text-gray-600 dark:text-gray-400">{children}</p>
        </div>
        <button
          onClick={onRun}
          disabled={busy}
          className="flex-shrink-0 px-4 py-2 bg-white dark:bg-gray-600 border border-purple-400 dark:border-purple-500 text-purple-700 dark:text-purple-200 rounded-lg hover:bg-purple-50 dark:hover:bg-gray-500 disabled:opacity-50 disabled:cursor-not-allowed transition-all text-sm font-medium flex items-center space-x-2"
        >
          {busy ? (
            <>
              <div className="animate-spin rounded-full h-4 w-4 border-b-2 border-purple-600"></div>
              <span>{busyLabel}</span>
            </>
          ) : (
            <>
              <svg className="w-4 h-4" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d={iconPath} />
              </svg>
              <span>{label}</span>
            </>
          )}
        </button>
      </div>
    </div>
  );
}

interface MaintenanceRunBarProps {
  state: SelectionState;
  selectedCount: number;
  taskCount: number;
  /** The selected tasks that take a date; the date field shows only while there is one. */
  dateTasks: string[];
  date: string;
  /** Latest selectable day (yyyy-MM-dd). */
  maxDate: string;
  onToggleAll: () => void;
  onDateChange: (date: string) => void;
  onRun: () => void;
  /** Why the run button is off; null while it may run. */
  blockedReason: string | null;
  queuing: boolean;
}

/** The Global Admin's controls above the task list: "Run all" (mixed while some are selected), the day, and the run button. */
export function MaintenanceRunBar({
  state,
  selectedCount,
  taskCount,
  dateTasks,
  date,
  maxDate,
  onToggleAll,
  onDateChange,
  onRun,
  blockedReason,
  queuing,
}: MaintenanceRunBarProps) {
  return (
    <div className="flex flex-wrap items-center gap-x-4 gap-y-2 rounded-lg border border-purple-200 dark:border-purple-600 bg-purple-50 dark:bg-gray-700 p-3">
      <label className="flex cursor-pointer items-center gap-2 text-sm font-medium text-purple-900 dark:text-purple-100">
        <input
          type="checkbox"
          checked={state === "all"}
          aria-checked={state === "some" ? "mixed" : undefined}
          ref={(el) => {
            if (el) el.indeterminate = state === "some";
          }}
          onChange={onToggleAll}
          className={CHECKBOX}
        />
        Run all
      </label>
      <span className="text-xs text-gray-600 dark:text-gray-400">{`${selectedCount} of ${taskCount} selected`}</span>
      {dateTasks.length > 0 && (
        <label className="flex flex-wrap items-center gap-2 text-xs text-purple-900 dark:text-purple-100">
          <span className="font-medium">Day (optional)</span>
          <input
            type="date"
            value={date}
            max={maxDate}
            onChange={(e) => onDateChange(e.target.value)}
            className="px-2 py-1 border border-purple-300 dark:border-purple-600 rounded-md text-xs bg-white dark:bg-gray-600 text-gray-900 dark:text-gray-100 focus:ring-2 focus:ring-purple-500 focus:border-purple-500"
          />
          <span className="text-gray-600 dark:text-gray-400">{`for ${dateTasks.join(", ")}; empty = their usual day`}</span>
        </label>
      )}
      <button
        type="button"
        onClick={onRun}
        disabled={blockedReason !== null}
        title={blockedReason ?? undefined}
        className="ml-auto px-5 py-2 bg-gradient-to-r from-purple-600 to-violet-600 text-white rounded-lg hover:from-purple-700 hover:to-violet-700 disabled:opacity-50 disabled:cursor-not-allowed transition-all shadow-md hover:shadow-lg flex items-center space-x-2 text-sm"
      >
        {queuing ? (
          <>
            <div className="animate-spin rounded-full h-4 w-4 border-b-2 border-white"></div>
            <span>Queuing...</span>
          </>
        ) : (
          <>
            <svg className="w-4 h-4" fill="none" stroke="currentColor" viewBox="0 0 24 24">
              <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M14.752 11.168l-3.197-2.132A1 1 0 0010 9.87v4.263a1 1 0 001.555.832l3.197-2.132a1 1 0 000-1.664z" />
              <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M21 12a9 9 0 11-18 0 9 9 0 0118 0z" />
            </svg>
            <span>{state === "all" ? "Run all" : "Run selected"}</span>
          </>
        )}
      </button>
    </div>
  );
}

interface TaskRowProps {
  task: MaintenanceTaskInfo;
  /** The time of the GET; the relative times read against it. */
  nowMs: number;
  /** Present for a Global Admin: the row gets its checkbox. */
  selection?: { checked: boolean; onToggle: () => void };
}

/**
 * One task per row. From `sm` up everything sits on one line — name (truncated, full name in the tooltip),
 * description, cadence, last result, next run. Below `sm` the name owns the first line and wraps in full,
 * the description and the pills follow on their own lines.
 */
function TaskRow({ task, nowMs, selection }: TaskRowProps) {
  const last = task.lastRun;
  const outcome = last ? outcomeView(last.outcome) : null;
  const next = nextRunText(task.nextDueAt);
  const name = (
    <span className="min-w-0 break-all font-mono text-xs text-gray-900 dark:text-gray-100 sm:truncate sm:break-normal" title={task.name}>
      {task.name}
    </span>
  );
  return (
    <li className="flex min-w-0 flex-wrap items-center gap-x-2 gap-y-1 rounded-md border border-purple-200 dark:border-purple-800 bg-white dark:bg-gray-700 px-2.5 py-1 sm:flex-nowrap">
      {selection ? (
        <label className="flex min-w-0 basis-full cursor-pointer items-center gap-2 sm:w-56 sm:flex-none sm:basis-auto">
          <input type="checkbox" checked={selection.checked} onChange={selection.onToggle} className={CHECKBOX} />
          {name}
        </label>
      ) : (
        <span className="flex min-w-0 basis-full sm:w-56 sm:flex-none sm:basis-auto">{name}</span>
      )}
      <span
        className="min-w-0 basis-full text-xs text-gray-600 dark:text-gray-400 sm:flex-1 sm:basis-auto sm:truncate"
        title={task.description}
      >
        {task.description}
      </span>
      <ContextPill className="bg-gray-100 dark:bg-gray-700">{cadenceText(task.periodHours, task.anchorHourUtc)}</ContextPill>
      <span
        className="inline-flex flex-shrink-0 items-center gap-1 whitespace-nowrap text-[11px] text-gray-500 dark:text-gray-400"
        title={lastRunTitle(task)}
      >
        {last && outcome ? (
          <>
            <span className={`rounded-full px-1.5 py-0.5 text-[10px] font-medium leading-none ${OUTCOME_PILL[outcome.tone]}`}>
              {outcome.label}
            </span>
            {formatRelativeTime(last.startedAt, nowMs)}
          </>
        ) : (
          "not run yet"
        )}
      </span>
      {next && task.nextDueAt && (
        <span
          className="flex-shrink-0 whitespace-nowrap text-[11px] text-gray-500 dark:text-gray-400"
          title={new Date(task.nextDueAt).toLocaleString()}
        >
          {next}
        </span>
      )}
    </li>
  );
}

export function MaintenanceTriggerSection({
  getAccessToken,
  setError,
  setSuccessMessage,
}: MaintenanceTriggerSectionProps) {
  // POST maintenance/trigger and the Entra check are GlobalAdminOnly; a Global Reader sees the list read-only.
  const canRun = useCanMutatePlatform();
  const { data, fetchedAtMs, error: loadError, queued, ownRunId, refresh, trackQueued } = useMaintenanceTasks(getAccessToken);
  const [selected, setSelected] = useState<ReadonlySet<string>>(() => new Set());
  const [date, setDate] = useState("");
  // Latest selectable day (yesterday, UTC), fixed at mount — render must stay pure
  // (react-hooks/purity) and the cap doesn't need a live midnight rollover.
  const [maxDate] = useState(() => maxTargetDate(new Date()));
  const [queuing, setQueuing] = useState(false);
  const [refreshingVersions, setRefreshingVersions] = useState(false);
  const [checkingEntra, setCheckingEntra] = useState(false);

  const tasks = data?.tasks ?? [];
  const state = selectionState(tasks, selected);
  const request = buildTriggerRequest(tasks, selected, date);
  const status = maintenanceStatus(data, { queued, ownRunId }, fetchedAtMs);
  const blockedReason = runBlockedReason({
    hasRequest: request !== null,
    runActive: data?.runActive ?? false,
    queued: queued !== null,
    queuing,
  });

  const handleRefreshLatestVersions = async () => {
    try {
      setRefreshingVersions(true);
      setError(null);
      setSuccessMessage(null);

      const versions = await fetchJson<GetLatestVersionsResponse>(api.config.latestVersions({ refresh: true }), getAccessToken, {
        method: "GET",
      });
      invalidateCachedAuthFetch(CONFIG_PATH_PREFIX);
      const agentVer = versions.latestAgentVersion ?? "unknown";
      const bootstrapVer = versions.latestBootstrapScriptVersion ?? "unknown";
      const fetchedAt = versions.fetchedAtUtc ? new Date(versions.fetchedAtUtc).toISOString().replace("T", " ").substring(0, 19) + " UTC" : "now";
      setSuccessMessage(`Version cache refreshed: agent=${agentVer}, bootstrap=${bootstrapVer} (fetched ${fetchedAt})`);

      setTimeout(() => setSuccessMessage(null), 8000);
    } catch (err) {
      console.error("Error refreshing latest versions:", err);
      setError(apiErrorText(err, "Failed to refresh latest versions"));
    } finally {
      setRefreshingVersions(false);
    }
  };

  const handleCheckEntraTenants = async () => {
    try {
      setCheckingEntra(true);
      setError(null);
      setSuccessMessage(null);

      const result = await fetchJson<CheckEntraTenantsResponse>(api.maintenance.entraTenantCheck(), getAccessToken, {
        method: "POST",
        signal: AbortSignal.timeout(ENTRA_CHECK_TIMEOUT_MS),
      });
      setSuccessMessage(entraTenantCheckNotice(result));

      setTimeout(() => setSuccessMessage(null), 20_000);
    } catch (err) {
      // 409 = a check is already running on that instance, which is not an error for the operator.
      if (err instanceof ApiError && err.status === 409) {
        setSuccessMessage("A tenant check against Microsoft Entra is already running.");
        setTimeout(() => setSuccessMessage(null), 5000);
        return;
      }
      console.error("Error checking tenants in Microsoft Entra:", err);
      setError(apiErrorText(err, "Failed to check the tenants in Microsoft Entra"));
    } finally {
      setCheckingEntra(false);
    }
  };

  const handleRun = async () => {
    if (!request) return;
    try {
      setQueuing(true);
      setError(null);
      setSuccessMessage(null);

      // 202 = queued: the run reports through GET maintenance/tasks, which the status line follows.
      const queuedRun = await fetchJson<TriggerMaintenanceResponse>(api.maintenance.trigger(), getAccessToken, {
        method: "POST",
        body: jsonBody<TriggerMaintenanceRequest>(request),
      });
      trackQueued(queuedRun.runId);
      const count = queuedRun.tasks.length;
      const day = queuedRun.targetDate ? ` for ${queuedRun.targetDate}` : "";
      setSuccessMessage(`Maintenance run queued: ${count} ${count === 1 ? "task" : "tasks"}${day}.`);
      setTimeout(() => setSuccessMessage(null), 5000);
    } catch (err) {
      // 409 = a run is active, which is not an error for the operator.
      if (err instanceof ApiError && err.status === 409) {
        setSuccessMessage([err.message, err.hint].filter(Boolean).join(" "));
        setTimeout(() => setSuccessMessage(null), 8000);
        refresh();
        return;
      }
      console.error("Error triggering maintenance:", err);
      setError(apiErrorText(err, "Failed to queue the maintenance run"));
    } finally {
      setQueuing(false);
    }
  };

  return (
    <div className="bg-gradient-to-br from-purple-50 to-violet-50 dark:from-gray-800 dark:to-gray-800 border-2 border-purple-300 dark:border-purple-700 rounded-lg shadow-lg">
      <SectionCardHeader
        tone="adminPurple"
        iconPath="M13 10V3L4 14h7v7l9-11h-7z"
        title="Maintenance"
        subtitle="Platform-wide maintenance tasks, their cadence and last result"
      />
      <div className="p-6 space-y-4">
        <p className="text-sm text-purple-900 dark:text-gray-200">
          {`The 2-hour timer runs each task when its cadence makes it due; it never runs the on-request ones.${canRun ? " Select tasks to run them now." : ""}`}
        </p>
        {canRun && (
          <MaintenanceRunBar
            state={state}
            selectedCount={selectedNames(tasks, selected).length}
            taskCount={tasks.length}
            dateTasks={dateTaskNames(tasks, selected)}
            date={date}
            maxDate={maxDate}
            onToggleAll={() => setSelected(toggleAll(tasks, state))}
            onDateChange={setDate}
            onRun={() => void handleRun()}
            blockedReason={blockedReason}
            queuing={queuing}
          />
        )}
        {status && (
          <div className="flex items-center justify-between gap-3">
            <p role="status" className={`text-sm ${STATUS_TEXT[status.tone]}`}>
              {status.text}
            </p>
            <button
              type="button"
              onClick={refresh}
              className="shrink-0 px-3 py-1 text-xs font-medium border border-purple-300 dark:border-purple-700 text-purple-700 dark:text-purple-200 rounded hover:bg-purple-100 dark:hover:bg-purple-900/40"
            >
              Refresh
            </button>
          </div>
        )}
        {loadError && (
          <p className="text-sm text-red-700 dark:text-red-300">{data ? `Refresh failed: ${loadError}` : loadError}</p>
        )}
        {!data && !loadError && <p className="text-sm text-gray-500 dark:text-gray-400">Loading the maintenance tasks...</p>}
        {groupTasks(tasks).map((group) => (
          <div key={group.group}>
            <h3 className="text-xs font-semibold text-purple-700 dark:text-purple-300 uppercase tracking-wide mb-1">{groupLabel(group.group)}</h3>
            <ul className="space-y-1">
              {group.tasks.map((task) => (
                <TaskRow
                  key={task.name}
                  task={task}
                  nowMs={fetchedAtMs}
                  selection={
                    canRun
                      ? { checked: selected.has(task.name), onToggle: () => setSelected((s) => toggleTask(s, task.name)) }
                      : undefined
                  }
                />
              ))}
            </ul>
          </div>
        ))}
        {canRun && (
          <div className="bg-white dark:bg-gray-700 border border-purple-300 dark:border-purple-600 rounded-lg p-3">
            <div className="flex items-start space-x-2">
              <svg className="w-5 h-5 text-purple-600 dark:text-purple-400 mt-0.5 flex-shrink-0" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M12 9v2m0 4h.01m-6.938 4h13.856c1.54 0 2.502-1.667 1.732-3L13.732 4c-.77-1.333-2.694-1.333-3.464 0L3.34 16c-.77 1.333.192 3 1.732 3z" />
              </svg>
              <p className="text-sm text-gray-800 dark:text-gray-200">
                <strong>Runs across all tenants.</strong>{" "}A run is queued and works in the background; only one run is
                active at a time, the 2-hour timer included. Run all also starts the on-request tasks, among them full
                scans of the session tables.
              </p>
            </div>
          </div>
        )}
        <MaintenanceActionCard
          title="Refresh Latest Agent / Bootstrap Version Cache"
          busy={refreshingVersions}
          busyLabel="Reloading..."
          label="Reload Now"
          iconPath="M4 4v5h.582m15.356 2A8.001 8.001 0 004.582 9m0 0H9m11 11v-5h-.581m0 0a8.003 8.003 0 01-15.357-2m15.357 2H15"
          onRun={handleRefreshLatestVersions}
        >
          Bypasses the 12h in-memory cache and re-fetches <code className="text-xs bg-purple-50 dark:bg-gray-800 px-1 py-0.5 rounded">version.json</code> from blob storage.
          Use this immediately after publishing a new agent or bootstrap script build to see the new version in session badges.
        </MaintenanceActionCard>
        {canRun && (
          <MaintenanceActionCard
            title="Check Tenants in Microsoft Entra"
            busy={checkingEntra}
            busyLabel="Checking..."
            label="Check Now"
            iconPath="M21 21l-6-6m2-5a7 7 0 11-14 0 7 7 0 0114 0z"
            onRun={handleCheckEntraTenants}
          >
            Asks Microsoft Entra&apos;s public sign-in metadata about every tenant. A tenant Entra no longer knows (AADSTS90002) is
            marked &quot;not found&quot; in Tenant Management (Region filter &quot;Not in Entra&quot;); nothing is restricted. The mark clears
            by itself when the tenant answers in a later check or one of its users signs in. Usually takes a few seconds.
          </MaintenanceActionCard>
        )}
      </div>
    </div>
  );
}
