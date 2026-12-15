import { formatBytes, formatThroughput } from "@/lib/formatting";
import type { GlobalAverages, LocationMetrics } from "@/lib/generated/wire-types.generated";
import { MAP_COLOR_MODE_BY_ID } from "./mapColorModes";
import { locationRowId, locationSelectionKey } from "./locationSelection";

export type SortBy =
  | "sessionCount"
  | "avgDurationMinutes"
  | "appLoadScore"
  | "avgThroughputBytesPerSec"
  | "medianApiLatencyMs"
  | "avgDoPercentPeerCaching";

export function sortLocations(rows: readonly LocationMetrics[], sortBy: SortBy, sortDesc: boolean): LocationMetrics[] {
  return [...rows].sort((a, b) => (sortDesc ? b[sortBy] - a[sortBy] : a[sortBy] - b[sortBy]));
}

// Module-level so React keeps a stable component identity across renders
// (react-hooks/static-components: an inline component type remounts on every render).
function SortIcon({ col, sortBy, sortDesc }: { col: SortBy; sortBy: SortBy; sortDesc: boolean }) {
  if (sortBy !== col) return <span className="text-gray-300 ml-1">&#8597;</span>;
  return <span className="text-blue-600 ml-1">{sortDesc ? "▼" : "▲"}</span>;
}

interface LocationRowProps {
  loc: LocationMetrics;
  globalAverages: GlobalAverages;
  /** A row of Windows 365 Cloud PCs: own hover key and row anchor, a Cloud PC badge. */
  cloudPc: boolean;
  /** Hover key of the highlighted row (locationSelectionKey). */
  selectedKey: string | null;
  onHover: (selectionKey: string) => void;
  onOpen: (loc: LocationMetrics, cloudPc: boolean) => void;
}

// Module-level (react-hooks/static-components).
function LocationRow({ loc, globalAverages, cloudPc, selectedKey, onHover, onOpen }: LocationRowProps) {
  const key = locationSelectionKey(loc.locationKey, cloudPc);
  return (
    <tr
      id={locationRowId(key)}
      className={`hover:bg-gray-50 transition-colors cursor-pointer ${selectedKey === key ? "bg-blue-50" : ""}`}
      onClick={() => onOpen(loc, cloudPc)}
      onMouseEnter={() => onHover(key)}
    >
      {/* Outlier accent on the cell, not the row: the tbody's divide color overrides a row's border-color. */}
      <td className={`px-4 py-3 text-sm text-gray-900 ${loc.isOutlier ? "border-l-4 border-l-red-400" : ""}`}>
        <div className="flex items-center">
          <span className="font-medium">{loc.locationKey}</span>
          {cloudPc && (
            <span
              className="ml-2 px-2 inline-flex flex-shrink-0 items-center gap-1 whitespace-nowrap text-xs leading-5 font-semibold rounded-full bg-sky-100 text-sky-800"
              title="Windows 365 Cloud PCs: the location is the Azure region they run in"
            >
              Cloud PC
            </span>
          )}
          {loc.isOutlier && (
            <span
              className={`ml-2 inline-flex items-center px-2 py-0.5 rounded text-xs font-medium ${
                loc.outlierDirection === "slow" ? "bg-red-100 text-red-800" : "bg-green-100 text-green-800"
              }`}
            >
              {loc.outlierDirection === "slow" ? "Slow" : "Fast"}
            </span>
          )}
        </div>
        {loc.avgAppCount > 0 && (
          <div className="text-xs text-gray-400 mt-0.5">
            ~{loc.avgAppCount} apps/session &middot; {formatBytes(loc.totalDownloadBytes, "—")} total
          </div>
        )}
      </td>
      <td className="px-4 py-3 text-sm text-gray-700 font-medium">{loc.sessionCount}</td>
      <td className="px-4 py-3 text-sm">
        {/* Rate is over finished enrollments (succeeded + failed) only; a
            location where everything is still in flight has no rate yet. */}
        {loc.succeeded + loc.failed > 0 ? (
          <span
            className={`inline-flex items-center px-2 py-0.5 rounded text-xs font-medium ${MAP_COLOR_MODE_BY_ID.success.resolve(loc, globalAverages).className}`}
          >
            {loc.successRate}%
          </span>
        ) : (
          <span
            className="inline-flex items-center px-2 py-0.5 rounded text-xs font-medium bg-gray-100 text-gray-500"
            title="No finished enrollments yet"
          >
            —
          </span>
        )}
      </td>
      <td className="px-4 py-3 text-sm">
        <span
          className={`inline-flex items-center px-2 py-0.5 rounded text-xs font-medium ${MAP_COLOR_MODE_BY_ID.duration.resolve(loc, globalAverages).className}`}
          title={loc.avgDurationMinutes > 0 ? undefined : "No succeeded enrollments yet"}
        >
          {loc.avgDurationMinutes > 0 ? `${Math.round(loc.avgDurationMinutes)} min` : "—"}
        </span>
      </td>
      <td className="px-4 py-3 text-sm text-gray-500">
        {loc.p95DurationMinutes > 0 ? `${Math.round(loc.p95DurationMinutes)} min` : "—"}
      </td>
      <td className="px-4 py-3 text-sm">
        <span className={`font-medium ${MAP_COLOR_MODE_BY_ID.score.resolve(loc, globalAverages).className}`}>
          {loc.appLoadScore > 0 ? Math.round(loc.appLoadScore) : "—"}
        </span>
        {loc.minutesPerApp > 0 && (
          <span className="text-xs text-gray-400 ml-1">({loc.minutesPerApp.toFixed(1)} min/app)</span>
        )}
      </td>
      <td className="px-4 py-3 text-sm text-gray-700">{formatThroughput(loc.avgThroughputBytesPerSec)}</td>
      <td className="px-4 py-3 text-sm">
        {loc.medianApiLatencyMs > 0 ? (
          <div
            title={`Median across ${loc.apiLatencySessionCount} session(s) with latency data · weighted avg ${Math.round(loc.avgApiLatencyMs)} ms${loc.apiLatencyVsGlobalPct !== 0 ? ` · ${loc.apiLatencyVsGlobalPct > 0 ? "+" : ""}${loc.apiLatencyVsGlobalPct.toFixed(0)}% vs global` : ""}`}
          >
            <span
              className={`inline-flex items-center px-2 py-0.5 rounded text-xs font-medium ${MAP_COLOR_MODE_BY_ID.latency.resolve(loc, globalAverages).className}`}
            >
              {Math.round(loc.medianApiLatencyMs)} ms
            </span>
            <span className="text-xs text-gray-400 ml-1">({loc.apiLatencySessionCount})</span>
          </div>
        ) : (
          <span
            className="text-gray-300"
            title="No sessions with latency data yet (requires agent ≥ 2.0 with latency reporting)"
          >
            —
          </span>
        )}
      </td>
      <td className="px-4 py-3 text-sm">
        {loc.doSessionCount > 0 ? (
          <div
            title={
              loc.totalDoBytesFromPeers > 0
                ? `LAN: ${formatBytes(loc.totalDoBytesFromLanPeers, "—")} | Group: ${formatBytes(loc.totalDoBytesFromGroupPeers, "—")} | Internet: ${formatBytes(loc.totalDoBytesFromInternetPeers, "—")}`
                : `${loc.doSessionCount} session(s) with DO data`
            }
          >
            <span
              className={`inline-flex items-center px-2 py-0.5 rounded text-xs font-medium ${MAP_COLOR_MODE_BY_ID.do.resolve(loc, globalAverages).className}`}
            >
              {loc.avgDoPercentPeerCaching > 0 ? `${loc.avgDoPercentPeerCaching}%` : "0%"}
            </span>
            <span className="text-xs text-gray-400 ml-1">({loc.doSessionCount})</span>
          </div>
        ) : (
          <span className="text-gray-300">—</span>
        )}
      </td>
      <td className="px-4 py-3 text-sm">
        <div className="flex items-center justify-between">
          {loc.avgDurationMinutes > 0 && loc.durationVsGlobalPct !== 0 ? (
            <span
              className={`inline-flex items-center px-2 py-0.5 rounded text-xs font-medium ${
                loc.durationVsGlobalPct > 0 ? "bg-red-50 text-red-700" : "bg-green-50 text-green-700"
              }`}
            >
              {loc.durationVsGlobalPct > 0 ? "+" : ""}
              {loc.durationVsGlobalPct.toFixed(0)}%
            </span>
          ) : (
            <span className="text-gray-400">—</span>
          )}
          <svg className="w-4 h-4 text-gray-400 ml-2 flex-shrink-0" fill="none" viewBox="0 0 24 24" stroke="currentColor">
            <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M9 5l7 7-7 7" />
          </svg>
        </div>
      </td>
    </tr>
  );
}

interface LocationTableProps {
  /** Locations of physical devices, sorted. */
  rows: LocationMetrics[];
  /** Windows 365 Cloud PC locations, sorted; listed below a band of their own, in the same columns. */
  cloudPcRows: LocationMetrics[];
  /** Sessions behind cloudPcRows, for the band. */
  cloudPcSessions: number;
  globalAverages: GlobalAverages;
  /** Whom the benchmark covers, from benchmarkPopulation(). */
  population: string;
  sortBy: SortBy;
  sortDesc: boolean;
  onSort: (col: SortBy) => void;
  /** Hover key of the highlighted row (locationSelectionKey). */
  selectedKey: string | null;
  onHover: (selectionKey: string) => void;
  onOpen: (loc: LocationMetrics, cloudPc: boolean) => void;
}

const COLUMN_COUNT = 10;

/**
 * The Location Performance table. Cloud PC rows share the table (and so the column widths) with
 * the physical rows, below a band that says what their location means; one sort orders both groups.
 */
export function LocationTable({
  rows,
  cloudPcRows,
  cloudPcSessions,
  globalAverages,
  population,
  sortBy,
  sortDesc,
  onSort,
  selectedKey,
  onHover,
  onOpen,
}: LocationTableProps) {
  const rowProps = { globalAverages, selectedKey, onHover, onOpen };
  return (
    <div className="overflow-x-auto">
      <table className="min-w-full divide-y divide-gray-200">
        <thead className="bg-gray-50">
          <tr>
            <th className="px-4 py-3 text-left text-xs font-medium text-gray-500 uppercase tracking-wider">
              Location
            </th>
            <th
              className="px-4 py-3 text-left text-xs font-medium text-gray-500 uppercase tracking-wider cursor-pointer hover:text-gray-700"
              onClick={() => onSort("sessionCount")}
            >
              Sessions <SortIcon col="sessionCount" sortBy={sortBy} sortDesc={sortDesc} />
            </th>
            <th className="px-4 py-3 text-left text-xs font-medium text-gray-500 uppercase tracking-wider">
              Success
            </th>
            <th
              className="px-4 py-3 text-left text-xs font-medium text-gray-500 uppercase tracking-wider cursor-pointer hover:text-gray-700"
              onClick={() => onSort("avgDurationMinutes")}
              title="Average enrollment duration of the succeeded sessions at this location in the selected range"
            >
              Avg Duration <SortIcon col="avgDurationMinutes" sortBy={sortBy} sortDesc={sortDesc} />
            </th>
            <th
              className="px-4 py-3 text-left text-xs font-medium text-gray-500 uppercase tracking-wider"
              title="95th percentile: 95 out of 100 succeeded enrollments at this location finished within this time"
            >
              P95
            </th>
            <th
              className="px-4 py-3 text-left text-xs font-medium text-gray-500 uppercase tracking-wider cursor-pointer hover:text-gray-700"
              onClick={() => onSort("appLoadScore")}
            >
              App-Load-Score <SortIcon col="appLoadScore" sortBy={sortBy} sortDesc={sortDesc} />
            </th>
            <th
              className="px-4 py-3 text-left text-xs font-medium text-gray-500 uppercase tracking-wider cursor-pointer hover:text-gray-700"
              onClick={() => onSort("avgThroughputBytesPerSec")}
            >
              Throughput <SortIcon col="avgThroughputBytesPerSec" sortBy={sortBy} sortDesc={sortDesc} />
            </th>
            <th
              className="px-4 py-3 text-left text-xs font-medium text-gray-500 uppercase tracking-wider cursor-pointer hover:text-gray-700"
              onClick={() => onSort("medianApiLatencyMs")}
              title="Agent→backend HTTP round-trip measured on the devices (median per location) — high values indicate network distance to the backend region"
            >
              API Latency <SortIcon col="medianApiLatencyMs" sortBy={sortBy} sortDesc={sortDesc} />
            </th>
            <th
              className="px-4 py-3 text-left text-xs font-medium text-gray-500 uppercase tracking-wider cursor-pointer hover:text-gray-700"
              onClick={() => onSort("avgDoPercentPeerCaching")}
            >
              P2P % <SortIcon col="avgDoPercentPeerCaching" sortBy={sortBy} sortDesc={sortDesc} />
            </th>
            <th
              className="px-4 py-3 text-left text-xs font-medium text-gray-500 uppercase tracking-wider"
              title={`Avg Duration of this location against the benchmark's Avg Duration (${population}, same range) — positive = slower, negative = faster`}
            >
              vs Global
            </th>
          </tr>
        </thead>
        <tbody className="bg-white divide-y divide-gray-200">
          {rows.length === 0 && (
            <tr>
              <td colSpan={COLUMN_COUNT} className="p-8 text-center text-gray-500">
                No physical devices with location data in the selected time range.
              </td>
            </tr>
          )}
          {rows.map((loc) => (
            <LocationRow key={loc.locationKey} loc={loc} cloudPc={false} {...rowProps} />
          ))}
          {cloudPcRows.length > 0 && (
            <tr className="bg-gray-50">
              <td colSpan={COLUMN_COUNT} className="px-4 pt-4 pb-3">
                <div className="flex flex-wrap items-center gap-2">
                  <h3 className="text-base font-semibold text-gray-900">Windows 365 Cloud PCs</h3>
                  <span className="px-2 inline-flex items-center text-xs leading-5 font-semibold rounded-full bg-sky-100 text-sky-800">
                    {cloudPcRows.length} location{cloudPcRows.length === 1 ? "" : "s"} &middot; {cloudPcSessions} session
                    {cloudPcSessions === 1 ? "" : "s"}
                  </span>
                </div>
                <p className="mt-1 text-xs text-gray-600">
                  Location = the Azure region the Cloud PC runs in, not where its users work. Not part of the benchmark;
                  vs Global compares with the physical devices above.
                </p>
              </td>
            </tr>
          )}
          {cloudPcRows.map((loc) => (
            <LocationRow key={locationSelectionKey(loc.locationKey, true)} loc={loc} cloudPc {...rowProps} />
          ))}
        </tbody>
      </table>
    </div>
  );
}
