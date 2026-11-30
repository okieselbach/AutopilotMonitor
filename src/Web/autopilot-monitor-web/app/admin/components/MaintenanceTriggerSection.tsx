"use client";

import { useState, type ReactNode } from "react";
import { api } from "@/lib/api";
import { ApiError, apiErrorText, fetchJson, fetchOk } from "@/lib/apiClient";
import { CONFIG_PATH_PREFIX, invalidateCachedAuthFetch } from "@/lib/cachedAuthFetch";
import { parseOpsDetails, useOpsRunStatus, type OpsRunLifecycle } from "@/hooks/useOpsRunStatus";
import { SectionCardHeader } from "@/components/SectionCardHeader";
import type { CheckEntraTenantsResponse, GetLatestVersionsResponse } from "@/lib/generated/wire-types.generated";
import { entraTenantCheckNotice } from "./entraTenantCheckResult";

const LIFECYCLE: OpsRunLifecycle = {
  category: "Maintenance",
  started: "MaintenanceStarted",
  completed: "MaintenanceCompleted",
  failed: "MaintenanceFailed",
};

// A run takes a few minutes; while one is active the status line follows it on its own.
const POLL_WHILE_ACTIVE_MS = 15_000;

// The Entra check runs inside the request: seconds as a rule, at most its 100 s budget on the backend.
const ENTRA_CHECK_TIMEOUT_MS = 150_000;

interface MaintenanceTriggerSectionProps {
  getAccessToken: () => Promise<string | null>;
  setError: (error: string | null) => void;
  setSuccessMessage: (message: string | null) => void;
}

function formatRunDuration(durationMs: number | undefined): string {
  if (typeof durationMs !== "number") return "";
  return durationMs < 60_000 ? ` in ${Math.round(durationMs / 1000)} s` : ` in ${Math.round(durationMs / 60_000)} min`;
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

export function MaintenanceTriggerSection({
  getAccessToken,
  setError,
  setSuccessMessage,
}: MaintenanceTriggerSectionProps) {
  const [triggeringMaintenance, setTriggeringMaintenance] = useState(false);
  const [maintenanceDate, setMaintenanceDate] = useState<string>("");
  // Latest selectable day (yesterday), fixed at mount — render must stay pure
  // (react-hooks/purity) and the cap doesn't need a live midnight rollover.
  const [maxMaintenanceDate] = useState(() => new Date(Date.now() - 86400000).toISOString().split('T')[0]);
  const [refreshingVersions, setRefreshingVersions] = useState(false);
  const [checkingEntra, setCheckingEntra] = useState(false);
  const { status: runStatus, refresh: refreshRunStatus } = useOpsRunStatus(getAccessToken, setError, LIFECYCLE, POLL_WHILE_ACTIVE_MS);
  const runActive = runStatus.kind === "active";

  const handleRefreshLatestVersions = async () => {
    try {
      setRefreshingVersions(true);
      setError(null);
      setSuccessMessage(null);

      const data = await fetchJson<GetLatestVersionsResponse>(api.config.latestVersions({ refresh: true }), getAccessToken, {
        method: "GET",
      });
      invalidateCachedAuthFetch(CONFIG_PATH_PREFIX);
      const agentVer = data.latestAgentVersion ?? "unknown";
      const bootstrapVer = data.latestBootstrapScriptVersion ?? "unknown";
      const fetchedAt = data.fetchedAtUtc ? new Date(data.fetchedAtUtc).toISOString().replace("T", " ").substring(0, 19) + " UTC" : "now";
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

  const handleTriggerMaintenance = async () => {
    try {
      setTriggeringMaintenance(true);
      setError(null);
      setSuccessMessage(null);

      // 202 = queued (the run reports through Maintenance* ops events); 409 = a run is
      // already active, which is not an error for the operator.
      const queued = await fetchOk(api.maintenance.trigger(maintenanceDate || undefined), getAccessToken, { method: "POST" })
        .then(() => true)
        .catch((err: unknown) => {
          if (err instanceof ApiError && err.status === 409) return false;
          throw err;
        });

      const dateInfo = maintenanceDate ? ` for ${maintenanceDate}` : '';
      setSuccessMessage(queued
        ? `Maintenance run queued${dateInfo} — its status appears below shortly.`
        : "A maintenance run is already active.");
      refreshRunStatus();

      setTimeout(() => setSuccessMessage(null), 5000);
    } catch (err) {
      console.error("Error triggering maintenance:", err);
      setError(apiErrorText(err, "Failed to trigger maintenance job"));
    } finally {
      setTriggeringMaintenance(false);
    }
  };

  return (
    <div className="bg-gradient-to-br from-purple-50 to-violet-50 dark:from-gray-800 dark:to-gray-800 border-2 border-purple-300 dark:border-purple-700 rounded-lg shadow-lg">
      <SectionCardHeader
        tone="adminPurple"
        iconPath="M13 10V3L4 14h7v7l9-11h-7z"
        title="Manual Maintenance Trigger"
        subtitle="Execute platform-wide maintenance operations"
      />
      <div className="p-6 space-y-4">
        <p className="text-sm text-purple-900 dark:text-gray-200">
          Runs all timer-triggered tasks plus additional backfill &amp; repair operations that only run on manual trigger.
        </p>
        <div className="space-y-3">
          <div>
            <p className="text-xs font-semibold text-purple-700 dark:text-purple-300 uppercase tracking-wide mb-1">Standard tasks (also run by 2h timer)</p>
            <ul className="text-sm text-purple-900 dark:text-gray-200 space-y-1 ml-4">
              <li className="flex items-start">
                <span className="text-purple-500 dark:text-purple-400 mr-2">&bull;</span>
                <span>Mark stalled sessions as timed out</span>
              </li>
              <li className="flex items-start">
                <span className="text-purple-500 dark:text-purple-400 mr-2">&bull;</span>
                <span>Aggregate metrics into historical snapshots</span>
              </li>
              <li className="flex items-start">
                <span className="text-purple-500 dark:text-purple-400 mr-2">&bull;</span>
                <span>Clean up old data based on retention policies</span>
              </li>
              <li className="flex items-start">
                <span className="text-purple-500 dark:text-purple-400 mr-2">&bull;</span>
                <span>Recompute platform-wide statistics</span>
              </li>
            </ul>
          </div>
          <div>
            <p className="text-xs font-semibold text-amber-700 dark:text-amber-300 uppercase tracking-wide mb-1">Manual-only tasks (backfill &amp; repair)</p>
            <ul className="text-sm text-purple-900 dark:text-gray-200 space-y-1 ml-4">
              <li className="flex items-start">
                <span className="text-amber-500 dark:text-amber-400 mr-2">&bull;</span>
                <span>Backfill sessions missing from SessionsIndex</span>
              </li>
              <li className="flex items-start">
                <span className="text-amber-500 dark:text-amber-400 mr-2">&bull;</span>
                <span>Clean up ghost SessionsIndex entries</span>
              </li>
            </ul>
          </div>
        </div>
        <div className="bg-purple-50 dark:bg-gray-700 border border-purple-200 dark:border-purple-600 rounded-lg p-4">
          <label className="block text-sm font-medium text-purple-800 dark:text-purple-200 mb-1">
            Target Date (optional)
          </label>
          <input
            type="date"
            value={maintenanceDate}
            onChange={(e) => setMaintenanceDate(e.target.value)}
            max={maxMaintenanceDate}
            className="w-full max-w-xs px-3 py-2 border border-purple-300 dark:border-purple-600 rounded-lg text-sm bg-white dark:bg-gray-600 text-gray-900 dark:text-gray-100 focus:ring-2 focus:ring-purple-500 focus:border-purple-500"
          />
          <p className="text-xs text-gray-500 dark:text-gray-400 mt-2">
            Leave empty to run the standard maintenance with automatic catch-up (aggregates any missed days within the last 7 days).
            Select a specific date to manually aggregate metrics for that day, e.g. to backfill data older than 7 days.
          </p>
        </div>
        <div className="bg-white dark:bg-gray-700 border border-purple-300 dark:border-purple-600 rounded-lg p-3">
          <div className="flex items-start space-x-2">
            <svg className="w-5 h-5 text-purple-600 dark:text-purple-400 mt-0.5 flex-shrink-0" fill="none" stroke="currentColor" viewBox="0 0 24 24">
              <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M12 9v2m0 4h.01m-6.938 4h13.856c1.54 0 2.502-1.667 1.732-3L13.732 4c-.77-1.333-2.694-1.333-3.464 0L3.34 16c-.77 1.333.192 3 1.732 3z" />
            </svg>
            <p className="text-sm text-gray-800 dark:text-gray-200">
              <strong>Warning:</strong> This operation runs across all tenants. The run is queued and takes a few minutes in the background;
              only one run is active at a time, the 2h timer included. Use this only for testing or when immediate cleanup is needed.
            </p>
          </div>
        </div>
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
        <div className="flex items-center justify-between gap-4 pt-2">
          <p className={`text-sm ${runStatus.kind === "failed" ? "text-red-700 dark:text-red-300" : "text-purple-900 dark:text-gray-200"}`}>
            {runStatus.kind === "active" && (
              <>
                <span className="font-medium">Maintenance run active</span> — started{" "}
                {new Date(runStatus.since).toLocaleString()} (triggered by {runStatus.triggeredBy}).
              </>
            )}
            {runStatus.kind === "failed" && (
              <>
                <span className="font-medium">Last run failed</span> ({new Date(runStatus.at).toLocaleString()}): {runStatus.message}
              </>
            )}
            {runStatus.kind === "completed" && (
              <>
                Last run completed {new Date(runStatus.at).toLocaleString()}
                {formatRunDuration(parseOpsDetails<{ durationMs?: number }>(runStatus.details).durationMs)}.
              </>
            )}
          </p>
          <button
            onClick={handleTriggerMaintenance}
            disabled={triggeringMaintenance || runActive}
            className="px-6 py-3 bg-gradient-to-r from-purple-600 to-violet-600 text-white rounded-lg hover:from-purple-700 hover:to-violet-700 disabled:opacity-50 disabled:cursor-not-allowed transition-all shadow-md hover:shadow-lg flex items-center space-x-2"
          >
            {triggeringMaintenance ? (
              <>
                <div className="animate-spin rounded-full h-5 w-5 border-b-2 border-white"></div>
                <span>Queuing...</span>
              </>
            ) : (
              <>
                <svg className="w-5 h-5" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                  <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M14.752 11.168l-3.197-2.132A1 1 0 0010 9.87v4.263a1 1 0 001.555.832l3.197-2.132a1 1 0 000-1.664z" />
                  <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M21 12a9 9 0 11-18 0 9 9 0 0118 0z" />
                </svg>
                <span>Run Now</span>
              </>
            )}
          </button>
        </div>
      </div>
    </div>
  );
}
