import type { PeerBenchmarkMonth, PeerBenchmarkTrendMetric } from "@/lib/generated/wire-types.generated";
import { formatPeerMinutes, formatPeerPercent, joinNames, middleHalfText, positionPercentText, positionSentence } from "@/lib/peerBenchmark";

/**
 * Presentation logic of "Over the months" (Pro) in "How you compare": per comparison group and
 * month, the organization's own figure next to the typical organization and the middle half. A
 * finished month is the comparison as it stood at that month's end; the month marked `soFar` is
 * today's comparison, the same figures as the tiles. The backend decides every number; this module
 * picks the words, the scale and which marks are drawn.
 */

// ── Metrics ─────────────────────────────────────────────────

export type TrendMetricKey = "duration" | "successRate" | "firstTimeRight";

export interface TrendMetricSpec {
  key: TrendMetricKey;
  /** The metric switch. */
  label: string;
  /** The chart's name: "Median enrollment time per month, …". */
  title: string;
  /** A shorter time is better, a higher rate is better. */
  direction: "time" | "rate";
}

const TREND_METRICS: readonly TrendMetricSpec[] = [
  { key: "duration", label: "Enrollment time", title: "Median enrollment time", direction: "time" },
  { key: "successRate", label: "Success rate", title: "Success rate", direction: "rate" },
  { key: "firstTimeRight", label: "First-time-right", title: "First-time-right", direction: "rate" },
];

/** Months a group needs before "Over the months" appears: one point is no development. */
const MIN_TREND_MONTHS = 2;

/** A data retention from this many days keeps every month the trend can show. */
const FULL_YEAR_RETENTION_DAYS = 365;

const DAY_MS = 86_400_000;

export function hasTrend(months: readonly PeerBenchmarkMonth[] | undefined): boolean {
  return (months ?? []).length >= MIN_TREND_MONTHS;
}

export function trendMetric(month: PeerBenchmarkMonth, key: TrendMetricKey): PeerBenchmarkTrendMetric | undefined {
  return month[key];
}

/** The metrics the switch offers: first-time-right only when at least two months carry it. */
export function availableTrendMetrics(months: readonly PeerBenchmarkMonth[]): TrendMetricSpec[] {
  const firstTimeRightMonths = months.filter((m) => m.firstTimeRight).length;
  return TREND_METRICS.filter((spec) => spec.key !== "firstTimeRight" || firstTimeRightMonths >= MIN_TREND_MONTHS);
}

/** The words after "Over the months:" on the Pro line: "enrollment time, success rate, first-time-right". */
export function trendLineItems(months: readonly PeerBenchmarkMonth[]): string {
  return availableTrendMetrics(months).map((spec) => spec.label.toLowerCase()).join(", ");
}

/**
 * The line that opens the part (the Pro line above it already carries its name): each point is the
 * group's window up to its month's end, so a 60-day group's month also holds the month before. A
 * view-only organization's window is its own rule, not its peers', so its line names none (as the
 * section subtitle).
 */
export function trendPointNote(windowDays: number, viewOnly: boolean): string {
  return viewOnly
    ? "Each point shows the comparison as it stood at its month's end."
    : `Each point covers the ${windowDays} days up to its month's end.`;
}

// ── Values and months ───────────────────────────────────────

/** The value in the chart's unit: minutes for the enrollment time, percent for the rates. */
export function trendDisplayValue(key: TrendMetricKey, value: number): number {
  return key === "duration" ? value / 60 : value;
}

/** "31 min" or "97.1%", as the tiles show them. */
export function trendValueText(key: TrendMetricKey, value: number): string {
  return key === "duration" ? formatPeerMinutes(value) : formatPeerPercent(value);
}

const MONTH_LONG = new Intl.DateTimeFormat("en-US", { month: "long", timeZone: "UTC" });
const MONTH_SHORT = new Intl.DateTimeFormat("en-US", { month: "short", timeZone: "UTC" });

/** The first instant of a "yyyy-MM" month in UTC, or with `later` that of a month after it. */
function monthStartUtc(month: string, later = 0): number {
  const [year, monthNumber] = month.split("-").map(Number);
  return Date.UTC(year, monthNumber - 1 + later, 1);
}

/** A month's end: the first instant of the next month, the moment its comparison stood at. */
const monthEndUtc = (month: string) => monthStartUtc(month, 1);

/** "October 2026". */
function monthName(month: string): string {
  const start = monthStartUtc(month);
  return `${MONTH_LONG.format(start)} ${new Date(start).getUTCFullYear()}`;
}

const SO_FAR = "(so far)";

export interface AxisLabel {
  /** "Oct". */
  name: string;
  /** "(so far)" for the current month, on a second line: its label is then no wider than the others. */
  note: string | null;
}

/** Under the chart: "Oct", the current month "Dec" over "(so far)". */
export function monthAxisLabel(month: PeerBenchmarkMonth): AxisLabel {
  return { name: MONTH_SHORT.format(monthStartUtc(month.month)), note: month.soFar ? SO_FAR : null };
}

/** In the table and the tooltip: "October 2026", the current month "December 2026 (so far)". */
export function monthLongLabel(month: PeerBenchmarkMonth): string {
  const name = monthName(month.month);
  return month.soFar ? `${name} ${SO_FAR}` : name;
}

/** The position column: "Faster than … of organizations" for the time, "Higher than …" for the rates. */
export function trendPositionHeader(direction: TrendMetricSpec["direction"]): string {
  return `${direction === "time" ? "Faster" : "Higher"} than … of organizations`;
}

export interface TrendRow {
  label: string;
  /** Null when the month has no figure of the organization. */
  you: string | null;
  typical: string;
  middleHalf: string;
  /** "35%"; null without an own position. */
  position: string | null;
  /** "Faster than 35% of organizations"; null without an own position. */
  positionSentence: string | null;
}

/** One month as the table row and the tooltip show it; null when the month lacks the metric. */
export function trendRow(month: PeerBenchmarkMonth, spec: TrendMetricSpec): TrendRow | null {
  const metric = trendMetric(month, spec.key);
  if (!metric) return null;
  const own = metric.own;
  const position = own != null ? metric.betterThanPct : undefined;
  return {
    label: monthLongLabel(month),
    you: own != null ? trendValueText(spec.key, own) : null,
    typical: trendValueText(spec.key, metric.typical),
    middleHalf: middleHalfText(metric, spec.key === "duration" ? "minutes" : "percent"),
    position: position != null ? positionPercentText(position) : null,
    positionSentence: position != null ? positionSentence(spec.direction, position) : null,
  };
}

/** The tooltip as one sentence: what a screen reader hears while the arrow keys move through the months. */
export function trendRowSentence(row: TrendRow): string {
  const you = row.you != null ? `you ${row.you}` : "no figure of yours";
  const position = row.positionSentence ? ` ${row.positionSentence}.` : "";
  return `${row.label}: ${you}, typical organization ${row.typical}, middle half ${row.middleHalf}.${position}`;
}

// ── Sentences ───────────────────────────────────────────────

const lowerFirst = (s: string) => s.charAt(0).toLowerCase() + s.slice(1);
const OF_ORGANIZATIONS = " of organizations";

/** "from faster than 30% to faster than 65% of organizations", or null without both positions. */
function positionChange(direction: TrendMetricSpec["direction"], from: number | undefined, to: number | undefined): string | null {
  if (from == null || to == null) return null;
  const a = lowerFirst(positionSentence(direction, from));
  const b = lowerFirst(positionSentence(direction, to));
  if (a === b) return `still ${b}`;
  const sameWord = a.split(" ")[0] === b.split(" ")[0];
  return sameWord && a.endsWith(OF_ORGANIZATIONS) && b.endsWith(OF_ORGANIZATIONS)
    ? `from ${a.slice(0, -OF_ORGANIZATIONS.length)} to ${b}`
    : `from ${a} to ${b}`;
}

/** "from 37 to 22 min" or "from 93.1% to 97.4%"; "unchanged at 27 min" when both show the same. */
function valueChange(key: TrendMetricKey, from: number, to: number): string {
  const a = trendValueText(key, from);
  const b = trendValueText(key, to);
  if (a === b) return `unchanged at ${b}`;
  return key === "duration" ? `from ${a.replace(/ min$/, "")} to ${b}` : `from ${a} to ${b}`;
}

/** Months with an own figure of the metric, oldest first. */
function ownMonths(months: readonly PeerBenchmarkMonth[], key: TrendMetricKey): PeerBenchmarkMonth[] {
  return months.filter((m) => trendMetric(m, key)?.own != null);
}

/** Own figures a development sentence needs: with two, the chart already says it all. */
const MIN_SUMMARY_MONTHS = 3;

/**
 * The development in one sentence, first against latest month with an own figure: "Since November
 * 2026: from 37 to 22 min, and from faster than 30% to faster than 65% of organizations." Null below
 * three months with an own figure.
 */
export function trendSummary(months: readonly PeerBenchmarkMonth[], spec: TrendMetricSpec): string | null {
  const own = ownMonths(months, spec.key);
  if (own.length < MIN_SUMMARY_MONTHS) return null;
  const first = trendMetric(own[0], spec.key)!;
  const last = trendMetric(own[own.length - 1], spec.key)!;
  const value = valueChange(spec.key, first.own!, last.own!);
  const position = positionChange(spec.direction, first.betterThanPct, last.betterThanPct);
  return `Since ${monthName(own[0].month)}: ${value}${position ? `, and ${position}` : ""}.`;
}

/** Up to four values one by one ("41, 37, 34 and 31 min"), more as their first and last ("from 37 to 22 min"). */
function seriesText(key: TrendMetricKey, values: number[]): string {
  if (key === "duration") {
    const minutes = values.map((v) => String(Math.round(Math.max(0, v) / 60)));
    return values.length <= 4 ? `${joinNames(minutes)} min` : `from ${minutes[0]} to ${minutes[minutes.length - 1]} min`;
  }
  const rates = values.map((v) => formatPeerPercent(v));
  return values.length <= 4 ? joinNames(rates) : `from ${rates[0]} to ${rates[rates.length - 1]}`;
}

/**
 * The chart's accessible name, the series in words: "Median enrollment time per month, October 2026
 * to January 2027 so far: you 41, 37, 34 and 31 min; typical organization 28, 27, 27 and 27 min."
 */
export function trendAriaLabel(months: readonly PeerBenchmarkMonth[], spec: TrendMetricSpec): string {
  const first = months[0];
  const last = months[months.length - 1];
  const range = `${monthName(first.month)} to ${monthName(last.month)}${last.soFar ? " so far" : ""}`;
  const withMetric = months.filter((m) => trendMetric(m, spec.key));
  const own = ownMonths(months, spec.key);
  const ownValues = own.map((m) => trendMetric(m, spec.key)!.own!);

  let you: string;
  if (own.length === 0) {
    you = "no figures of yours";
  } else if (own.length === withMetric.length) {
    you = `you ${seriesText(spec.key, ownValues)}`;
  } else {
    const firstOwn = months.indexOf(own[0]);
    const contiguousToEnd = months.slice(firstOwn).every((m) => trendMetric(m, spec.key)?.own != null);
    you = contiguousToEnd
      ? `you from ${MONTH_LONG.format(monthStartUtc(own[0].month))} only: ${seriesText(spec.key, ownValues)}`
      : `you in ${own.length} of ${withMetric.length} months: ${seriesText(spec.key, ownValues)}`;
  }
  const typical = `typical organization ${seriesText(spec.key, withMetric.map((m) => trendMetric(m, spec.key)!.typical))}`;
  return `${spec.title} per month, ${range}: ${you}; ${typical}.`;
}

/**
 * The note under the chart when the organization's data retention keeps fewer than 365 days and
 * the chart is missing own months for that reason. The own values of a month go with the data of
 * its end, so a month without any own figure counts when it ended before the oldest day the
 * retention keeps (as of the daily run); a later month without one had too few enrollments. Null
 * otherwise; a retention of 0 keeps everything.
 */
export function retentionNote(months: readonly PeerBenchmarkMonth[], retentionDays: number | undefined, computedAtUtc: string | undefined): string | null {
  if (!retentionDays || retentionDays <= 0 || retentionDays >= FULL_YEAR_RETENTION_DAYS || !computedAtUtc) return null;
  const oldestKept = Date.parse(computedAtUtc) - retentionDays * DAY_MS;
  if (!Number.isFinite(oldestKept)) return null;
  const noOwnFigure = (m: PeerBenchmarkMonth) => m.duration.own == null && m.successRate.own == null && m.firstTimeRight?.own == null;
  if (!months.some((m) => noOwnFigure(m) && monthEndUtc(m.month) < oldestKept)) return null;
  return `Your own months go back ${retentionDays} days, your data retention. Keep up to ${FULL_YEAR_RETENTION_DAYS} days under Configuration → Maintenance → Data Management to see a full year.`;
}

// ── What the chart draws ────────────────────────────────────

/** Runs of consecutive indexes where `present` holds: a line never bridges a month without a value. */
export function trendRuns(present: readonly boolean[]): number[][] {
  const runs: number[][] = [];
  let current: number[] = [];
  present.forEach((p, i) => {
    if (p) {
      current.push(i);
    } else if (current.length > 0) {
      runs.push(current);
      current = [];
    }
  });
  if (current.length > 0) runs.push(current);
  return runs;
}

export interface TrendMarks {
  /** Runs of months with an own figure: one line each, markers on every month. */
  ownRuns: number[][];
  /** Runs of months with the metric: the typical line and the middle-half band. */
  metricRuns: number[][];
  /** The month the end label "You · 31 min" sits at, or null without any own figure. */
  lastOwnIndex: number | null;
}

export function trendMarks(months: readonly PeerBenchmarkMonth[], key: TrendMetricKey): TrendMarks {
  const own = months.map((m) => trendMetric(m, key)?.own != null);
  const ownRuns = trendRuns(own);
  const lastRun = ownRuns[ownRuns.length - 1];
  return {
    ownRuns,
    metricRuns: trendRuns(months.map((m) => !!trendMetric(m, key))),
    lastOwnIndex: lastRun ? lastRun[lastRun.length - 1] : null,
  };
}

/** Steps of the y axis per unit, chosen so it carries at most six ticks. */
const MINUTE_STEPS = [1, 2, 5, 10, 15, 20, 30, 60, 120, 240];
const PERCENT_STEPS = [1, 2, 5, 10, 20, 25];

export interface TrendScale {
  min: number;
  max: number;
  ticks: number[];
}

/**
 * The y axis in the chart's unit. Minutes start at 0; rates start at the step below their lowest
 * value, so a success rate between 88 and 98% does not sit in a flat line at the top, and stop at 100%.
 */
export function trendScale(values: readonly number[], unit: "minutes" | "percent"): TrendScale {
  const finite = values.filter((v) => Number.isFinite(v));
  const ticks = (min: number, max: number, step: number) =>
    Array.from({ length: Math.round((max - min) / step) + 1 }, (_, i) => min + i * step);
  if (unit === "minutes") {
    const high = Math.max(1, ...finite);
    const step = MINUTE_STEPS.find((s) => high / s <= 5) ?? MINUTE_STEPS[MINUTE_STEPS.length - 1];
    const max = Math.ceil(high / step) * step;
    return { min: 0, max, ticks: ticks(0, max, step) };
  }
  const low = Math.min(100, ...finite);
  const high = Math.max(0, ...finite);
  const step = PERCENT_STEPS.find((s) => Math.max(1, high - low) / s <= 4) ?? PERCENT_STEPS[PERCENT_STEPS.length - 1];
  let min = Math.max(0, Math.floor(low / step) * step);
  let max = Math.min(100, Math.ceil(high / step) * step);
  if (max - min < step) {
    if (max + step <= 100) max += step;
    else min = Math.max(0, min - step);
  }
  return { min, max, ticks: ticks(min, max, step) };
}

/**
 * Which month labels fit under the chart, `step` px apart: the last one always, the others from
 * right to left while each keeps `gap` px from the label shown after it. `charWidth` approximates
 * the width of one character.
 */
export function visibleAxisLabels(labels: readonly string[], step: number, charWidth: number, gap = 8): boolean[] {
  const shown = labels.map(() => false);
  if (labels.length === 0) return shown;
  let next = labels.length - 1;
  shown[next] = true;
  for (let i = labels.length - 2; i >= 0; i--) {
    const needed = ((labels[next].length + labels[i].length) * charWidth) / 2 + gap;
    if ((next - i) * step >= needed) {
      shown[i] = true;
      next = i;
    }
  }
  return shown;
}
