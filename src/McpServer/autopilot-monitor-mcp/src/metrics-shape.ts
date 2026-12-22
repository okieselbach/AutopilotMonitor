/**
 * LLM-facing shaping of get_metrics answers whose wire form names a figure it does not hold:
 *  - enrollments: the backend counts its 7- and 30-day figures inside the session list it already cut to the
 *    window, so a shorter window repeats the window total under those names;
 *  - agent_efficiency: `overall` repeats the only row of `byVersion` when the window holds one agent version;
 *  - geography: a location without data for a figure carries 0, which reads as a measured 0 (a 0 % success rate,
 *    "-100 % against the typical location").
 * Each shaper leaves such a field out instead; the operation's notes say what a missing field means. Nothing is
 * lost: every left-out value is either a repeat or the backend's stand-in for "no data".
 */

import type {
  AgentEfficiencyMetricsResponse,
  GeographicMetricsResponse,
  LocationMetrics,
  PlatformUsageMetrics,
} from './generated/wire-types.generated.js';
import { rollingWindow } from './tools/shared.js';

/** The 7- and 30-day figures, each left out when the window is shorter than its span. */
const SPAN_FIGURES = [
  { span: 30, session: 'last30Days', tenant: 'active30Days' },
  { span: 7, session: 'last7Days', tenant: 'active7Days' },
] as const;

/**
 * get_metrics(metric="enrollments"). The window instants come from computedAt: the backend may answer from its
 * cache, and it counts back from the moment it computed the figures.
 */
export function shapeUsageMetrics(data: PlatformUsageMetrics): Record<string, unknown> {
  const days = data.windowDays;
  const sessions: Record<string, unknown> = { ...data.sessions };
  const tenants: Record<string, unknown> = { ...data.tenants };
  const omitted: string[] = [];
  for (const { span, session, tenant } of SPAN_FIGURES) {
    if (days >= span) continue;
    delete sessions[session];
    delete tenants[tenant];
    omitted.push(`sessions.${session}`, `tenants.${tenant}`);
  }
  return {
    ...data,
    sessions,
    tenants,
    ...rollingWindow(days, Date.parse(data.computedAt)),
    ...(omitted.length > 0
      ? { omitted: `${omitted.join(', ')}: they reach past the ${days}-day window and would only repeat its totals.` }
      : {}),
  };
}

/** get_metrics(metric="agent_efficiency"): with its window, `overall` only when it combines more than one version. */
export function shapeAgentEfficiency(data: AgentEfficiencyMetricsResponse): Record<string, unknown> {
  const window = rollingWindow(data.windowDays, Date.parse(data.computedAt));
  if ((data.byVersion as AgentEfficiencyMetricsResponse['byVersion'] | undefined)?.length !== 1) return { ...window, ...data };
  const { overall: _overall, ...rest } = data;
  return { ...window, ...rest };
}

/** The global averages a location row is compared with. */
type GlobalAverages = Pick<
  GeographicMetricsResponse['globalAverages'],
  'avgDurationMinutes' | 'avgThroughputBytesPerSec' | 'medianApiLatencyMs'
>;

/** Stand-in when the API sent no averages: NaN equals nothing, so no comparison is dropped for want of them. */
const NO_GLOBAL_AVERAGES: GlobalAverages = { avgDurationMinutes: NaN, avgThroughputBytesPerSec: NaN, medianApiLatencyMs: NaN };

/** The keys of one location row that hold no data, by the backend's own stand-ins (0 where nothing was measured). */
function noDataKeys(row: LocationMetrics, global: GlobalAverages): (keyof LocationMetrics)[] {
  const keys: (keyof LocationMetrics)[] = [];
  if (row.succeeded + row.failed === 0) keys.push('successRate');
  // Durations come from succeeded sessions with a duration only.
  const noDuration = row.avgDurationMinutes === 0;
  if (noDuration) keys.push('avgDurationMinutes', 'medianDurationMinutes', 'p95DurationMinutes');
  if (noDuration || global.avgDurationMinutes === 0) keys.push('durationVsGlobalPct');
  if (row.avgAppCount === 0) keys.push('avgAppCount');
  if (row.minutesPerApp === 0) keys.push('minutesPerApp');
  // 0 also when no location has a minutesPerApp to take the median of.
  if (row.appLoadScore === 0) keys.push('appLoadScore');
  const noThroughput = row.avgThroughputBytesPerSec === 0;
  if (noThroughput) keys.push('avgThroughputBytesPerSec');
  if (noThroughput || global.avgThroughputBytesPerSec === 0) keys.push('throughputVsGlobalPct');
  if (row.apiLatencySessionCount === 0) keys.push('avgApiLatencyMs', 'medianApiLatencyMs');
  if (row.medianApiLatencyMs === 0 || global.medianApiLatencyMs === 0) keys.push('apiLatencyVsGlobalPct');
  if (row.doSessionCount === 0) keys.push('avgDoPercentPeerCaching');
  return keys;
}

function shapeLocation(row: LocationMetrics, global: GlobalAverages): Record<string, unknown> {
  const kept: Record<string, unknown> = { ...row };
  for (const key of noDataKeys(row, global)) delete kept[key];
  return kept;
}

/**
 * get_metrics(metric="geography"): every location row without the figures it has no data for. A list or the global
 * averages the API left out stay out; without the averages the comparisons with them stay as sent.
 */
export function shapeGeography(data: GeographicMetricsResponse): Record<string, unknown> {
  const global = (data.globalAverages as GlobalAverages | undefined) ?? NO_GLOBAL_AVERAGES;
  const shape = (rows: LocationMetrics[] | undefined) => rows?.map((row) => shapeLocation(row, global));
  const locations = shape(data.locations);
  const cloudPcLocations = shape(data.cloudPcLocations);
  return {
    ...data,
    ...(locations ? { locations } : {}),
    ...(cloudPcLocations ? { cloudPcLocations } : {}),
  };
}
