"use client";

import { Suspense, useEffect, useState, useRef, useMemo } from "react";
import Link from "next/link";
import { useSearchParams } from "next/navigation";
import type { Route } from "next";
import { dashboardUrl } from "@/lib/routes";
import { buildSessionSearchQuery } from "../dashboard/lib/sessionSearchQuery";
import type { FleetGroupTagHealth, FleetModelHealth, TimeAttributionMetricsResponse } from "@/lib/generated/wire-types.generated";
import { ProtectedRoute } from "../../components/ProtectedRoute";
import { useSignalR } from "../../contexts/SignalRContext";
import { useTenant } from "../../contexts/TenantContext";
import { useAuth } from "../../contexts/AuthContext";
import { useNotifications } from "../../contexts/NotificationContext";
import { scopedApi } from "@/lib/scopedApi";
import { fetchJson } from "@/lib/apiClient";
import { FleetStatRow, FleetStatRowSkeleton } from "./components/FleetStatCard";
import TimeAttributionSection from "./components/TimeAttributionSection";
import HowYouCompareSection from "./components/HowYouCompareSection";
import { usePeerBenchmark, usePeerBenchmarkVisible } from "@/hooks/usePeerBenchmark";
import { HOW_YOU_COMPARE_ANCHOR } from "@/lib/peerBenchmark";
import DeviceJourneySection, { DeviceJourneyResponseDto } from "./components/DeviceJourneySection";
import TruncatedLabel from "../../components/TruncatedLabel";
import { InstallSourcePill } from "../../components/InstallSourcePill";
import { useFleetHealth } from "./hooks/useFleetHealth";
import { useGroupTagExclusion } from "./hooks/useGroupTagExclusion";
import { describeGroupTagExclusion, isGroupTagExclusionActive } from "./lib/groupTagExclusion";
import { COLLAPSED_GROUP_TAG_ROWS, collapsedGroupTagRows } from "./lib/groupTagRows";
import NotFilteredByGroupTag from "./components/NotFilteredByGroupTag";
import { useAggregatedAdminScope } from "@/hooks";
import { GlobalAdminBanner, globalAdminSubtitle } from "@/components/GlobalAdminBanner";
import { TenantScopeSelector } from "@/components/TenantScopeSelector";
import { SegmentedControl } from "@/components/SegmentedControl";
import { WINDOW_PRESET_OPTIONS } from "@/lib/timeWindow";
import { useWindowDays } from "@/hooks/useWindowDays";
import { timelineBars } from "./timelineBars";
import { TableSkeleton } from "@/components/skeletons/TableSkeleton";
import { formatDuration } from "@/lib/formatting";
import { DocsLink } from "@/components/DocsLink";
import { DOCS_PATHS } from "@/lib/docsPaths";
import { notifyApiError } from "@/contexts/NotificationContext";

interface AppMetric {
  appName: string;
  /** Install channel: "ime" (Intune) or "realmjoin". */
  source: string;
  totalInstalls: number;
  succeeded: number;
  failed: number;
  failureRate: number;
  avgDurationSeconds: number;
  maxDurationSeconds: number;
  avgDownloadBytes: number;
  topFailureCodes: { code: string; count: number }[];
}

interface AppMetricsResponse {
  success: boolean;
  totalApps: number;
  totalInstalls: number;
  slowestApps: AppMetric[];
  topFailingApps: AppMetric[];
}

export default function FleetHealthPage() {
  // useSearchParams (the ?days= window) requires a Suspense boundary under the static export.
  return (
    <Suspense fallback={<div className="min-h-screen bg-gray-50" />}>
      <FleetHealthContent />
    </Suspense>
  );
}

function FleetHealthContent() {
  const [appMetrics, setAppMetrics] = useState<AppMetricsResponse | null>(null);
  const [timeAttribution, setTimeAttribution] = useState<TimeAttributionMetricsResponse | null>(null);
  const [deviceJourneys, setDeviceJourneys] = useState<DeviceJourneyResponseDto | null>(null);
  const [groupTagsExpanded, setGroupTagsExpanded] = useState(false);

  const hasJoinedGroup = useRef(false);

  const { on, off, isConnected, joinGroup, leaveGroup } = useSignalR();
  const { tenantId } = useTenant();
  const { getAccessToken } = useAuth();
  const { addNotification } = useNotifications();
  
  // Global admin tenant scope (aggregated-capable): tenant list, selection ("" = all tenants),
  // scope flags, and effectiveTenantId (empty in aggregated mode → skips the SignalR group).
  // ?tenantId= (the session page's comparison link) points a Global Admin at that tenant on first load.
  const searchParams = useSearchParams();
  const scope = useAggregatedAdminScope({ urlTenantId: searchParams.get("tenantId") ?? "" });
  const { isGlobalAdmin, routeGlobal, selectedTenantId, effectiveTenantId, scopeInitialized, scopeKey } = scope;

  // The window lives in the URL (?days=): page default 7, capped to the viewed tenant's edition.
  const { days, ready: windowReady, setDays } = useWindowDays({ defaultDays: 7, tenantId: effectiveTenantId });

  // Group-tag view filter, also in the URL: its sessions leave every server-computed figure
  // except the group tag breakdown, which keeps them so they can be shown again.
  const { exclusion: groupTagExclusion, toggleTag, toggleUntagged, clear: clearGroupTagExclusion } = useGroupTagExclusion();
  const groupTagFilterActive = isGroupTagExclusionActive(groupTagExclusion);

  // Server-aggregated fleet data (stats, timeline, model + failure breakdowns).
  // Replaces the old client path that drained up to 200k raw sessions into the
  // browser and aggregated on the main thread.
  const { data, error } = useFleetHealth({
    routeGlobal,
    selectedTenantId,
    tenantId,
    scopeInitialized: scopeInitialized && windowReady,
    scopeKey,
    days,
    groupTagExclusion,
    getAccessToken,
    signalR: { on, off, isConnected },
  });

  const fetchAppMetrics = async (windowDays: number) => {
    try {
      const endpoint = scopedApi.appMetrics(scope, windowDays);
      setAppMetrics(await fetchJson<AppMetricsResponse>(endpoint, getAccessToken));
    } catch (error) {
      console.error("Failed to fetch app metrics:", error);
      notifyApiError(addNotification, 'Backend Error', error, 'fleet-health-metrics-error', 'Unable to load app metrics.');
    }
  };

  // App install metrics are already backend-aggregated; fetch alongside fleet data.
  useEffect(() => {
    if (!scopeInitialized || !windowReady) return;
    const run = async () => {
      await fetchAppMetrics(days);
    };
    void run();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [scopeInitialized, windowReady, days, scopeKey]);

  // F1 time attribution: sweep-maintained rolling 30d rollup — independent of the page's
  // window (per-day medians cannot be merged into arbitrary ranges honestly),
  // so it only refetches on scope changes. Fail-soft: the section hides without data.
  useEffect(() => {
    if (!scopeInitialized) return;
    let cancelled = false;
    (async () => {
      try {
        const json = await fetchJson<TimeAttributionMetricsResponse>(scopedApi.timeAttribution(scope), getAccessToken);
        if (!cancelled) setTimeAttribution(json);
      } catch {
        // fail-soft: section stays hidden
      }
    })();
    return () => { cancelled = true; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [scopeInitialized, scopeKey]);

  // Peer benchmark: one tenant at a time, asked only after that tenant's feature flags say the
  // caller sees it (a refused read stays invisible). Its windows are fixed per group, so the page's
  // time range does not refetch it.
  const peerVisible = usePeerBenchmarkVisible(
    scopeInitialized && !scope.isAggregatedGlobalView && effectiveTenantId ? effectiveTenantId : null,
  );
  const peer = usePeerBenchmark(peerVisible ? scopedApi.peerBenchmark(scope) : null);

  // F2 first-time-right: daily FTR counts are additive, so this DOES follow the page's
  // window (window rate = ratio of summed daily rows). Fail-soft like the sections above.
  useEffect(() => {
    if (!scopeInitialized || !windowReady) return;
    let cancelled = false;
    (async () => {
      try {
        const json = await fetchJson<DeviceJourneyResponseDto>(scopedApi.deviceJourneys(scope, days), getAccessToken);
        if (!cancelled) setDeviceJourneys(json);
      } catch {
        // fail-soft: section stays hidden
      }
    })();
    return () => { cancelled = true; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [scopeInitialized, windowReady, scopeKey, days]);

  // Join this tenant's SignalR group so its session events reach the client; the
  // useFleetHealth hook listens for newSession/newevents to trigger a debounced
  // refetch. No group in GA-aggregated mode (effectiveTenantId empty).
  useEffect(() => {
    if (!isConnected) return;
    if (!effectiveTenantId) return;
    if (hasJoinedGroup.current) return;
    const group = `tenant-${effectiveTenantId}`;
    joinGroup(group);
    hasJoinedGroup.current = true;
    return () => {
      if (hasJoinedGroup.current) {
        leaveGroup(group);
        hasJoinedGroup.current = false;
      }
    };
  }, [isConnected, effectiveTenantId, joinGroup, leaveGroup]);

  // Server payload, with presentation-friendly defaults so the JSX renders
  // without null guards once loading clears.
  const s = data?.stats;
  const stats = {
    total: s?.total ?? 0,
    succeeded: s?.succeeded ?? 0,
    failed: s?.failed ?? 0,
    inProgress: s?.inProgress ?? 0,
    incomplete: s?.incomplete ?? 0,
    successRate: s?.successRate ?? 0,
    medianDuration: s?.medianDurationMinutes ?? 0,
    p90Duration: s?.p90DurationMinutes ?? 0,
  };
  // Success rate is an outcome quota over finished enrollments (succeeded + failed);
  // with none finished there is no rate to show — the card renders "—" instead of 0%.
  const finishedCount = stats.succeeded + stats.failed;
  const p90Text = stats.p90Duration > 0 ? `P90 ${formatDuration(stats.p90Duration * 60)}` : null;
  const modelHealth = data?.modelHealth ?? [];
  const groupTagHealth = data?.groupTagHealth ?? [];
  const collapsedGroupTags = collapsedGroupTagRows(groupTagHealth);
  const groupTagsCollapsible = collapsedGroupTags.length < groupTagHealth.length;
  const visibleGroupTags = groupTagsExpanded ? groupTagHealth : collapsedGroupTags;
  const slowestModels = data?.slowestModels ?? [];

  // Deep-link a group tag bucket into the dashboard like the model rows below; the
  // "No group tag" bucket has nothing to search for.
  const dashboardGroupTagHref = (g: FleetGroupTagHealth): Route | null => {
    const search = buildSessionSearchQuery({ grouptag: g.groupTag });
    if (!search) return null;
    return dashboardUrl({
      status: g.failed > 0 ? "Failed" : undefined,
      search,
      tenant: isGlobalAdmin && selectedTenantId ? selectedTenantId : undefined,
    });
  };

  // Deep-link a model bucket into the dashboard, pre-filtered to Failed sessions of that
  // model — but only while the bucket has any: a 100 % row would otherwise land on a
  // list that is empty by definition, so it links to all sessions of the model instead.
  // Manufacturer and model are two session fields, so the search carries them as two
  // qualified terms (`manufacturer=… model=…`) rather than one phrase that could never
  // match across the field boundary. Null for the "Unknown" bucket (both blank): there
  // is nothing to search for. Carry the selected tenant so a global admin scoped to one
  // tenant lands on that tenant's list rather than their default scope.
  const dashboardModelHref = (m: FleetModelHealth): Route | null => {
    const search = buildSessionSearchQuery({ manufacturer: m.manufacturer, model: m.model });
    if (!search) return null;
    return dashboardUrl({
      status: m.failed > 0 ? "Failed" : undefined,
      search,
      tenant: isGlobalAdmin && selectedTenantId ? selectedTenantId : undefined,
    });
  };
  const topFailingModels = data?.topFailingModels ?? [];
  // Memoized (unlike the sibling defaults above) because it feeds the maxFailureCount
  // useMemo below — a fresh [] each render would invalidate that memo every time.
  const failureReasons = useMemo(() => data?.failureReasons ?? [], [data]);

  // Timeline bars with presentation labels: one per day up to 90 days, one per week beyond.
  const dailyData = useMemo(() => timelineBars(data?.dailyData ?? [], days), [data, days]);

  const maxDaily = useMemo(
    () => Math.max(1, ...dailyData.map((d) => d.success + d.failed)),
    [dailyData],
  );

  const maxFailureCount = useMemo(
    () => (failureReasons.length > 0 ? Math.max(...failureReasons.map((f) => f.count)) : 1),
    [failureReasons],
  );

  // Skeleton on the initial load and while a scope/range switch refetches (data
  // is reset to null) — the header with the scope/range controls stays
  // interactive. On error the shell renders with empty data; the hook surfaces
  // the failure via a notification, matching the previous behavior.
  const pendingInitial = !data && !error;

  // The comparison renders after the fleet data and its own read, later than the browser's jump to
  // a #how-you-compare link: scroll once it is on the page.
  const peerScrolled = useRef(false);
  useEffect(() => {
    if (peerScrolled.current || pendingInitial || peer.status !== "ready") return;
    peerScrolled.current = true;
    if (window.location.hash === `#${HOW_YOU_COMPARE_ANCHOR}`) {
      document.getElementById(HOW_YOU_COMPARE_ANCHOR)?.scrollIntoView({ block: "start" });
    }
  }, [pendingInitial, peer.status]);

  return (
    <ProtectedRoute>
      <div className="min-h-screen bg-gray-50">
        <GlobalAdminBanner show={scope.isGlobalAdmin} delegated={scope.isDelegatedScope} subtitle={globalAdminSubtitle(scope)} />
        <header className="bg-white shadow">
          <div className="max-w-7xl mx-auto py-6 px-4 sm:px-6 lg:px-8">
            <div className="flex flex-wrap items-center justify-between gap-y-3">
              <div>
                <div className="flex items-center space-x-3">
                  <svg
                    className="w-8 h-8 text-green-600"
                    fill="none"
                    viewBox="0 0 24 24"
                    stroke="currentColor"
                  >
                    <path
                      strokeLinecap="round"
                      strokeLinejoin="round"
                      strokeWidth={2}
                      d="M9 19v-6a2 2 0 00-2-2H5a2 2 0 00-2 2v6a2 2 0 002 2h2a2 2 0 002-2zm0 0V9a2 2 0 012-2h2a2 2 0 012 2v10m-6 0a2 2 0 002 2h2a2 2 0 002-2m0 0V5a2 2 0 012-2h2a2 2 0 012 2v14a2 2 0 01-2 2h-2a2 2 0 01-2-2z"
                    />
                  </svg>
                  <h1 className="text-2xl font-normal text-gray-900">
                    Fleet Health
                  </h1>
                </div>
              </div>
              <div className="flex flex-wrap items-center gap-2">
                <TenantScopeSelector scope={scope} allowAggregated />
                <SegmentedControl
                  options={WINDOW_PRESET_OPTIONS}
                  value={days}
                  onChange={setDays}
                />
                <DocsLink path={DOCS_PATHS.fleetHealth} label="Docs" />
              </div>
            </div>
          </div>
        </header>

        <main className="max-w-7xl mx-auto py-6 px-4 sm:px-6 lg:px-8">
          {pendingInitial ? (
            <div aria-busy="true" aria-label="Loading" className="space-y-8">
              <FleetStatRowSkeleton count={5} />
              <TableSkeleton wrapped columns={4} rows={8} />
            </div>
          ) : (
          <>
          {/* Group-tag view filter: stays next to the figures it changes, screenshots included. */}
          {groupTagFilterActive && (
            <div className="mb-4 flex flex-wrap items-center gap-2">
              <span className="inline-flex items-center gap-2 rounded-full bg-gray-100 px-3 py-1 text-sm text-gray-700">
                {`Excluding ${describeGroupTagExclusion(groupTagExclusion)} · ${data?.excludedSessions ?? 0} ${
                  data?.excludedSessions === 1 ? "session" : "sessions"
                }`}
                <button
                  type="button"
                  onClick={clearGroupTagExclusion}
                  className="text-gray-500 hover:text-gray-900"
                  title="Show all group tags"
                  aria-label="Show all group tags"
                >
                  ✕
                </button>
              </span>
            </div>
          )}

          {/* Top Stats: cards on a wide row, one compact panel on a phone (FleetStatRow). */}
          <FleetStatRow
            className="mb-8"
            stats={[
              {
                title: "Success Rate",
                value: finishedCount > 0 ? stats.successRate.toFixed(1) : "—",
                unit: finishedCount > 0 ? "%" : undefined,
                subtitle:
                  finishedCount > 0
                    ? `${stats.succeeded} of ${finishedCount} finished enrollments`
                    : "No finished enrollments yet",
                color:
                  finishedCount === 0
                    ? "slate"
                    : stats.successRate >= 95
                    ? "green"
                    : stats.successRate >= 80
                    ? "yellow"
                    : "red",
                compact: {
                  label: "Success rate",
                  note: finishedCount > 0 ? `${stats.succeeded} of ${finishedCount} finished` : "No finished yet",
                },
              },
              // Median, not mean: enrollment durations are heavily right-skewed, so a few
              // overnight/WhiteGlove outliers made the old average card read like hours.
              // The P90 subtitle keeps the tail visible — that skew is the diagnostic signal.
              {
                title: "Median Enrollment Time",
                value: stats.medianDuration > 0 ? stats.medianDuration.toString() : "—",
                unit: stats.medianDuration > 0 ? "min" : undefined,
                subtitle: p90Text ? `${p90Text} · completed enrollments` : "Completed enrollments",
                color: "blue",
                compact: { label: "Median", note: p90Text ?? undefined },
              },
              {
                title: "Failed",
                value: stats.failed.toString(),
                subtitle: "Needs attention",
                color: "red",
                compact: { label: "Failed" },
              },
              {
                title: "Incomplete",
                value: stats.incomplete.toString(),
                subtitle: "No completion signal — not a failure",
                color: "slate",
                compact: { label: "Incomplete", note: "not a failure" },
              },
              {
                title: "Active Now",
                value: stats.inProgress.toString(),
                subtitle: "Currently enrolling",
                color: "blue",
                compact: { label: "Active now" },
              },
            ]}
          />

          {/* Enrollments Timeline */}
          <div className="bg-white shadow rounded-lg p-6 mb-8">
            <h2 className="text-lg font-semibold text-gray-900 mb-4">
              Enrollments Timeline
            </h2>
            {stats.total === 0 ? (
              <div className="text-center py-8 text-gray-500">
                No enrollments in this time range.
              </div>
            ) : (
              <div>
                <div className="flex items-end space-x-1 h-48">
                  {dailyData.map((day) => {
                    const total = day.success + day.failed;
                    const heightPct =
                      maxDaily > 0 ? (total / maxDaily) * 100 : 0;
                    const successPct =
                      total > 0 ? (day.success / total) * heightPct : 0;
                    const failedPct = heightPct - successPct;

                    return (
                      <div
                        key={day.date}
                        className="flex-1 flex flex-col items-center justify-end h-full group relative"
                      >
                        {/* Tooltip */}
                        {total > 0 && (
                          <div className="absolute -top-8 bg-gray-900 text-white text-xs px-2 py-1 rounded opacity-0 group-hover:opacity-100 transition-opacity whitespace-nowrap z-10">
                            {day.success} ok, {day.failed} failed
                          </div>
                        )}
                        <div
                          className="w-full flex flex-col justify-end"
                          style={{ height: `${heightPct}%` }}
                        >
                          {day.failed > 0 && (
                            <div
                              className="w-full bg-red-400 rounded-t"
                              style={{
                                height: `${
                                  heightPct > 0
                                    ? (failedPct / heightPct) * 100
                                    : 0
                                }%`,
                                minHeight:
                                  day.failed > 0 ? "2px" : undefined,
                              }}
                            />
                          )}
                          {day.success > 0 && (
                            <div
                              className={`w-full bg-green-500 ${
                                day.failed === 0 ? "rounded-t" : ""
                              }`}
                              style={{
                                height: `${
                                  heightPct > 0
                                    ? (successPct / heightPct) * 100
                                    : 0
                                }%`,
                                minHeight:
                                  day.success > 0 ? "2px" : undefined,
                              }}
                            />
                          )}
                        </div>
                      </div>
                    );
                  })}
                </div>
                {/* X-axis labels - show subset */}
                <div className="flex space-x-1 mt-2">
                  {dailyData.map((day, i) => {
                    const showLabel =
                      dailyData.length <= 14 ||
                      i % Math.ceil(dailyData.length / 10) === 0 ||
                      i === dailyData.length - 1;
                    return (
                      <div
                        key={day.date}
                        className="flex-1 text-center text-[10px] text-gray-500"
                      >
                        {showLabel ? day.label : ""}
                      </div>
                    );
                  })}
                </div>
                <div className="flex items-center space-x-4 mt-3 text-xs text-gray-500">
                  <div className="flex items-center space-x-1">
                    <div className="w-3 h-3 bg-green-500 rounded" />
                    <span>Success ({stats.succeeded})</span>
                  </div>
                  <div className="flex items-center space-x-1">
                    <div className="w-3 h-3 bg-red-400 rounded" />
                    <span>Failed ({stats.failed})</span>
                  </div>
                </div>
              </div>
            )}
          </div>

          {/* Three column: Failure Reasons + Slowest Models + Top Failing Models */}
          <div className="grid grid-cols-1 lg:grid-cols-3 gap-6 mb-8">
            {/* Top Failure Reasons */}
            <div className="bg-white shadow rounded-lg p-6">
              <h2 className="text-lg font-semibold text-gray-900 mb-4">
                Top Failure Reasons
              </h2>
              {failureReasons.length === 0 ? (
                <div className="text-center py-6 text-gray-400 text-sm">
                  No failures in this time range
                </div>
              ) : (
                <div className="space-y-3">
                  {failureReasons.map((fr, i) => (
                    <div key={fr.reason} className="flex items-center space-x-3">
                      <span className="text-xs text-gray-400 w-4">
                        {i + 1}.
                      </span>
                      <div className="flex-1 min-w-0">
                        <div className="flex items-center justify-between mb-1">
                          <TruncatedLabel
                            text={fr.reason}
                            className="text-sm text-gray-700 pr-2"
                          />
                          <span className="text-sm font-medium text-gray-900 flex-shrink-0">
                            ({fr.count})
                          </span>
                        </div>
                        <div className="w-full h-2 bg-gray-100 rounded-full overflow-hidden">
                          <div
                            className="h-full bg-red-400 rounded-full"
                            style={{
                              width: `${(fr.count / maxFailureCount) * 100}%`,
                            }}
                          />
                        </div>
                      </div>
                    </div>
                  ))}
                </div>
              )}
            </div>

            {/* Slowest Device Models */}
            <div className="bg-white shadow rounded-lg p-6">
              <h2 className="text-lg font-semibold text-gray-900 mb-4">
                Slowest Models
              </h2>
              {slowestModels.length === 0 ? (
                <div className="text-center py-6 text-gray-400 text-sm">
                  No completed enrollments
                </div>
              ) : (
                <div className="space-y-3">
                  {slowestModels.map((m, i) => (
                    <div key={m.label} className="flex items-center space-x-3">
                      <span className="text-xs text-gray-400 w-4">
                        {i + 1}.
                      </span>
                      <div className="flex-1 min-w-0">
                        <div className="flex items-center justify-between mb-1">
                          <TruncatedLabel
                            text={m.label}
                            className="text-sm text-gray-700 pr-2"
                          />
                          <span className="text-sm font-medium text-gray-900 flex-shrink-0">
                            {m.avgMinutes} min
                          </span>
                        </div>
                        <div className="text-xs text-gray-400">
                          {`${m.count} ${m.count === 1 ? "enrollment" : "enrollments"}`}
                        </div>
                      </div>
                    </div>
                  ))}
                </div>
              )}
            </div>

            {/* Top Failing Models */}
            <div className="bg-white shadow rounded-lg p-6">
              <h2 className="text-lg font-semibold text-gray-900 mb-4">
                Top Failing Models
              </h2>
              {topFailingModels.length === 0 ? (
                <div className="text-center py-6 text-gray-400 text-sm">
                  No failures in this time range
                </div>
              ) : (
                <div className="space-y-3">
                  {topFailingModels.map((m, i) => (
                    <div key={m.label} className="flex items-center space-x-3">
                      <span className="text-xs text-gray-400 w-4">
                        {i + 1}.
                      </span>
                      <div className="flex-1 min-w-0">
                        <div className="flex items-center justify-between mb-1">
                          <TruncatedLabel
                            text={m.label}
                            className="text-sm text-gray-700 pr-2"
                          />
                          <span className="text-sm font-medium text-red-600 flex-shrink-0">
                            {m.failed} failed
                          </span>
                        </div>
                        <div className="flex items-center space-x-2">
                          <div className="flex-1 h-2 bg-gray-100 rounded-full overflow-hidden">
                            <div
                              className="h-full bg-red-400 rounded-full"
                              style={{ width: `${m.failureRate}%` }}
                            />
                          </div>
                          <span className="text-xs text-gray-400 flex-shrink-0">
                            {m.failureRate}%
                          </span>
                        </div>
                      </div>
                    </div>
                  ))}
                </div>
              )}
            </div>
          </div>

          {/* Slowest Apps + Top Failing Apps */}
          <div className="grid grid-cols-1 lg:grid-cols-2 gap-6 mb-8">
            {/* Slowest Apps */}
            <div className="bg-white shadow rounded-lg p-6">
              <h2 className="text-lg font-semibold text-gray-900 mb-4">
                Slowest Apps
                <span
                  className="ml-2 text-xs font-normal text-gray-400"
                  title="Averages measure the final install attempt only — IME evaluation passes and time queued behind other apps are not counted. Computed over installs with an observed duration; skipped (not-applicable) installs and installs whose start was never observed are excluded."
                >
                  measured installs
                </span>
                {groupTagFilterActive && <NotFilteredByGroupTag />}
              </h2>
              {!appMetrics || appMetrics.slowestApps.length === 0 ? (
                <div className="text-center py-6 text-gray-400 text-sm">
                  No app install data available
                </div>
              ) : (
                <div className="space-y-3">
                  {appMetrics.slowestApps.map((app, i) => {
                    const avgSec = app.avgDurationSeconds;
                    const avgLabel = avgSec >= 60
                      ? `${Math.round(avgSec / 60)} min`
                      : avgSec > 0
                      ? `${Math.round(avgSec)}s`
                      : "< 1s";
                    const maxSec = app.maxDurationSeconds;
                    const maxLabel = maxSec >= 60
                      ? `${Math.round(maxSec / 60)}m`
                      : maxSec > 0
                      ? `${Math.round(maxSec)}s`
                      : "< 1s";
                    const maxAvg = Math.max(
                      1,
                      ...appMetrics!.slowestApps.map((a) => a.avgDurationSeconds)
                    );
                    return (
                      <div
                        key={`${app.source}|${app.appName}`}
                        className="flex items-center space-x-3"
                      >
                        <span className="text-xs text-gray-400 w-4">
                          {i + 1}.
                        </span>
                        <div className="flex-1 min-w-0">
                          <div className="flex items-center justify-between mb-1">
                            <div className="flex items-center gap-2 min-w-0">
                              <TruncatedLabel
                                text={app.appName}
                                className="text-sm text-gray-700 pr-2"
                              />
                              <InstallSourcePill source={app.source} />
                            </div>
                            <span className="text-sm font-medium text-gray-900 flex-shrink-0">
                              {avgLabel} avg
                            </span>
                          </div>
                          <div className="flex items-center space-x-2">
                            <div className="flex-1 h-2 bg-gray-100 rounded-full overflow-hidden">
                              <div
                                className="h-full bg-amber-400 rounded-full"
                                style={{
                                  width: `${(avgSec / maxAvg) * 100}%`,
                                  minWidth: avgSec > 0 ? "2px" : "0",
                                }}
                              />
                            </div>
                            <span className="text-xs text-gray-400 flex-shrink-0">
                              {`max ${maxLabel} | ${app.succeeded} ${app.succeeded === 1 ? "install" : "installs"}`}
                            </span>
                          </div>
                        </div>
                      </div>
                    );
                  })}
                </div>
              )}
            </div>

            {/* Top Failing Apps */}
            <div className="bg-white shadow rounded-lg p-6">
              <h2 className="text-lg font-semibold text-gray-900 mb-4">
                Top Failing Apps
                {groupTagFilterActive && <NotFilteredByGroupTag />}
              </h2>
              {!appMetrics || appMetrics.topFailingApps.length === 0 ? (
                <div className="text-center py-6 text-gray-400 text-sm">
                  No app failures recorded
                </div>
              ) : (
                <div className="space-y-3">
                  {appMetrics.topFailingApps.map((app, i) => (
                    <div
                      key={`${app.source}|${app.appName}`}
                      className="flex items-center space-x-3"
                    >
                      <span className="text-xs text-gray-400 w-4">
                        {i + 1}.
                      </span>
                      <div className="flex-1 min-w-0">
                        <div className="flex items-center justify-between mb-1">
                          <div className="flex items-center gap-2 min-w-0">
                            <TruncatedLabel
                              text={app.appName}
                              className="text-sm text-gray-700 pr-2"
                            />
                            <InstallSourcePill source={app.source} />
                          </div>
                          <span className="text-sm font-medium text-red-600 flex-shrink-0">
                            {app.failed} failed
                          </span>
                        </div>
                        <div className="flex items-center space-x-2">
                          <div className="flex-1 h-2 bg-gray-100 rounded-full overflow-hidden">
                            <div
                              className="h-full bg-red-400 rounded-full"
                              style={{ width: `${app.failureRate}%` }}
                            />
                          </div>
                          <span className="text-xs text-gray-400 flex-shrink-0">
                            {app.failureRate}% of {app.succeeded + app.failed} finished
                          </span>
                        </div>
                        {app.topFailureCodes.length > 0 && (
                          <div className="text-xs text-gray-400 mt-1">
                            {app.topFailureCodes
                              .map((fc) => `${fc.code} (${fc.count}x)`)
                              .join(", ")}
                          </div>
                        )}
                      </div>
                    </div>
                  ))}
                </div>
              )}
            </div>
          </div>

          {/* How you compare — opens the analysis part, not the top of the page: it puts the figures above in context */}
          <HowYouCompareSection
            state={peer}
            showUpgrade={!scope.isGlobalOverride}
            headerNote={groupTagFilterActive ? <NotFilteredByGroupTag /> : undefined}
          />

          {/* Time attribution (F1) — sweep-maintained rolling 30d rollup per enrollment class */}
          <TimeAttributionSection
            data={timeAttribution}
            peer={peer.status === "ready" ? peer.data : null}
            headerNote={groupTagFilterActive ? <NotFilteredByGroupTag /> : undefined}
          />

          {/* First-time-right (F2) — journey-based wipe-and-retry visibility */}
          <DeviceJourneySection
            data={deviceJourneys}
            linkTenantId={isGlobalAdmin && selectedTenantId ? selectedTenantId : undefined}
            headerNote={groupTagFilterActive ? <NotFilteredByGroupTag /> : undefined}
          />

          {/* Health by Group Tag — over the whole window; hidden tags stay listed, dimmed, collapsed too */}
          {groupTagHealth.length > 0 && (
            <div className={`bg-white shadow rounded-lg p-6 mb-8 ${groupTagsCollapsible ? "pb-0" : ""}`}>
              <h2 className="text-lg font-semibold text-gray-900 mb-4">
                Health by Group Tag
                <span
                  className="ml-2 text-xs font-normal text-gray-400"
                  title="Autopilot group tag of the device in Intune, recorded when the Autopilot validation admitted the session. Hide a tag to take its sessions out of the figures on this page."
                >
                  Autopilot group tag in Intune
                </span>
              </h2>
              <div id="group-tag-health-rows" className="space-y-3">
                {visibleGroupTags.map((g) => {
                  const finished = g.succeeded + g.failed;
                  const successRate = finished > 0 ? Math.round((g.succeeded / finished) * 100) : null;
                  const href = dashboardGroupTagHref(g);
                  return (
                    <div key={g.label} className={`-mx-2 px-2 py-1 rounded-md ${g.excluded ? "opacity-50" : ""}`}>
                      <div className="flex items-baseline justify-between gap-3 mb-1">
                        {href ? (
                          <Link
                            href={href}
                            className="text-sm text-gray-700 hover:text-green-600 break-words leading-snug"
                            title={g.failed > 0 ? `Show failed enrollments with group tag ${g.label}` : `Show enrollments with group tag ${g.label}`}
                          >
                            {g.label}
                          </Link>
                        ) : (
                          <span className="text-sm text-gray-700 break-words leading-snug">{g.label}</span>
                        )}
                        <span className="flex flex-shrink-0 items-baseline gap-3">
                          <span className="text-sm font-medium text-gray-900">
                            {successRate !== null ? `${successRate}%` : "—"} <span className="text-xs font-normal text-gray-400">{`(${g.total} ${g.total === 1 ? "enrollment" : "enrollments"})`}</span>
                          </span>
                          <button
                            type="button"
                            onClick={() => (g.groupTag ? toggleTag(g.groupTag) : toggleUntagged())}
                            className="text-xs text-gray-500 hover:text-gray-900"
                            title={g.excluded ? "Count these sessions on this page again" : "Take these sessions out of the figures on this page"}
                          >
                            {g.excluded ? "Show" : "Hide"}
                          </button>
                        </span>
                      </div>
                      <SuccessRateBar successRate={successRate} />
                    </div>
                  );
                })}
              </div>
              {groupTagsCollapsible && (
                <div className="-mx-6 mt-5 border-t border-gray-200">
                  <button
                    type="button"
                    onClick={() => setGroupTagsExpanded((e) => !e)}
                    aria-expanded={groupTagsExpanded}
                    aria-controls="group-tag-health-rows"
                    className="flex w-full min-h-12 items-center justify-center gap-1.5 rounded-b-lg text-sm font-medium text-green-700 hover:bg-gray-50 hover:text-green-800 focus:outline-none focus-visible:ring-2 focus-visible:ring-inset focus-visible:ring-green-500"
                  >
                    {groupTagsExpanded
                      ? `Show top ${COLLAPSED_GROUP_TAG_ROWS} only`
                      : `Show all ${groupTagHealth.length} group tags`}
                    <svg
                      className={`h-4 w-4 transition-transform ${groupTagsExpanded ? "rotate-180" : ""}`}
                      fill="none"
                      stroke="currentColor"
                      viewBox="0 0 24 24"
                      aria-hidden="true"
                    >
                      <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M19 9l-7 7-7-7" />
                    </svg>
                  </button>
                </div>
              )}
            </div>
          )}

          {/* Health by Device Model */}
          <div className="bg-white shadow rounded-lg p-6">
            <h2 className="text-lg font-semibold text-gray-900 mb-4">
              Health by Device Model
            </h2>
            {modelHealth.length === 0 ? (
              <div className="text-center py-6 text-gray-400 text-sm">
                No data available
              </div>
            ) : (
              <div className="space-y-3">
                {modelHealth.map((m) => {
                  // Rate over finished enrollments only; devices still enrolling don't count
                  // against the model. No finished enrollments → no rate ("—", neutral bar).
                  const finished = m.succeeded + m.failed;
                  const successRate =
                    finished > 0
                      ? Math.round((m.succeeded / finished) * 100)
                      : null;
                  const href = dashboardModelHref(m);
                  const row = (
                    <>
                      <div className="flex items-baseline justify-between mb-1">
                        <span className="text-sm text-gray-700 group-hover:text-green-600 break-words leading-snug">{m.label}</span>
                        <span className="ml-3 flex-shrink-0 text-sm font-medium text-gray-900">
                          {successRate !== null ? `${successRate}%` : "—"} <span className="text-xs font-normal text-gray-400">{`(${m.total} ${m.total === 1 ? "enrollment" : "enrollments"})`}</span>
                        </span>
                      </div>
                      <SuccessRateBar successRate={successRate} />
                    </>
                  );
                  // The "Unknown" bucket (no manufacturer, no model) has nothing to search for.
                  return href ? (
                    <Link
                      key={m.label}
                      href={href}
                      className="block -mx-2 px-2 py-1 rounded-md hover:bg-gray-50 transition-colors group cursor-pointer"
                      title={m.failed > 0 ? `Show failed enrollments for ${m.label}` : `Show enrollments for ${m.label}`}
                    >
                      {row}
                    </Link>
                  ) : (
                    <div key={m.label} className="-mx-2 px-2 py-1">
                      {row}
                    </div>
                  );
                })}
              </div>
            )}
          </div>
          </>
          )}
        </main>
      </div>
    </ProtectedRoute>
  );
}

/** Success-rate bar of a breakdown row: green from 95 %, yellow from 80 %, red below, grey without finished enrollments. */
function SuccessRateBar({ successRate }: { successRate: number | null }) {
  return (
    <div className="w-full h-2 bg-gray-100 rounded-full overflow-hidden">
      <div
        className={`h-full rounded-full transition-all ${
          successRate === null
            ? "bg-gray-300"
            : successRate >= 95
            ? "bg-green-500"
            : successRate >= 80
            ? "bg-yellow-500"
            : "bg-red-500"
        }`}
        style={{ width: `${successRate ?? 0}%` }}
      />
    </div>
  );
}
