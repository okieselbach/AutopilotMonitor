"use client";

import { useCallback, useState } from "react";
import { api } from "@/lib/api";
import { ApiError, apiErrorText, fetchOk } from "@/lib/apiClient";
import { parseOpsDetails, type OpsRunLifecycle } from "@/hooks/opsRunStatus";
import { useOpsRunStatus } from "@/hooks/useOpsRunStatus";

interface CompletedDetails {
  tenantsProcessed?: number;
  sessionsEnqueued?: number;
  durationMs?: number;
  abortedByBudget?: boolean;
  abortedByKillSwitch?: boolean;
  part?: number;
  continuesAtTenantId?: string | null;
}

type BannerState =
  | { kind: "loading" }
  | { kind: "active"; since: string; triggeredBy: string; part: number }
  | { kind: "interrupted"; since: string; triggeredBy: string; part: number }
  | { kind: "budget-exceeded"; at: string; details: CompletedDetails }
  | { kind: "failed"; at: string; message: string }
  | { kind: "idle"; at: string; details: CompletedDetails }
  | { kind: "none" }; // no lifecycle events in the window — render nothing

// Upper bound of one part of a session-deletion run: the invocation ends at the host's functionTimeout (host.json,
// 60 min) at the latest. The retention fanout stops itself at its 50-min budget before that, and the 60-min
// watchdog reports anything longer as severe. A Started older than that without Completed/Failed belongs to a
// run the host stopped (deploy, restart, timeout). The 5 min on top cover the lease's 60 s expiry and the clock
// skew between browser and server. Should a run still hold the lease, the trigger answers 409.
const RUN_MAX_ACTIVE_MS = 65 * 60_000;

// The next part of a run starts 90 s after the one before (HandOverDelay in SessionDeletionMaintenanceFunction),
// plus the queue's polling interval and a cold start.
const NEXT_PART_MAX_GAP_MS = 10 * 60_000;

const LIFECYCLE: OpsRunLifecycle = {
  category: "Maintenance",
  started: "SessionDeletionMaintenanceStarted",
  completed: "SessionDeletionMaintenanceCompleted",
  failed: "SessionDeletionMaintenanceFailed",
  maxActiveMs: RUN_MAX_ACTIVE_MS,
  parts: {
    continues: (details) => parseOpsDetails<CompletedDetails>(details).continuesAtTenantId != null,
    maxGapMs: NEXT_PART_MAX_GAP_MS,
  },
};

/**
 * What one run does, shown in every banner state: "Run now" is the only way to start a run by hand, and a
 * session stuck in Preparing is released by nothing else. The hour and the 30 minutes are StalePreparingAge
 * and StrandedQueuedAge of the backend's SessionDeletionMaintenanceFunction; the kill switch skips only the
 * retention fanout there.
 */
function WhatARunDoes() {
  return (
    <span className="mt-1 block text-xs opacity-80">
      A run queues sessions past their retention for deletion (not while the Cascade-Delete Kill-Switch is on),
      releases sessions whose deletion was interrupted during preparation over an hour ago, and reports deletions
      the worker has not picked up for 30 minutes. A large backlog is worked off in several parts.
    </span>
  );
}

/**
 * Status banner for the session-deletion maintenance run (12h retention fanout + GC sweeps).
 * Derives its state purely from the SessionDeletionMaintenance* ops events (deriveOpsRunStatus):
 * the latest Started newer than the latest terminal event (Completed/Failed) is an active run,
 * or an interrupted one once it is older than RUN_MAX_ACTIVE_MS; a run with several parts stays
 * active between them; otherwise the latest terminal event decides between budget-exceeded /
 * failed / idle. The "Run now" button POSTs the manual
 * trigger (202 = queued, 409 = already active).
 */
export function MaintenanceStatusBanner({
  getAccessToken,
  setError,
  setSuccessMessage,
}: {
  getAccessToken: (forceRefresh?: boolean) => Promise<string | null>;
  setError: (error: string | null) => void;
  setSuccessMessage: (message: string | null) => void;
}) {
  const { status, refresh } = useOpsRunStatus(getAccessToken, setError, LIFECYCLE);
  const [triggering, setTriggering] = useState(false);

  let state: BannerState;
  if (status.kind === "completed") {
    const details = parseOpsDetails<CompletedDetails>(status.details);
    state = details.abortedByBudget
      ? { kind: "budget-exceeded", at: status.at, details }
      : { kind: "idle", at: status.at, details };
  } else {
    state = status;
  }

  const triggerRun = useCallback(async () => {
    setTriggering(true);
    try {
      // 202 = queued; 409 = a run is already active (not an error for the operator).
      const queued = await fetchOk(api.sessionDeletions.triggerMaintenance(), getAccessToken, { method: "POST" })
        .then(() => true)
        .catch((err: unknown) => {
          if (err instanceof ApiError && err.status === 409) return false;
          throw err;
        });
      setSuccessMessage(queued ? "Maintenance run queued — it will appear here as active shortly." : "A maintenance run is already active.");
      refresh();
    } catch (err) {
      setError(apiErrorText(err));
    } finally {
      setTriggering(false);
    }
  }, [getAccessToken, setError, setSuccessMessage, refresh]);

  if (state.kind === "loading" || state.kind === "none") return null;

  const runNowButton = (
    <button
      onClick={() => void triggerRun()}
      disabled={triggering}
      className="shrink-0 px-3 py-1.5 text-xs font-medium bg-purple-600 text-white rounded hover:bg-purple-700 disabled:opacity-50"
    >
      {triggering ? "Queuing…" : "Run now"}
    </button>
  );

  if (state.kind === "active") {
    return (
      <div className="flex items-center justify-between gap-4 rounded-md border border-purple-200 dark:border-purple-800 bg-purple-50 dark:bg-purple-900/20 px-4 py-3">
        <p className="text-sm text-purple-800 dark:text-purple-200">
          <span className="font-medium">Maintenance run active</span> — {state.part > 1 ? `part ${state.part} ` : ""}started{" "}
          {new Date(state.since).toLocaleString()} (triggered by {state.triggeredBy}). Retention
          deletions enqueued by this run appear under In-Flight.
          <WhatARunDoes />
        </p>
        <button
          onClick={refresh}
          className="shrink-0 px-3 py-1.5 text-xs font-medium border border-purple-300 dark:border-purple-700 text-purple-700 dark:text-purple-200 rounded hover:bg-purple-100 dark:hover:bg-purple-900/40"
        >
          Refresh
        </button>
      </div>
    );
  }

  if (state.kind === "interrupted") {
    return (
      <div className="flex items-center justify-between gap-4 rounded-md border border-amber-200 dark:border-amber-800 bg-amber-50 dark:bg-amber-900/20 px-4 py-3">
        <p className="text-sm text-amber-800 dark:text-amber-200">
          <span className="font-medium">Last maintenance run did not finish</span>
          {" "}
          {`— ${state.part > 1 ? `part ${state.part} ` : ""}started ${new Date(state.since).toLocaleString()} (triggered by ${state.triggeredBy}) and never reached its end, so a deploy, a restart or the host timeout most likely stopped it. The next scheduled run comes every 12 h at 00:00 / 12:00 UTC — or trigger a run now.`}
          <WhatARunDoes />
        </p>
        {runNowButton}
      </div>
    );
  }

  if (state.kind === "budget-exceeded") {
    return (
      <div className="flex items-center justify-between gap-4 rounded-md border border-amber-200 dark:border-amber-800 bg-amber-50 dark:bg-amber-900/20 px-4 py-3">
        <p className="text-sm text-amber-800 dark:text-amber-200">
          <span className="font-medium">Last run stopped at the 50-minute budget</span> (
          {new Date(state.at).toLocaleString()}) after processing {state.details.tenantsProcessed ?? 0}{" "}
          tenants ({state.details.sessionsEnqueued ?? 0} sessions enqueued). The rest of the tenant it
          stopped at resumes with the next scheduled run (every 12 h at 00:00 / 12:00 UTC) — or
          trigger a run now.
          <WhatARunDoes />
        </p>
        {runNowButton}
      </div>
    );
  }

  if (state.kind === "failed") {
    return (
      <div className="flex items-center justify-between gap-4 rounded-md border border-red-200 dark:border-red-800 bg-red-50 dark:bg-red-900/20 px-4 py-3">
        <p className="text-sm text-red-800 dark:text-red-200">
          <span className="font-medium">Last maintenance run failed</span> (
          {new Date(state.at).toLocaleString()}): {state.message}
          <WhatARunDoes />
        </p>
        {runNowButton}
      </div>
    );
  }

  // idle — subtle last-run summary
  return (
    <div className="flex items-center justify-between gap-4 rounded-md border border-gray-200 dark:border-gray-700 bg-white dark:bg-gray-800 px-4 py-3">
      <p className="text-sm text-gray-600 dark:text-gray-400">
        Last maintenance run completed {new Date(state.at).toLocaleString()}
        {(state.details.part ?? 1) > 1 ? ` in ${state.details.part} parts, the last one` : ""} — tenants=
        {state.details.tenantsProcessed ?? 0}, enqueued={state.details.sessionsEnqueued ?? 0}
        {typeof state.details.durationMs === "number"
          ? `, ${Math.round(state.details.durationMs / 60000)} min`
          : ""}
        . Next scheduled run: every 12 h at 00:00 / 12:00 UTC.
        <WhatARunDoes />
      </p>
      {runNowButton}
    </div>
  );
}
