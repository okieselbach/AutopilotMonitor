"use client";

import { useAuth } from '@/contexts/AuthContext';
import { useNotifications } from '@/contexts/NotificationContext';
import { useSignalR } from '@/contexts/SignalRContext';
import { useTenant } from '@/contexts/TenantContext';
import { useGlobalAdminUi } from '@/hooks/useGlobalAdminUi';
import { useState, useEffect, useCallback } from 'react';
import { HubConnectionState } from '@microsoft/signalr';
import { api } from '@/lib/api';
import {
  isUrlDetail,
  visibleHealthChecks,
  visibleHealthDetails,
  resolveMcpCardState,
  resolveLiveConnectionView,
  MCP_WARMING_POLL_MS,
  MCP_PROBE_TIMEOUT_MS,
} from '@/lib/healthCheckView';
import { useLatest } from '@/hooks/useLatest';
import type { DetailedHealthCheckResponse, HealthCheck, McpHealthCheckResponse } from '@/lib/generated/wire-types.generated';
import { DocsLink } from "@/components/DocsLink";
import { DOCS_PATHS } from "@/lib/docsPaths";
import { DOCS_URL } from "@/lib/config";
import { trackEvent } from "@/lib/appInsights";
import { ApiError, fetchJson } from "@/lib/apiClient";
import { notifyApiError } from "@/contexts/NotificationContext";

function formatDetailValue(value: unknown): string {
  return Array.isArray(value) ? value.join(', ') : typeof value === 'object' ? JSON.stringify(value) : String(value);
}

/**
 * Key/value rows of a check card. URL values get their own line under the label (left-aligned,
 * breaking anywhere) instead of fighting the label for width; short values stay right-aligned
 * on the label's line. Azure resource IDs collapse to a "Set" pill with the path in the tooltip.
 */
function HealthDetails({ details }: { details: Record<string, unknown> | undefined }) {
  if (!details || Object.keys(details).length === 0) return null;
  return (
    <div className="mt-4 bg-gray-50 dark:bg-gray-700/50 rounded-lg p-3 border border-gray-200 dark:border-gray-600">
      <h4 className="text-xs font-semibold text-gray-500 uppercase mb-2">Details</h4>
      <dl className="space-y-1">
        {Object.entries(details).map(([key, value]) => {
          if (isUrlDetail(value)) {
            return (
              <div key={key} className="text-xs">
                <dt className="font-medium text-gray-600 dark:text-gray-400">{key}</dt>
                <dd className="text-gray-900 dark:text-gray-100 font-mono break-all">{value}</dd>
              </div>
            );
          }
          const isResourceId = key === 'Resource' && typeof value === 'string' && value.startsWith('/subscriptions/');
          return (
            <div key={key} className="flex justify-between text-xs items-center gap-3">
              <dt className="font-medium text-gray-600 dark:text-gray-400 shrink-0">{key}</dt>
              <dd className="text-gray-900 dark:text-gray-100 font-mono text-right break-all">
                {isResourceId ? (
                  <span
                    title={String(value)}
                    className="inline-flex items-center px-2 py-0.5 rounded-full text-[11px] font-medium bg-green-100 text-green-800 dark:bg-green-900/40 dark:text-green-400 cursor-help"
                  >
                    Set
                  </span>
                ) : formatDetailValue(value)}
              </dd>
            </div>
          );
        })}
      </dl>
    </div>
  );
}

export default function HealthCheckPage() {
  const { user, getAccessToken } = useAuth();
  // Operator-only detail — build stamps (version + commit hash, linking into the private repo),
  // the SignalR-quota and poison-queue cards, and the endpoint URLs in the check details — follows
  // the Global-Admin VIEW, so the page can be shown live (demo mode) without leaking internals.
  // The server applies the same rule by real identity; this only mirrors it for presentation.
  const operatorView = useGlobalAdminUi();
  const showBuildDetails = operatorView;
  const { addNotification } = useNotifications();
  const { connectionState, isConnected, joinedGroups, joinGroup, startFailed, retrying, transport, retry } = useSignalR();
  const { tenantId } = useTenant();
  const [healthResult, setHealthResult] = useState<DetailedHealthCheckResponse | null>(null);
  const [loading, setLoading] = useState(false);
  const [hasRun, setHasRun] = useState(false);
  const [groupJoinTest, setGroupJoinTest] = useState<'idle' | 'testing' | 'success' | 'failed'>('idle');
  // MCP-server check is fetched on its own track: the MCP Container App scales to zero and a
  // probe may need to wake it (multi-second cold start), so we never block the rest of the
  // dashboard on it. The card renders a "checking" state immediately and updates in place.
  const [mcpCheck, setMcpCheck] = useState<HealthCheck | null>(null);
  const [mcpLoading, setMcpLoading] = useState(false);
  // Counts only the automatic warming re-probes; reset solely by the Re-check button, so
  // a reset inside performMcpCheck can never make the poll loop immortal.
  const [mcpAttempts, setMcpAttempts] = useState(0);
  // Portal build stamp: /version.json is a static file from this same origin (generated at
  // build time, Cache-Control: no-store) — plain fetch, no auth. Card stays hidden when the
  // file is absent (e.g. a dev server without the prebuild step).
  const [webBuild, setWebBuild] = useState<{ commit?: string; buildUtc?: string } | null>(null);

  const performHealthCheck = useCallback(async () => {
    setLoading(true);
    try {
      let data: DetailedHealthCheckResponse;
      try {
        data = await fetchJson<DetailedHealthCheckResponse>(api.health.detailed(), getAccessToken);
      } catch (err) {
        if (!(err instanceof ApiError)) throw err;
        if (err.status === 403) {
          addNotification('error', 'Access Denied', 'You do not have permission to access health checks', 'health-check-forbidden');
        } else {
          notifyApiError(addNotification, 'Health Check Failed', err, 'health-check-failed');
        }
        return;
      }
      setHealthResult(data);
    } catch (error) {
      console.error('Health check error:', error);
      addNotification('error', 'Health Check Error', error instanceof Error ? error.message : 'Unknown error', 'health-check-error');
    } finally {
      setLoading(false);
      setHasRun(true);
    }
  }, [getAccessToken, addNotification]);

  // Separate, non-blocking probe for the MCP server. Runs concurrently with — and
  // independently of — performHealthCheck so a cold-starting MCP container never holds
  // up the other cards. The server answers "warming" for a scaled-to-zero container
  // instead of holding the request; the effect below then re-probes until it is up.
  const performMcpCheck = useCallback(async () => {
    setMcpLoading(true);
    try {
      let data: McpHealthCheckResponse;
      try {
        data = await fetchJson<McpHealthCheckResponse>(api.health.mcp(), getAccessToken, {
          signal: AbortSignal.timeout(MCP_PROBE_TIMEOUT_MS),
        });
      } catch (err) {
        if (!(err instanceof ApiError)) throw err;
        setMcpCheck({
          name: 'MCP Server',
          description: 'AI query interface availability',
          status: err.status === 403 ? 'unknown' : 'unhealthy',
          message: err.status === 403
            ? 'Not permitted to view the MCP server status'
            : `MCP status check failed (HTTP ${err.status})`,
        });
        return;
      }
      if (data?.check) setMcpCheck(data.check);
    } catch (error) {
      // Our own client-side budget expiring means the same thing the server's does: the
      // container is still starting. Keep it on the warming track so the re-poll continues.
      const clientTimedOut = error instanceof DOMException && error.name === 'TimeoutError';
      setMcpCheck({
        name: 'MCP Server',
        description: 'AI query interface availability',
        status: clientTimedOut ? 'warming' : 'warning',
        message: clientTimedOut
          // Never rendered — resolveMcpCardState writes the warming line itself — but it
          // keeps this object honest for anything that reads the raw check.
          ? 'MCP server is starting (probe timed out)'
          : error instanceof Error ? error.message : 'MCP status check could not complete',
      });
    } finally {
      setMcpLoading(false);
    }
  }, [getAccessToken]);

  const mcpCardState = resolveMcpCardState({ check: mcpCheck, loading: mcpLoading, attempts: mcpAttempts });
  const { display: mcpDisplay, ratedStatus: mcpRated, shouldPoll: mcpShouldPoll } = mcpCardState;

  // Re-probe while the MCP container is warming, so the card turns green on its own.
  // useLatest keeps the interval from being torn down and rebuilt whenever the callback
  // identity changes — that would reset the cadence and desync the attempt counter.
  const mcpProbeRef = useLatest(performMcpCheck);
  const mcpLoadingRef = useLatest(mcpLoading);
  useEffect(() => {
    if (!mcpShouldPoll) return;
    const id = window.setInterval(() => {
      if (mcpLoadingRef.current) return; // never stack probes
      setMcpAttempts(a => a + 1);
      void mcpProbeRef.current();
    }, MCP_WARMING_POLL_MS);
    return () => window.clearInterval(id);
  }, [mcpShouldPoll, mcpProbeRef, mcpLoadingRef]);

  useEffect(() => {
    if (!showBuildDetails) return;
    let cancelled = false;
    fetch("/version.json", { cache: "no-store" })
      .then((r) => (r.ok ? r.json() : null))
      .then((d) => { if (!cancelled && d?.commit) setWebBuild(d); })
      .catch(() => { /* card simply stays hidden */ });
    return () => { cancelled = true; };
  }, [showBuildDetails]);

  // Auto-run health checks on page load. The two probes are fired independently so the
  // fast backend checks render immediately while the MCP probe (possible cold start) catches up.
  useEffect(() => {
    if (user && !hasRun) {
      const run = async () => {
        await Promise.all([performHealthCheck(), performMcpCheck()]);
      };
      void run();
    }
  }, [user, hasRun, performHealthCheck, performMcpCheck]);

  const testGroupJoin = useCallback(async () => {
    if (!tenantId || !isConnected) return;
    setGroupJoinTest('testing');
    try {
      await joinGroup(`tenant-${tenantId}`);
      // joinGroup updates joinedGroups state on success/failure
      // Small delay to let state propagate
      setTimeout(() => setGroupJoinTest('success'), 300);
    } catch {
      setGroupJoinTest('failed');
    }
  }, [tenantId, isConnected, joinGroup]);

  const getConnectionStateLabel = (state: HubConnectionState) => {
    switch (state) {
      case HubConnectionState.Connected: return 'Connected';
      case HubConnectionState.Connecting: return 'Connecting';
      case HubConnectionState.Reconnecting: return 'Reconnecting';
      case HubConnectionState.Disconnecting: return 'Disconnecting';
      case HubConnectionState.Disconnected: return 'Disconnected';
      default: return 'Unknown';
    }
  };

  const getConnectionStatus = (): 'healthy' | 'unhealthy' | 'warning' => {
    if (connectionState === HubConnectionState.Connected) return 'healthy';
    if (connectionState === HubConnectionState.Reconnecting || connectionState === HubConnectionState.Connecting) return 'warning';
    return 'unhealthy';
  };

  const getStatusColor = (status: string) => {
    switch (status) {
      case 'healthy': return { bg: 'bg-green-50 dark:bg-green-900/20', border: 'border-green-200 dark:border-green-800', text: 'text-green-700 dark:text-green-400', accent: 'border-green-500', badge: 'bg-green-100 text-green-800 dark:bg-green-900/40 dark:text-green-400' };
      case 'unhealthy': return { bg: 'bg-red-50 dark:bg-red-900/20', border: 'border-red-200 dark:border-red-800', text: 'text-red-700 dark:text-red-400', accent: 'border-red-500', badge: 'bg-red-100 text-red-800 dark:bg-red-900/40 dark:text-red-400' };
      case 'warning': return { bg: 'bg-yellow-50 dark:bg-yellow-900/20', border: 'border-yellow-200 dark:border-yellow-800', text: 'text-yellow-700 dark:text-yellow-400', accent: 'border-yellow-500', badge: 'bg-yellow-100 text-yellow-800 dark:bg-yellow-900/40 dark:text-yellow-400' };
      // "warming" shares the blue in-progress look: a scale-from-zero cold start is
      // expected behaviour, and yellow would read as a fault.
      case 'checking':
      case 'warming': return { bg: 'bg-blue-50 dark:bg-blue-900/20', border: 'border-blue-200 dark:border-blue-800', text: 'text-blue-700 dark:text-blue-400', accent: 'border-blue-500', badge: 'bg-blue-100 text-blue-800 dark:bg-blue-900/40 dark:text-blue-400' };
      default: return { bg: 'bg-gray-50 dark:bg-gray-800', border: 'border-gray-200 dark:border-gray-700', text: 'text-gray-700 dark:text-gray-300', accent: 'border-gray-500', badge: 'bg-gray-100 text-gray-800 dark:bg-gray-700 dark:text-gray-300' };
    }
  };

  const connStatus = getConnectionStatus();
  // mcpRated comes from resolveMcpCardState: null while probing, warming or not viewable,
  // so a cold start never flips the overall banner. See lib/healthCheckView.ts.
  const totalChecks = healthResult ? healthResult.checks.length + 1 + (mcpRated ? 1 : 0) : 0;
  const healthyChecks = healthResult
    ? healthResult.checks.filter(c => c.status === 'healthy').length
      + (connStatus === 'healthy' ? 1 : 0)
      + (mcpRated === 'healthy' ? 1 : 0)
    : 0;
  const combinedOverallStatus = healthResult
    ? (connStatus === 'unhealthy' || healthResult.overallStatus === 'unhealthy' || mcpRated === 'unhealthy')
      ? 'unhealthy'
      : (connStatus === 'warning' || healthResult.overallStatus === 'warning' || mcpRated === 'warning')
        ? 'warning'
        : 'healthy'
    : null;
  const overallColors = combinedOverallStatus ? getStatusColor(combinedOverallStatus) : null;

  return (
    <div className="min-h-screen bg-gray-50 dark:bg-gray-900">
      {/* Header */}
      <header className="bg-white shadow dark:bg-gray-800 dark:shadow-gray-700">
        <div className="py-6 px-4 sm:px-6 lg:px-8 flex flex-wrap items-center justify-between gap-y-3">
          <h1 className="text-2xl font-normal text-gray-900 dark:text-white">System Health</h1>
          <div className="flex flex-wrap items-center gap-2">
            <button
              onClick={() => { setMcpAttempts(0); performHealthCheck(); performMcpCheck(); }}
              disabled={loading}
              className="px-4 py-2 bg-green-600 text-white rounded-lg hover:bg-green-700 disabled:opacity-50 disabled:cursor-not-allowed transition-colors text-sm font-medium flex items-center gap-2"
            >
              {loading ? (
                <>
                  <svg className="animate-spin h-4 w-4 text-white" xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24">
                    <circle className="opacity-25" cx="12" cy="12" r="10" stroke="currentColor" strokeWidth="4"></circle>
                    <path className="opacity-75" fill="currentColor" d="M4 12a8 8 0 018-8V0C5.373 0 0 5.373 0 12h4zm2 5.291A7.962 7.962 0 014 12H0c0 3.042 1.135 5.824 3 7.938l3-2.647z"></path>
                  </svg>
                  Checking...
                </>
              ) : (
                <>
                  <svg className="w-4 h-4" fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={2}>
                    <path strokeLinecap="round" strokeLinejoin="round" d="M4 4v5h.582m15.356 2A8.001 8.001 0 004.582 9m0 0H9m11 11v-5h-.581m0 0a8.003 8.003 0 01-15.357-2m15.357 2H15" />
                  </svg>
                  Re-check
                </>
              )}
            </button>
            <DocsLink path={DOCS_PATHS.systemHealth} label="Docs" />
          </div>
        </div>
      </header>

      <div className="max-w-7xl mx-auto py-6 px-4 sm:px-6 lg:px-8">
        {/* Overall Status Bar */}
        {healthResult && overallColors && (
          <div className={`rounded-lg border mb-6 p-4 flex items-center justify-between ${overallColors.bg} ${overallColors.border}`}>
            <div className="flex items-center space-x-3">
              <div className={`w-3 h-3 rounded-full ${combinedOverallStatus === 'healthy' ? 'bg-green-500' : combinedOverallStatus === 'unhealthy' ? 'bg-red-500' : 'bg-yellow-500'}`}></div>
              <span className={`text-sm font-medium ${overallColors.text}`}>
                {combinedOverallStatus === 'healthy' ? 'All systems operational' : combinedOverallStatus === 'unhealthy' ? 'System issues detected' : 'Warnings detected'}
              </span>
              <span className={`inline-flex items-center px-2.5 py-0.5 rounded-full text-xs font-medium ${overallColors.badge}`}>
                {healthyChecks}/{totalChecks} healthy
              </span>
            </div>
            <span className="text-xs text-gray-500 dark:text-gray-400">
              Last checked: {new Date(healthResult.timestamp).toLocaleString()}
            </span>
          </div>
        )}

        {/* Loading State */}
        {loading && !healthResult && (
          <div className="p-8 flex flex-col items-center justify-center">
            <svg className="animate-spin h-8 w-8 text-blue-500 mb-3" xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24">
              <circle className="opacity-25" cx="12" cy="12" r="10" stroke="currentColor" strokeWidth="4"></circle>
              <path className="opacity-75" fill="currentColor" d="M4 12a8 8 0 018-8V0C5.373 0 0 5.373 0 12h4zm2 5.291A7.962 7.962 0 014 12H0c0 3.042 1.135 5.824 3 7.938l3-2.647z"></path>
            </svg>
            <p className="text-sm text-gray-500 dark:text-gray-400">Running health checks...</p>
          </div>
        )}

        {/* Backend Build (Global Admin only) */}
        {showBuildDetails && healthResult?.version && (
          <div className="mb-6">
            <h2 className="text-sm font-semibold text-gray-500 dark:text-gray-400 uppercase tracking-wider mb-3">Backend Build</h2>
            <div className="bg-white dark:bg-gray-800 rounded-lg shadow border-l-4 border-indigo-500">
              <div className="p-4 grid grid-cols-1 sm:grid-cols-3 gap-4 text-sm">
                <div>
                  <dt className="text-xs font-semibold text-gray-500 dark:text-gray-400 uppercase">Version</dt>
                  <dd className="mt-1 font-mono text-gray-900 dark:text-gray-100">{healthResult.version}</dd>
                </div>
                <div>
                  <dt className="text-xs font-semibold text-gray-500 dark:text-gray-400 uppercase">Commit</dt>
                  <dd className="mt-1 font-mono text-gray-900 dark:text-gray-100">
                    {healthResult.commitHash ? (
                      <a
                        href={`https://github.com/okieselbach/AutopilotMonitor/commit/${healthResult.commitHash}`}
                        target="_blank"
                        rel="noopener noreferrer"
                        className="text-indigo-600 dark:text-indigo-400 hover:underline"
                      >
                        {healthResult.commitHash}
                      </a>
                    ) : (
                      <span className="text-gray-400">unknown</span>
                    )}
                  </dd>
                </div>
                <div>
                  <dt className="text-xs font-semibold text-gray-500 dark:text-gray-400 uppercase">Built</dt>
                  <dd className="mt-1 text-gray-900 dark:text-gray-100">
                    {healthResult.buildUtc ? new Date(healthResult.buildUtc).toLocaleString() : '—'}
                  </dd>
                </div>
              </div>
            </div>
          </div>
        )}

        {/* Portal Build (Global Admin only) */}
        {showBuildDetails && webBuild && (
          <div className="mb-6">
            <h2 className="text-sm font-semibold text-gray-500 dark:text-gray-400 uppercase tracking-wider mb-3">Portal Build</h2>
            <div className="bg-white dark:bg-gray-800 rounded-lg shadow border-l-4 border-indigo-500">
              <div className="p-4 grid grid-cols-1 sm:grid-cols-3 gap-4 text-sm">
                <div>
                  <dt className="text-xs font-semibold text-gray-500 dark:text-gray-400 uppercase">Component</dt>
                  <dd className="mt-1 font-mono text-gray-900 dark:text-gray-100">web</dd>
                </div>
                <div>
                  <dt className="text-xs font-semibold text-gray-500 dark:text-gray-400 uppercase">Commit</dt>
                  <dd className="mt-1 font-mono text-gray-900 dark:text-gray-100">
                    {webBuild.commit && webBuild.commit !== "unknown" ? (
                      <a
                        href={`https://github.com/okieselbach/AutopilotMonitor/commit/${webBuild.commit}`}
                        target="_blank"
                        rel="noopener noreferrer"
                        className="text-indigo-600 dark:text-indigo-400 hover:underline"
                      >
                        {webBuild.commit}
                      </a>
                    ) : (
                      <span className="text-gray-400">unknown</span>
                    )}
                  </dd>
                </div>
                <div>
                  <dt className="text-xs font-semibold text-gray-500 dark:text-gray-400 uppercase">Built</dt>
                  <dd className="mt-1 text-gray-900 dark:text-gray-100">
                    {webBuild.buildUtc ? new Date(webBuild.buildUtc).toLocaleString() : '—'}
                  </dd>
                </div>
              </div>
            </div>
          </div>
        )}

        {/* Real-Time Connection Status */}
        <div className="mb-6">
          <h2 className="text-sm font-semibold text-gray-500 dark:text-gray-400 uppercase tracking-wider mb-3">Real-Time Connection</h2>
          {(() => {
            const tenantGroup = `tenant-${tenantId}`;
            const hasTenantGroup = joinedGroups.includes(tenantGroup);
            const colors = getStatusColor(connStatus);
            const liveView = resolveLiveConnectionView(startFailed, transport);
            return (
              <div className={`bg-white dark:bg-gray-800 rounded-lg shadow border-l-4 ${colors.accent}`}>
                <div className="p-6">
                  <div className="flex items-start justify-between mb-3">
                    <div className="flex items-center space-x-3">
                      <div className={`w-8 h-8 rounded-full ${colors.bg} flex items-center justify-center`}>
                        {connStatus === 'healthy' ? (
                          <svg className="w-5 h-5 text-green-600" fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={2}>
                            <path strokeLinecap="round" strokeLinejoin="round" d="M5 13l4 4L19 7" />
                          </svg>
                        ) : connStatus === 'unhealthy' ? (
                          <svg className="w-5 h-5 text-red-600" fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={2}>
                            <path strokeLinecap="round" strokeLinejoin="round" d="M6 18L18 6M6 6l12 12" />
                          </svg>
                        ) : (
                          <svg className="w-5 h-5 text-yellow-600 animate-spin" fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={2}>
                            <path strokeLinecap="round" strokeLinejoin="round" d="M4 4v5h.582m15.356 2A8.001 8.001 0 004.582 9m0 0H9m11 11v-5h-.581m0 0a8.003 8.003 0 01-15.357-2m15.357 2H15" />
                          </svg>
                        )}
                      </div>
                      <div>
                        <h3 className="text-lg font-semibold text-gray-900 dark:text-white">Live Updates</h3>
                        <p className="text-xs text-gray-500 dark:text-gray-400">Real-time event hub</p>
                      </div>
                    </div>
                    <span className={`inline-flex items-center px-2.5 py-0.5 rounded-full text-xs font-medium ${colors.badge}`}>
                      {getConnectionStateLabel(connectionState)}
                    </span>
                  </div>
                  <p className={`text-sm ${colors.text}`}>
                    {connStatus === 'healthy'
                      ? 'Connected to real-time event hub'
                      : connStatus === 'warning'
                      ? 'Attempting to establish connection...'
                      : 'Not connected — real-time updates unavailable'}
                  </p>
                  <div className="mt-4 bg-gray-50 dark:bg-gray-700/50 rounded-lg p-3 border border-gray-200 dark:border-gray-600">
                    <h4 className="text-xs font-semibold text-gray-500 uppercase mb-2">Details</h4>
                    <dl className="space-y-1">
                      <div className="flex justify-between text-xs">
                        <dt className="font-medium text-gray-600 dark:text-gray-400">State</dt>
                        <dd className="text-gray-900 dark:text-gray-100 font-mono">{getConnectionStateLabel(connectionState)}</dd>
                      </div>
                      <div className="flex justify-between text-xs">
                        <dt className="font-medium text-gray-600 dark:text-gray-400">Transport</dt>
                        <dd className="text-gray-900 dark:text-gray-100 font-mono">{liveView.transportLabel}</dd>
                      </div>
                      <div className="flex justify-between text-xs">
                        <dt className="font-medium text-gray-600 dark:text-gray-400">Tenant Group</dt>
                        <dd className={`font-mono ${hasTenantGroup ? 'text-green-700 dark:text-green-400' : 'text-gray-400'}`}>
                          {hasTenantGroup ? 'Joined' : 'Not joined'}
                        </dd>
                      </div>
                    </dl>
                    {liveView.hint && (
                      <p className="mt-3 text-xs text-gray-600 dark:text-gray-400">
                        {liveView.hint}{" "}
                        <a
                          href={`${DOCS_URL}${DOCS_PATHS.liveUpdates}`}
                          target="_blank"
                          rel="noopener noreferrer"
                          className="font-medium text-green-700 hover:underline dark:text-green-400"
                          onClick={() => trackEvent('live_updates_notice_clicked', { action: 'docs', source: 'health' })}
                        >
                          How to fix it
                        </a>
                      </p>
                    )}
                    {liveView.canRetry && (
                      <button
                        type="button"
                        onClick={() => {
                          trackEvent('live_updates_notice_clicked', { action: 'retry', source: 'health' });
                          retry();
                        }}
                        disabled={retrying}
                        className="mt-3 px-3 py-1.5 bg-green-600 text-white rounded text-xs font-medium hover:bg-green-700 disabled:opacity-50 transition-colors"
                      >
                        {retrying ? 'Trying again…' : 'Try again'}
                      </button>
                    )}
                    {isConnected && !hasTenantGroup && (
                      <button
                        onClick={testGroupJoin}
                        disabled={groupJoinTest === 'testing'}
                        className="mt-3 px-3 py-1.5 bg-green-600 text-white rounded text-xs font-medium hover:bg-green-700 disabled:opacity-50 transition-colors"
                      >
                        {groupJoinTest === 'testing' ? 'Testing...' : groupJoinTest === 'failed' ? 'Retry Join Test' : 'Test Group Join'}
                      </button>
                    )}
                    {groupJoinTest === 'failed' && (
                      <p className="mt-2 text-xs text-red-600">
                        Group join failed — check your connection and try again
                      </p>
                    )}
                  </div>
                </div>
              </div>
            );
          })()}
        </div>

        {/* Individual Check Cards. The section is NOT gated on healthResult: the MCP card
            runs on its own track (and re-polls itself through a cold start), so a failing
            detailed check must not hide it — that would leave the poll running invisibly. */}
        <div>
          <h2 className="text-sm font-semibold text-gray-500 dark:text-gray-400 uppercase tracking-wider mb-3">Backend Services</h2>
          <div className="grid gap-5 sm:grid-cols-2">
            {(healthResult ? visibleHealthChecks(healthResult.checks, operatorView) : []).map((check, index) => {
              const colors = getStatusColor(check.status);
              return (
                <div key={index} className={`bg-white dark:bg-gray-800 rounded-lg shadow border-l-4 ${colors.accent}`}>
                  <div className="p-6">
                    <div className="flex items-start justify-between mb-3">
                      <div className="flex items-center space-x-3">
                        <div className={`w-8 h-8 rounded-full ${colors.bg} flex items-center justify-center`}>
                          {check.status === 'healthy' ? (
                            <svg className="w-5 h-5 text-green-600" fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={2}>
                              <path strokeLinecap="round" strokeLinejoin="round" d="M5 13l4 4L19 7" />
                            </svg>
                          ) : check.status === 'unhealthy' ? (
                            <svg className="w-5 h-5 text-red-600" fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={2}>
                              <path strokeLinecap="round" strokeLinejoin="round" d="M6 18L18 6M6 6l12 12" />
                            </svg>
                          ) : (
                            <svg className="w-5 h-5 text-yellow-600" fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={2}>
                              <path strokeLinecap="round" strokeLinejoin="round" d="M12 9v2m0 4h.01M21 12a9 9 0 11-18 0 9 9 0 0118 0z" />
                            </svg>
                          )}
                        </div>
                        <div>
                          <h3 className="text-lg font-semibold text-gray-900 dark:text-white">{check.name}</h3>
                          <p className="text-xs text-gray-500 dark:text-gray-400">{check.description}</p>
                        </div>
                      </div>
                      <span className={`inline-flex items-center px-2.5 py-0.5 rounded-full text-xs font-medium ${colors.badge}`}>
                        {check.status}
                      </span>
                    </div>

                    <p className={`text-sm ${colors.text}`}>
                      {check.message}
                    </p>

                    <HealthDetails details={check.details} />
                  </div>
                </div>
              );
            })}

            {/* MCP Server — fetched on its own track; a scaled-to-zero container reports
                "warming" and the card re-probes itself until it is up, without blocking
                any of the cards above. State machine: lib/healthCheckView.ts. */}
            {(() => {
              const display = mcpDisplay;
              const colors = getStatusColor(display.status);
              return (
                <div className={`bg-white dark:bg-gray-800 rounded-lg shadow border-l-4 ${colors.accent}`}>
                  <div className="p-6">
                    <div className="flex items-start justify-between mb-3">
                      <div className="flex items-center space-x-3">
                        <div className={`w-8 h-8 rounded-full ${colors.bg} flex items-center justify-center`}>
                          {display.status === 'checking' || display.status === 'warming' ? (
                            <svg className="w-5 h-5 text-blue-600 animate-spin" fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={2}>
                              <path strokeLinecap="round" strokeLinejoin="round" d="M4 4v5h.582m15.356 2A8.001 8.001 0 004.582 9m0 0H9m11 11v-5h-.581m0 0a8.003 8.003 0 01-15.357-2m15.357 2H15" />
                            </svg>
                          ) : display.status === 'healthy' ? (
                            <svg className="w-5 h-5 text-green-600" fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={2}>
                              <path strokeLinecap="round" strokeLinejoin="round" d="M5 13l4 4L19 7" />
                            </svg>
                          ) : display.status === 'unhealthy' ? (
                            <svg className="w-5 h-5 text-red-600" fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={2}>
                              <path strokeLinecap="round" strokeLinejoin="round" d="M6 18L18 6M6 6l12 12" />
                            </svg>
                          ) : (
                            <svg className="w-5 h-5 text-yellow-600" fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={2}>
                              <path strokeLinecap="round" strokeLinejoin="round" d="M12 9v2m0 4h.01M21 12a9 9 0 11-18 0 9 9 0 0118 0z" />
                            </svg>
                          )}
                        </div>
                        <div>
                          <h3 className="text-lg font-semibold text-gray-900 dark:text-white">{display.name}</h3>
                          <p className="text-xs text-gray-500 dark:text-gray-400">{display.description}</p>
                        </div>
                      </div>
                      <span className={`inline-flex items-center px-2.5 py-0.5 rounded-full text-xs font-medium ${colors.badge}`}>
                        {display.status === 'checking' ? 'checking…' : display.status === 'warming' ? 'warming…' : display.status}
                      </span>
                    </div>

                    <p className={`text-sm ${colors.text}`}>
                      {display.message}
                    </p>

                    <HealthDetails details={visibleHealthDetails(display.details, operatorView)} />

                  </div>
                </div>
              );
            })()}
          </div>
        </div>
      </div>
    </div>
  );
}

