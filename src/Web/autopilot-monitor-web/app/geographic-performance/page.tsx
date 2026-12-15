"use client";

import { Suspense, useEffect, useState, useRef, useMemo, useCallback } from "react";
import { useRouter } from "next/navigation";
import dynamic from "next/dynamic";
import { ProtectedRoute } from "../../components/ProtectedRoute";
import TruncatedLabel from "@/components/TruncatedLabel";
import { useAuth } from "../../contexts/AuthContext";
import { scopedApi } from "@/lib/scopedApi";
import { useAggregatedAdminScope } from "@/hooks";
import { useFetchProgress } from "@/hooks/useFetchProgress";
import { GlobalAdminBanner, globalAdminSubtitle } from "@/components/GlobalAdminBanner";
import { TenantScopeSelector } from "@/components/TenantScopeSelector";
import { SegmentedControl } from "@/components/SegmentedControl";
import { WINDOW_PRESET_OPTIONS, windowProgressKey } from "@/lib/timeWindow";
import { useWindowDays } from "@/hooks/useWindowDays";
import { GEO_DEFAULT_WINDOW_DAYS } from "./geoWindow";
import { CalculatingCard } from "@/components/CalculatingCard";
import { DocsLink } from "@/components/DocsLink";
import { DOCS_PATHS } from "@/lib/docsPaths";
import { formatBytes, formatThroughput } from "@/lib/formatting";
import type { GeographicMetricsResponse, LocationMetrics } from "@/lib/generated/wire-types.generated";
import {
  DEFAULT_MAP_COLOR_MODE,
  MAP_COLOR_MODES,
  MAP_COLOR_MODE_BY_ID,
  NO_BUCKET_FILTER,
  isMapColorModeId,
  type BucketFilter,
  type MapColorModeId,
} from "./mapColorModes";
import { MapLegend } from "./MapLegend";
import { LocationTableNote, benchmarkPopulation } from "./LocationTableNote";
import { LocationTable, sortLocations, type SortBy } from "./LocationTable";
import { fetchJson } from "@/lib/apiClient";

// A cross-tenant geo aggregation can take tens of seconds server-side; the default 30s fetch
// timeout would abort it client-side while the server keeps computing.
const GEO_FETCH_TIMEOUT_MS = 180_000;

// Dynamically import the map component (Leaflet requires window/document)
const GeoMap = dynamic(() => import("./GeoMap"), { ssr: false });

type GroupBy = "city" | "region" | "country";

export default function GeographicPerformancePage() {
  // useSearchParams (the ?days= window) requires a Suspense boundary under the static export.
  // ProtectedRoute stays outermost: the content's loading card waits for a tenant scope that a
  // signed-out tab never gets, so rendered outside it the login redirect would never fire.
  return (
    <ProtectedRoute>
      <Suspense fallback={<div className="min-h-screen bg-gray-50" />}>
        <GeographicPerformanceContent />
      </Suspense>
    </ProtectedRoute>
  );
}

function GeographicPerformanceContent() {
  const router = useRouter();

  const [geoMetrics, setGeoMetrics] = useState<GeographicMetricsResponse | null>(null);
  const [loading, setLoading] = useState(true);
  const [groupBy, setGroupBy] = useState<GroupBy>("city");
  const [sortBy, setSortBy] = useState<SortBy>("sessionCount");
  const [sortDesc, setSortDesc] = useState(true);
  const [selectedLocation, setSelectedLocation] = useState<string | null>(null);
  const [colorModeId, setColorModeId] = useState<MapColorModeId>(DEFAULT_MAP_COLOR_MODE);
  const colorMode = MAP_COLOR_MODE_BY_ID[colorModeId];
  // Legend selection; buckets belong to a mode, so a mode switch resets it (see the select).
  const [bucketFilter, setBucketFilter] = useState<BucketFilter>(NO_BUCKET_FILTER);

  const isTimeRangeMount = useRef(true);

  const { getAccessToken } = useAuth();

  // Global admin tenant scope (aggregated-capable): tenant list, selection ("" = all tenants),
  // and scope flags. Default selection is the GA's own tenant.
  const scope = useAggregatedAdminScope();
  const { routeGlobal, selectedTenantId, effectiveTenantId, isAggregatedGlobalView, scopeInitialized, scopeKey } = scope;

  // The window lives in the URL (?days=): page default 30, capped to the viewed tenant's edition.
  const { days, ready: windowReady, setDays } = useWindowDays({ defaultDays: GEO_DEFAULT_WINDOW_DAYS, tenantId: effectiveTenantId });

  const progress = useFetchProgress(windowProgressKey("geoPerf.lastFetchMs", days));
  const { begin: progressBegin, finish: progressFinish } = progress;

  const fetchGeoMetrics = useCallback(async (windowDays: number = days, group: GroupBy = groupBy) => {
    let succeeded = false;
    try {
      progressBegin();
      const endpoint = scopedApi.geographic({ routeGlobal, selectedTenantId, effectiveTenantId }, windowDays, group);
      setGeoMetrics(await fetchJson<GeographicMetricsResponse>(endpoint, getAccessToken, { signal: AbortSignal.timeout(GEO_FETCH_TIMEOUT_MS) }));
      succeeded = true;
    } catch (error) {
      console.error("Failed to fetch geographic metrics:", error);
    } finally {
      progressFinish(succeeded);
      setLoading(false);
    }
  }, [routeGlobal, selectedTenantId, effectiveTenantId, getAccessToken, days, groupBy, progressBegin, progressFinish]);

  useEffect(() => {
    if (!scopeInitialized || !windowReady) return;
    const run = async () => {
      if (isTimeRangeMount.current) {
        isTimeRangeMount.current = false;
      } else {
        setLoading(true);
      }
      await fetchGeoMetrics(days, groupBy);
    };
    void run();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [scopeInitialized, windowReady, days, groupBy, scopeKey]);

  const sortedLocations = useMemo(
    () => sortLocations(geoMetrics?.locations ?? [], sortBy, sortDesc),
    [geoMetrics, sortBy, sortDesc]
  );
  // Windows 365 Cloud PCs: rows of their own, outside the benchmark (the backend keeps them out).
  const cloudPcLocations = useMemo(() => geoMetrics?.cloudPcLocations ?? [], [geoMetrics]);
  const sortedCloudPcLocations = useMemo(
    () => sortLocations(cloudPcLocations, sortBy, sortDesc),
    [cloudPcLocations, sortBy, sortDesc]
  );
  const hasCloudPcs = cloudPcLocations.length > 0;
  const population = benchmarkPopulation(hasCloudPcs);

  const stats = useMemo(() => {
    if (!geoMetrics) return null;
    const outliers = geoMetrics.locations.filter((l) => l.isOutlier);
    const withDuration = geoMetrics.locations.filter((l) => l.avgDurationMinutes > 0);
    const fastest = withDuration.length > 0
      ? withDuration.reduce((a, b) => (a.avgDurationMinutes < b.avgDurationMinutes ? a : b))
      : null;
    const slowest = withDuration.length > 0
      ? withDuration.reduce((a, b) => (a.avgDurationMinutes > b.avgDurationMinutes ? a : b))
      : null;
    return { outliers: outliers.length, fastest, slowest };
  }, [geoMetrics]);

  const handleSort = (col: SortBy) => {
    if (sortBy === col) {
      setSortDesc(!sortDesc);
    } else {
      setSortBy(col);
      setSortDesc(true);
    }
  };

  const openLocation = (loc: LocationMetrics, cloudPc: boolean) => {
    // Carry the selected tenant into the drill-in so a cross-tenant caller (GA override
    // or delegated/MSP) scopes the session list to it. Empty = GA all-tenants aggregate.
    // cloudPc keeps the list to the sessions this row counts: a city can have both rows.
    const tenantParam = selectedTenantId ? `&tenantId=${selectedTenantId}` : "";
    router.push(
      `/geographic-performance/sessions?locationKey=${encodeURIComponent(loc.locationKey)}&days=${days}&groupBy=${groupBy}&cloudPc=${cloudPc ? 1 : 0}${tenantParam}`
    );
  };

  if (loading) {
    return (
      <CalculatingCard
        title="Calculating geographic metrics…"
        subtitle="Aggregating sessions, download throughput and Delivery Optimization data by location."
        elapsedMs={progress.elapsedMs}
        estimateMs={progress.estimateMs}
      />
    );
  }

  return (
    <div className="min-h-screen bg-gray-50">
      <GlobalAdminBanner
        show={scope.isGlobalAdmin}
        delegated={scope.isDelegatedScope}
        subtitle={globalAdminSubtitle(scope, "aggregating data across all tenants")}
      />
      <header className="bg-white shadow">
        <div className="max-w-7xl mx-auto py-6 px-4 sm:px-6 lg:px-8">
          <div className="flex flex-wrap items-center justify-between gap-y-3">
            <div>
              <div className="flex items-center space-x-3">
                <svg className="w-8 h-8 text-green-600" fill="none" viewBox="0 0 24 24" stroke="currentColor">
                  <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M3.055 11H5a2 2 0 012 2v1a2 2 0 002 2 2 2 0 012 2v2.945M8 3.935V5.5A2.5 2.5 0 0010.5 8h.5a2 2 0 012 2 2 2 0 104 0 2 2 0 012-2h1.064M15 20.488V18a2 2 0 012-2h3.064M21 12a9 9 0 11-18 0 9 9 0 0118 0z" />
                </svg>
                <h1 className="text-2xl font-normal text-gray-900">Geographic Performance</h1>
              </div>
            </div>
            <div className="flex flex-wrap items-center gap-2">
              <TenantScopeSelector scope={scope} allowAggregated />
              {/* Time Range Toggle */}
              <SegmentedControl
                options={WINDOW_PRESET_OPTIONS}
                value={days}
                onChange={setDays}
              />
              {/* Group By Toggle */}
              <SegmentedControl
                options={[
                  { value: "city", label: "City" },
                  { value: "region", label: "Region" },
                  { value: "country", label: "Country" },
                ]}
                value={groupBy}
                onChange={(v) => setGroupBy(v as GroupBy)}
              />
              <DocsLink path={DOCS_PATHS.geographicPerformance} label="Docs" />
            </div>
          </div>
        </div>
      </header>

      <main className="max-w-7xl mx-auto py-6 px-4 sm:px-6 lg:px-8">
        {/* Geo Disabled Warning */}
        {geoMetrics && !geoMetrics.geoLocationEnabled && !isAggregatedGlobalView && (
          <div className="mb-4 bg-amber-50 border border-amber-200 rounded-lg p-4 flex items-start space-x-3">
            <svg className="w-5 h-5 text-amber-500 flex-shrink-0 mt-0.5" fill="none" viewBox="0 0 24 24" stroke="currentColor">
              <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M12 9v2m0 4h.01m-6.938 4h13.856c1.54 0 2.502-1.667 1.732-2.5L13.732 4c-.77-.833-1.964-.833-2.732 0L4.082 16.5c-.77.833.192 2.5 1.732 2.5z" />
            </svg>
            <div>
              <div className="text-sm font-medium text-amber-800">Geo-Location collection is disabled</div>
              <div className="text-sm text-amber-700 mt-0.5">
                New sessions will not collect location data. Enable geo-location in{" "}
                <a href="/settings/" className="underline hover:text-amber-900">Configuration</a>{" "}
                to start collecting geographic data for future enrollments.
              </div>
            </div>
          </div>
        )}

        {/* Coverage Info */}
        {geoMetrics && (
          <div className="mb-4 text-sm text-gray-500">
            {geoMetrics.locationsWithData} of {geoMetrics.totalSessions} sessions have location data
            {hasCloudPcs && (
              <>
                {" "}· {geoMetrics.cloudPcSessionsWithData} of them ran on Windows 365 Cloud PCs and are listed in
                their own section of the table below
              </>
            )}
            {geoMetrics.locationsWithData < geoMetrics.totalSessions && (
              <span className="ml-1 text-gray-400">(older sessions may lack geo data)</span>
            )}
          </div>
        )}

        {/* Summary Cards */}
        {geoMetrics && stats && (
          <div className="grid grid-cols-1 md:grid-cols-5 gap-4 mb-6">
            <div className="bg-white rounded-lg shadow p-4">
              <div className="text-sm font-medium text-gray-500">Locations Tracked</div>
              <div className="text-2xl font-bold text-gray-900">{geoMetrics.locations.length}</div>
              <div className="text-xs text-gray-400">
                {geoMetrics.locationsWithData - (geoMetrics.cloudPcSessionsWithData ?? 0)} sessions with geo
                {hasCloudPcs &&
                  ` · plus ${cloudPcLocations.length} Cloud PC location${cloudPcLocations.length === 1 ? "" : "s"}`}
              </div>
            </div>
            <div className="bg-white rounded-lg shadow p-4">
              <div className="text-sm font-medium text-gray-500">Outliers Detected</div>
              <div className={`text-2xl font-bold ${stats.outliers > 0 ? "text-red-600" : "text-green-600"}`}>
                {stats.outliers}
              </div>
              <div className="text-xs text-gray-400">&gt;2 std deviations from mean</div>
            </div>
            <div className="bg-white rounded-lg shadow p-4">
              <div className="text-sm font-medium text-gray-500">Fastest Location</div>
              <TruncatedLabel text={stats.fastest?.locationKey || "—"} className="block text-lg font-bold text-green-600" />
              <div className="text-xs text-gray-400">
                {stats.fastest ? `${Math.round(stats.fastest.avgDurationMinutes)} min avg` : "No data"}
              </div>
            </div>
            <div className="bg-white rounded-lg shadow p-4">
              <div className="text-sm font-medium text-gray-500">Slowest Location</div>
              <TruncatedLabel text={stats.slowest?.locationKey || "—"} className="block text-lg font-bold text-red-600" />
              <div className="text-xs text-gray-400">
                {stats.slowest ? `${Math.round(stats.slowest.avgDurationMinutes)} min avg` : "No data"}
              </div>
            </div>
            <div className="bg-white rounded-lg shadow p-4">
              <div className="text-sm font-medium text-gray-500">DO Peer Efficiency</div>
              <div className={`text-2xl font-bold ${
                geoMetrics.globalAverages.avgDoPercentPeerCaching > 30 ? "text-green-600" :
                geoMetrics.globalAverages.avgDoPercentPeerCaching > 0 ? "text-yellow-600" : "text-gray-400"
              }`}>
                {geoMetrics.globalAverages.avgDoPercentPeerCaching > 0
                  ? `${geoMetrics.globalAverages.avgDoPercentPeerCaching}%`
                  : "—"}
              </div>
              <div className="text-xs text-gray-400">
                {geoMetrics.globalAverages.totalDoBytesFromPeers > 0
                  ? `${formatBytes(geoMetrics.globalAverages.totalDoBytesFromPeers, "—")} from peers / ${formatBytes(geoMetrics.globalAverages.totalDoBytesFromPeers + geoMetrics.globalAverages.totalDoBytesFromHttp, "—")} total`
                  : "No DO data yet"}
              </div>
            </div>
          </div>
        )}

        {/* Map */}
        {geoMetrics && (geoMetrics.locations.length > 0 || hasCloudPcs) && (
          <div className="bg-white rounded-lg shadow mb-6">
            <div className="px-4 py-3 border-b border-gray-200 flex flex-wrap items-center justify-between gap-x-4 gap-y-2">
              <h2 className="text-lg font-semibold text-gray-900">Performance Map</h2>
              <label className="flex items-center gap-2 text-sm text-gray-600">
                Color by
                <select
                  value={colorModeId}
                  onChange={(e) => {
                    if (!isMapColorModeId(e.target.value)) return;
                    setColorModeId(e.target.value);
                    setBucketFilter(NO_BUCKET_FILTER);
                  }}
                  className="border border-gray-300 rounded-md px-2 py-1 text-sm text-gray-700 bg-white focus:outline-none focus:ring-2 focus:ring-green-500 focus:border-green-500"
                >
                  {MAP_COLOR_MODES.map((m) => (
                    <option key={m.id} value={m.id}>{m.label}</option>
                  ))}
                </select>
              </label>
            </div>
            <div className="p-4" style={{ height: "450px" }}>
              <GeoMap
                locations={geoMetrics.locations}
                cloudPcLocations={cloudPcLocations}
                globalAverages={geoMetrics.globalAverages}
                colorMode={colorMode}
                bucketFilter={bucketFilter}
                selectedLocation={selectedLocation}
                onLocationSelect={setSelectedLocation}
              />
            </div>
            <div className="px-4 pb-3">
              <MapLegend mode={colorMode} filter={bucketFilter} onFilterChange={setBucketFilter} showCloudPc={hasCloudPcs} />
            </div>
          </div>
        )}

        {/* Global Averages Banner */}
        {geoMetrics && (
          <div className="bg-blue-50 border border-blue-200 rounded-lg p-4 mb-6">
            <div className="text-sm font-medium text-blue-800">Global Averages (Benchmark)</div>
            <div className="text-xs text-blue-700 mb-2">
              {hasCloudPcs
                ? "Computed over the physical devices on this page, not over other customers or Cloud PCs — every vs Global figure compares against this line."
                : "Computed over the sessions on this page, not over other customers — every vs Global figure compares against this line."}
            </div>
            <div className="grid grid-cols-2 md:grid-cols-6 gap-4 text-sm">
              <div title="Average of the per-location Avg Duration values (locations with 3+ sessions) — every location counts once, so one large site does not set the benchmark">
                <span className="text-blue-600 font-medium">Avg Duration:</span>{" "}
                <span className="text-blue-900">{geoMetrics.globalAverages.avgDurationMinutes} min</span>
              </div>
              <div title="Median of the per-location Avg Duration values — half of your locations are faster, half slower">
                <span className="text-blue-600 font-medium">Median:</span>{" "}
                <span className="text-blue-900">{geoMetrics.globalAverages.medianDurationMinutes} min</span>
              </div>
              <div>
                <span className="text-blue-600 font-medium">Avg Min/App:</span>{" "}
                <span className="text-blue-900">{geoMetrics.globalAverages.avgMinutesPerApp} min</span>
              </div>
              <div>
                <span className="text-blue-600 font-medium">Avg Throughput:</span>{" "}
                <span className="text-blue-900">{formatThroughput(geoMetrics.globalAverages.avgThroughputBytesPerSec)}</span>
              </div>
              <div>
                <span className="text-blue-600 font-medium">DO P2P:</span>{" "}
                <span className="text-blue-900">
                  {geoMetrics.globalAverages.avgDoPercentPeerCaching > 0
                    ? `${geoMetrics.globalAverages.avgDoPercentPeerCaching}% peers`
                    : "No data"}
                </span>
              </div>
              <div title="Agent→backend HTTP round-trip: median across sessions with latency data (robust against outlier sessions)">
                <span className="text-blue-600 font-medium">API Latency:</span>{" "}
                <span className="text-blue-900">
                  {geoMetrics.globalAverages.medianApiLatencyMs > 0
                    ? `${Math.round(geoMetrics.globalAverages.medianApiLatencyMs)} ms`
                    : "No data"}
                </span>
              </div>
            </div>
          </div>
        )}

        {/* Heatmap Table */}
        {geoMetrics && (
          <div className="bg-white rounded-lg shadow overflow-hidden">
            <div className="px-4 py-3 border-b border-gray-200">
              <h2 className="text-lg font-semibold text-gray-900">Location Performance</h2>
            </div>
            {sortedLocations.length === 0 && !hasCloudPcs ? (
              <div className="p-8 text-center text-gray-500">
                No geographic data available for the selected time range.
              </div>
            ) : (
              <>
                <LocationTable
                  rows={sortedLocations}
                  cloudPcRows={sortedCloudPcLocations}
                  cloudPcSessions={geoMetrics.cloudPcSessionsWithData}
                  globalAverages={geoMetrics.globalAverages}
                  population={population}
                  sortBy={sortBy}
                  sortDesc={sortDesc}
                  onSort={handleSort}
                  selectedKey={selectedLocation}
                  onHover={setSelectedLocation}
                  onOpen={openLocation}
                />
                <LocationTableNote hasCloudPcs={hasCloudPcs} />
              </>
            )}
          </div>
        )}

        {/* No data state */}
        {!geoMetrics && !loading && (
          <div className="bg-white rounded-lg shadow p-8 text-center text-gray-500">
            Failed to load geographic metrics. Please try again later.
          </div>
        )}
      </main>
    </div>
  );
}
