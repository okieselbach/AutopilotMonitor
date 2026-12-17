"use client";

import { useEffect, useId, useRef, useState, type KeyboardEvent, type PointerEvent } from "react";
import type { PeerBenchmarkMonth } from "@/lib/generated/wire-types.generated";
import { SegmentedControl } from "@/components/SegmentedControl";
import {
  availableTrendMetrics,
  monthAxisLabel,
  retentionNote,
  trendAriaLabel,
  trendDisplayValue,
  trendMarks,
  trendMetric,
  trendPositionHeader,
  trendRow,
  trendRowSentence,
  trendScale,
  trendSubtitle,
  trendSummary,
  trendValueText,
  visibleAxisLabels,
  type TrendMetricKey,
  type TrendMetricSpec,
} from "@/lib/peerBenchmarkTrend";
import { InfoIcon } from "./peerBenchmarkVisuals";

/*
 * The chart's colours, per mode, as custom properties on the part's root: "You" is the one
 * highlighted series, the typical organization a gray dashed reference line, the middle half a gray
 * wash. Light and dark were each validated against their card surface (white, #1e293b). Arbitrary
 * values on purpose: the global dark-mode overrides remap utility classes such as bg-gray-100.
 */
const CHART_COLORS = [
  "[--pbt-you:#257de0] dark:[--pbt-you:#338ced]",
  "[--pbt-typical:#6b7280] dark:[--pbt-typical:#94a3b8]",
  "[--pbt-band:rgba(107,114,128,0.12)] dark:[--pbt-band:rgba(148,163,184,0.16)]",
  "[--pbt-grid:#e5e7eb] dark:[--pbt-grid:#334155]",
  "[--pbt-axis:#6b7280] dark:[--pbt-axis:#94a3b8]",
  "[--pbt-ink:#111827] dark:[--pbt-ink:#f1f5f9]",
  "[--pbt-surface:#ffffff] dark:[--pbt-surface:#1e293b]",
  "[--pbt-crosshair:#9ca3af] dark:[--pbt-crosshair:#64748b]",
].join(" ");

const HEIGHT = 252;
const MARGIN_TOP = 14;
/** Two lines of month labels: the current month carries "(so far)" under its name. */
const MARGIN_BOTTOM = 42;
const MARGIN_LEFT = 44;
const MARGIN_RIGHT_BARE = 16;
/** The first and last month sit this far inside the plot, so their markers stay clear of its edges. */
const INSET = 14;
/** Approximate character widths of the axis labels (11 px) and the end label (12 px, semibold). */
const AXIS_CHAR_PX = 6.2;
const END_LABEL_CHAR_PX = 7;
/**
 * Narrower than this, the plot drops the end label (on a phone): the legend and the tooltip still
 * name the line, and a year of markers keeps its spacing.
 */
const MIN_PLOT_WITH_END_LABEL = 180;
const TOOLTIP_WIDTH = 232;
const TOOLTIP_HEIGHT = 118;

type ActiveMonth = { index: number; source: "pointer" | "keyboard" };

/** A 22 × 10 key of the "You" line: the stroke with its marker. */
function YouKey() {
  return (
    <svg width="22" height="10" viewBox="0 0 22 10" aria-hidden="true" className="flex-none">
      <line x1="1" y1="5" x2="21" y2="5" strokeWidth={2} strokeLinecap="round" style={{ stroke: "var(--pbt-you)" }} />
      <circle cx="11" cy="5" r="4" style={{ fill: "var(--pbt-you)" }} />
    </svg>
  );
}

function TypicalKey() {
  return (
    <svg width="22" height="10" viewBox="0 0 22 10" aria-hidden="true" className="flex-none">
      <line x1="1" y1="5" x2="21" y2="5" strokeWidth={1.5} strokeDasharray="6 4" style={{ stroke: "var(--pbt-typical)" }} />
    </svg>
  );
}

function BandKey() {
  return <span aria-hidden="true" className="h-2.5 w-[18px] flex-none rounded-sm" style={{ background: "var(--pbt-band)" }} />;
}

function polyline(points: [number, number][]): string {
  return points.map(([x, y]) => `${x.toFixed(1)},${y.toFixed(1)}`).join(" ");
}

/**
 * The line chart: "You" with markers, the typical organization dashed, the middle half as a band,
 * one y axis. A line never bridges a month without a value. Hover, touch and the arrow keys move a
 * crosshair whose tooltip lists every series of that month.
 */
function TrendChart({ months, spec }: { months: readonly PeerBenchmarkMonth[]; spec: TrendMetricSpec }) {
  const rootRef = useRef<HTMLDivElement>(null);
  const [width, setWidth] = useState(0);
  const [active, setActive] = useState<ActiveMonth | null>(null);

  useEffect(() => {
    const el = rootRef.current;
    if (!el) return;
    const observer = new ResizeObserver((entries) => {
      for (const entry of entries) setWidth(Math.round(entry.contentRect.width));
    });
    observer.observe(el);
    return () => observer.disconnect();
  }, []);

  const n = months.length;
  const key: TrendMetricKey = spec.key;
  const marks = trendMarks(months, key);
  const values = months.flatMap((m) => {
    const metric = trendMetric(m, key);
    if (!metric) return [];
    return [metric.typical, metric.p25, metric.p75, ...(metric.own != null ? [metric.own] : [])].map((v) => trendDisplayValue(key, v));
  });
  const scale = trendScale(values, key === "duration" ? "minutes" : "percent");
  const unit = key === "duration" ? " min" : "%";

  const lastOwn = marks.lastOwnIndex != null ? trendMetric(months[marks.lastOwnIndex], key)?.own : undefined;
  const endLabelText = lastOwn != null ? `You · ${trendValueText(key, lastOwn)}` : null;
  const endLabelRoom = endLabelText ? Math.ceil(endLabelText.length * END_LABEL_CHAR_PX) + 22 : 0;
  const showEndLabel = !!endLabelText && width - MARGIN_LEFT - endLabelRoom >= MIN_PLOT_WITH_END_LABEL;
  const plotRight = width - (showEndLabel ? endLabelRoom : MARGIN_RIGHT_BARE);
  const plotTop = MARGIN_TOP;
  const plotBottom = HEIGHT - MARGIN_BOTTOM;
  const x0 = MARGIN_LEFT + INSET;
  const step = n > 1 ? Math.max(0, plotRight - INSET - x0) / (n - 1) : 0;
  const x = (i: number) => x0 + i * step;
  const y = (display: number) => plotBottom - ((display - scale.min) / (scale.max - scale.min || 1)) * (plotBottom - plotTop);
  const yOf = (value: number) => y(trendDisplayValue(key, value));

  const axisLabels = months.map(monthAxisLabel);
  const shownLabels = visibleAxisLabels(axisLabels.map((l) => l.name), step, AXIS_CHAR_PX);

  const activeIndex = active ? Math.min(active.index, n - 1) : null;
  const activeRow = activeIndex != null ? trendRow(months[activeIndex], spec) : null;
  const activeOwn = activeIndex != null ? trendMetric(months[activeIndex], key)?.own : undefined;
  const tooltipFooter = activeRow ? (activeRow.positionSentence ?? (activeRow.you == null ? "No figure of yours for this month" : null)) : null;

  const indexAt = (event: PointerEvent<SVGSVGElement>) => {
    const left = event.currentTarget.getBoundingClientRect().left;
    const raw = step > 0 ? Math.round((event.clientX - left - x0) / step) : 0;
    return Math.min(n - 1, Math.max(0, raw));
  };

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    const current = activeIndex ?? n - 1;
    const next =
      event.key === "ArrowLeft" ? Math.max(0, current - 1)
        : event.key === "ArrowRight" ? Math.min(n - 1, current + 1)
          : event.key === "Home" ? 0
            : event.key === "End" ? n - 1
              : null;
    if (event.key === "Escape") {
      setActive(null);
      return;
    }
    if (next == null) return;
    event.preventDefault();
    setActive({ index: next, source: "keyboard" });
  };

  let tooltip: { left: number; top: number } | null = null;
  if (activeIndex != null && width > 0) {
    const ax = x(activeIndex);
    let left = ax + 14;
    // Beside the crosshair, inside the plot: the end label stays readable.
    if (left + TOOLTIP_WIDTH > Math.max(plotRight, TOOLTIP_WIDTH)) left = Math.max(0, ax - 14 - TOOLTIP_WIDTH);
    const anchorY = activeOwn != null ? yOf(activeOwn) : plotTop;
    const below = anchorY < (plotTop + plotBottom) / 2;
    const top = below ? anchorY + 14 : anchorY - 14 - TOOLTIP_HEIGHT;
    tooltip = { left, top: Math.min(HEIGHT - TOOLTIP_HEIGHT, Math.max(0, top)) };
  }

  return (
    <>
      <div
        ref={rootRef}
        role="img"
        aria-label={trendAriaLabel(months, spec)}
        tabIndex={0}
        onKeyDown={onKeyDown}
        onFocus={() => setActive((a) => a ?? { index: n - 1, source: "keyboard" })}
        onBlur={() => setActive(null)}
        className="relative mt-3 rounded-md outline-none focus-visible:ring-2 focus-visible:ring-green-500"
        style={{ height: HEIGHT }}
      >
        {width > 0 && (
          <svg
            width={width}
            height={HEIGHT}
            aria-hidden="true"
            className="block touch-pan-y select-none"
            onPointerMove={(e) => setActive({ index: indexAt(e), source: "pointer" })}
            onPointerDown={(e) => setActive({ index: indexAt(e), source: "pointer" })}
            onPointerLeave={(e) => {
              if (e.pointerType !== "touch") setActive((a) => (a?.source === "pointer" ? null : a));
            }}
          >
            {scale.ticks.map((t, i) => (
              <g key={t}>
                <line x1={MARGIN_LEFT} x2={plotRight} y1={y(t)} y2={y(t)} strokeWidth={1} style={{ stroke: "var(--pbt-grid)" }} />
                <text
                  x={MARGIN_LEFT - 8}
                  y={y(t) + 4}
                  textAnchor="end"
                  fontSize={11}
                  style={{ fill: "var(--pbt-axis)", fontVariantNumeric: "tabular-nums" }}
                >
                  {i === scale.ticks.length - 1 ? `${t}${unit}` : t}
                </text>
              </g>
            ))}

            {marks.metricRuns.map((run) => {
              const metricAt = (i: number) => trendMetric(months[i], key)!;
              if (run.length === 1) {
                const i = run[0];
                const m = metricAt(i);
                return (
                  <g key={`band-${i}`}>
                    <rect x={x(i) - 4} width={8} y={yOf(Math.max(m.p25, m.p75))} height={Math.abs(yOf(m.p25) - yOf(m.p75))} style={{ fill: "var(--pbt-band)" }} />
                    <line x1={x(i) - 6} x2={x(i) + 6} y1={yOf(m.typical)} y2={yOf(m.typical)} strokeWidth={1.5} style={{ stroke: "var(--pbt-typical)" }} />
                  </g>
                );
              }
              const upper = run.map((i): [number, number] => [x(i), yOf(Math.max(metricAt(i).p25, metricAt(i).p75))]);
              const lower = [...run].reverse().map((i): [number, number] => [x(i), yOf(Math.min(metricAt(i).p25, metricAt(i).p75))]);
              return (
                <g key={`band-${run[0]}`}>
                  <polygon points={polyline([...upper, ...lower])} style={{ fill: "var(--pbt-band)" }} />
                  <polyline
                    points={polyline(run.map((i) => [x(i), yOf(metricAt(i).typical)]))}
                    fill="none"
                    strokeWidth={1.5}
                    strokeDasharray="6 4"
                    strokeLinecap="round"
                    strokeLinejoin="round"
                    style={{ stroke: "var(--pbt-typical)" }}
                  />
                </g>
              );
            })}

            {activeIndex != null && (
              <line x1={x(activeIndex)} x2={x(activeIndex)} y1={plotTop} y2={plotBottom} strokeWidth={1} style={{ stroke: "var(--pbt-crosshair)" }} />
            )}

            {marks.ownRuns.map((run) =>
              run.length > 1 ? (
                <polyline
                  key={`own-${run[0]}`}
                  points={polyline(run.map((i) => [x(i), yOf(trendMetric(months[i], key)!.own!)]))}
                  fill="none"
                  strokeWidth={2}
                  strokeLinecap="round"
                  strokeLinejoin="round"
                  style={{ stroke: "var(--pbt-you)" }}
                />
              ) : null,
            )}
            {marks.ownRuns.flat().map((i) => {
              const cx = x(i);
              const cy = yOf(trendMetric(months[i], key)!.own!);
              const r = i === activeIndex ? 5 : 4;
              return months[i].soFar ? (
                <circle key={`mark-${i}`} cx={cx} cy={cy} r={r} strokeWidth={2} style={{ fill: "var(--pbt-surface)", stroke: "var(--pbt-you)" }} />
              ) : (
                <g key={`mark-${i}`}>
                  <circle cx={cx} cy={cy} r={r + 2} style={{ fill: "var(--pbt-surface)" }} />
                  <circle cx={cx} cy={cy} r={r} style={{ fill: "var(--pbt-you)" }} />
                </g>
              );
            })}

            {showEndLabel && marks.lastOwnIndex != null && lastOwn != null && (
              <text x={x(marks.lastOwnIndex) + 12} y={yOf(lastOwn) + 4} fontSize={12} fontWeight={600} style={{ fill: "var(--pbt-ink)" }}>
                {endLabelText}
              </text>
            )}

            {axisLabels.map((label, i) =>
              shownLabels[i] ? (
                <text key={months[i].month} x={x(i)} y={plotBottom + 19} textAnchor="middle" fontSize={11} style={{ fill: "var(--pbt-axis)" }}>
                  {label.name}
                  {label.note && (
                    <tspan x={x(i)} dy={13}>
                      {label.note}
                    </tspan>
                  )}
                </text>
              ) : null,
            )}
          </svg>
        )}

        {activeRow && tooltip && (
          <div
            aria-hidden="true"
            className="pointer-events-none absolute z-10 rounded-lg border border-gray-200 bg-white px-3 py-2.5 text-xs leading-[18px] text-gray-700 shadow-lg"
            style={{ left: tooltip.left, top: tooltip.top, width: TOOLTIP_WIDTH }}
          >
            <div className="font-semibold text-gray-900">{activeRow.label}</div>
            <div className="mt-1 flex items-center justify-between gap-2">
              <span className="inline-flex items-center gap-1.5">
                <YouKey />
                You
              </span>
              <strong className="font-semibold text-gray-900">{activeRow.you ?? "—"}</strong>
            </div>
            <div className="flex items-center justify-between gap-2">
              <span className="inline-flex items-center gap-1.5">
                <TypicalKey />
                Typical organization
              </span>
              <strong className="font-semibold text-gray-900">{activeRow.typical}</strong>
            </div>
            <div className="flex items-center justify-between gap-2">
              <span className="inline-flex items-center gap-1.5">
                <BandKey />
                Middle half
              </span>
              <span>{activeRow.middleHalf}</span>
            </div>
            {tooltipFooter && <div className="mt-1 border-t border-gray-100 pt-1">{tooltipFooter}</div>}
          </div>
        )}
      </div>
      <p className="sr-only" aria-live="polite">
        {active?.source === "keyboard" && activeRow ? trendRowSentence(activeRow) : ""}
      </p>
    </>
  );
}

function TrendTable({ id, months, spec }: { id: string; months: readonly PeerBenchmarkMonth[]; spec: TrendMetricSpec }) {
  const rows = months.flatMap((m) => {
    const row = trendRow(m, spec);
    return row ? [row] : [];
  });
  const missing = (
    <>
      <span aria-hidden="true">—</span>
      <span className="sr-only">No figure</span>
    </>
  );
  return (
    <div id={id} className="mt-2.5 overflow-x-auto">
      <table className="w-full min-w-[560px] text-sm">
        <thead>
          <tr className="border-b border-gray-200 text-left text-xs text-gray-500">
            <th scope="col" className="w-[30%] py-2 pr-4 font-medium">Month</th>
            <th scope="col" className="w-[12%] py-2 pr-4 text-right font-medium">You</th>
            <th scope="col" className="w-[18%] py-2 pr-4 text-right font-medium">Typical organization</th>
            <th scope="col" className="w-[16%] py-2 pr-4 text-right font-medium">Middle half</th>
            <th scope="col" className="w-[24%] py-2 text-right font-medium">{trendPositionHeader(spec.direction)}</th>
          </tr>
        </thead>
        <tbody className="tabular-nums">
          {rows.map((row) => (
            <tr key={row.label} className="border-b border-gray-100 last:border-b-0">
              <th scope="row" className="py-2 pr-4 text-left font-normal text-gray-700">{row.label}</th>
              <td className="whitespace-nowrap py-2 pr-4 text-right font-semibold text-gray-900">{row.you ?? missing}</td>
              <td className="whitespace-nowrap py-2 pr-4 text-right text-gray-700">{row.typical}</td>
              <td className="whitespace-nowrap py-2 pr-4 text-right text-gray-700">{row.middleHalf}</td>
              <td className="whitespace-nowrap py-2 text-right text-gray-700">{row.position ?? missing}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

/**
 * Pro: "Over the months" — per month the organization's figure next to the typical organization
 * and the middle half of the other organizations, as a chart with a table view. The caller renders
 * it only for a group with at least two months.
 */
export default function PeerBenchmarkTrend({
  months,
  windowDays,
  viewOnly,
  retentionDays,
  computedAtUtc,
}: {
  months: readonly PeerBenchmarkMonth[];
  windowDays: number;
  viewOnly: boolean;
  retentionDays?: number;
  computedAtUtc?: string;
}) {
  const [metricKey, setMetricKey] = useState<TrendMetricKey>("duration");
  const [tableOpen, setTableOpen] = useState(false);
  const tableId = useId();
  const metrics = availableTrendMetrics(months);
  // A group without first-time-right falls back to the enrollment time; the choice stays for the next group.
  const spec = metrics.find((m) => m.key === metricKey) ?? metrics[0];
  const summary = trendSummary(months, spec);
  const note = retentionNote(months, retentionDays, computedAtUtc);

  return (
    <div className={`mt-4 ${CHART_COLORS}`}>
      <div className="flex flex-wrap items-center justify-between gap-3">
        <h3 className="text-sm font-semibold text-gray-700">
          Over the months{" "}
          <span className="ml-1 text-xs font-normal text-gray-500">{trendSubtitle(windowDays, viewOnly)}</span>
        </h3>
        <SegmentedControl
          className="flex-wrap"
          options={metrics.map((m) => ({ value: m.key, label: m.label }))}
          value={spec.key}
          onChange={setMetricKey}
        />
      </div>
      {summary && <p className="mt-2 text-[13px] text-gray-700">{summary}</p>}

      <TrendChart months={months} spec={spec} />

      <div className="mt-1.5 flex flex-wrap items-center justify-between gap-x-3 gap-y-1">
        <div className="flex flex-wrap items-center gap-x-[18px] gap-y-1 text-xs text-gray-600">
          <span className="inline-flex items-center gap-1.5">
            <YouKey />
            You
          </span>
          <span className="inline-flex items-center gap-1.5">
            <TypicalKey />
            Typical organization
          </span>
          <span className="inline-flex items-center gap-1.5">
            <BandKey />
            Middle half of organizations
          </span>
        </div>
        <button
          type="button"
          aria-expanded={tableOpen}
          aria-controls={tableId}
          onClick={() => setTableOpen((v) => !v)}
          className="py-1 text-xs font-medium text-green-700 hover:underline"
        >
          {tableOpen ? "Hide table" : "Show as table"}{" "}
          <span aria-hidden="true">{tableOpen ? "▴" : "▾"}</span>
        </button>
      </div>
      {tableOpen && <TrendTable id={tableId} months={months} spec={spec} />}

      {note && (
        <div className="mt-3 flex items-start gap-2 text-[13px] text-gray-600">
          <InfoIcon className="mt-px h-4 w-4 flex-none text-gray-500" />
          <span className="min-w-0 flex-1">{note}</span>
        </div>
      )}
    </div>
  );
}
