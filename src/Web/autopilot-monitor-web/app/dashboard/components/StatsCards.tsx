"use client";

import type { ReactNode } from "react";
import type { Route } from "next";
import Link from "next/link";
import {
  CompactStatPanel,
  StatRowSwitch,
  type CompactStat,
  type StatUnit,
} from "@/components/CompactStatPanel";

export type StatsCardIcon = "activity" | "success" | "duration" | "today" | "failed" | "shield" | "shieldAlert";

const SHIELD = "M12 21.5s7.5-3.6 7.5-9.4V5.4L12 2.5 4.5 5.4v6.7c0 5.8 7.5 9.4 7.5 9.4z";

// Outline glyphs on a 24px grid, one per metric.
const iconShapes: Record<StatsCardIcon, ReactNode> = {
  activity: <polyline points="2 12 6 12 9 4 15 20 18 12 22 12" />,
  success: (
    <>
      <circle cx="12" cy="12" r="9.5" />
      <path d="m8.5 12.2 2.4 2.4 4.6-4.9" />
    </>
  ),
  duration: (
    <>
      <circle cx="12" cy="14" r="8" />
      <path d="M10 2h4" />
      <path d="M12 14l3-3" />
    </>
  ),
  today: (
    <>
      <rect x="3" y="4" width="18" height="18" rx="2" />
      <path d="M8 2v4" />
      <path d="M16 2v4" />
      <path d="M3 10h18" />
    </>
  ),
  failed: (
    <>
      <circle cx="12" cy="12" r="9.5" />
      <path d="m15 9-6 6" />
      <path d="m9 9 6 6" />
    </>
  ),
  shield: <path d={SHIELD} />,
  shieldAlert: (
    <>
      <path d={SHIELD} />
      <path d="M12 8v4.5M12 15.8h.01" />
    </>
  ),
};

/**
 * Columns of the stat panel, shown from 553 px of row width (below, the compact panel takes over). Six
 * cells follow the row's own width (`stats-grid-6` in app/globals.css: three columns, six from 1126 px);
 * five cells (the cross-tenant views) keep the window breakpoint for five columns. The cells share one
 * surface, so the grid has no gap.
 */
function statsGridClassName(count: number): string {
  return count >= 6 ? "stats-grid-6" : "grid grid-cols-2 lg:grid-cols-5";
}

/** One dashboard metric: a cell of the stat panel on a wide row, a cell of the compact panel on a phone. */
export interface StatSpec {
  title: string;
  value: string;
  unit?: StatUnit;
  description: string | readonly string[];
  icon: StatsCardIcon;
  alert?: boolean;
  muted?: boolean;
  href?: Route;
  linkOn?: "title" | "description";
  onClick?: () => void;
  /** The phone cell: a short label and at most one note line. */
  compact: { label: string; note?: string };
}

function compactStat(stat: StatSpec): CompactStat {
  return {
    label: stat.compact.label,
    value: stat.value,
    unit: stat.unit,
    note: stat.compact.note,
    tone: stat.alert ? "red" : stat.muted ? "muted" : "default",
    href: stat.href,
    linkOn: stat.linkOn === "description" ? "note" : "label",
    onClick: stat.onClick,
  };
}

/** The dashboard's stat row: one panel of cells on a wide row, one compact panel on a phone. */
export function StatsRow({ stats, className }: { stats: readonly StatSpec[]; className?: string }) {
  return (
    <StatRowSwitch
      className={className}
      wide={
        <div className="overflow-hidden rounded-lg bg-white shadow">
          <div className={statsGridClassName(stats.length)}>
            {stats.map((stat) => (
              <StatsCard
                key={stat.title}
                title={stat.title}
                value={stat.value}
                unit={stat.unit}
                description={stat.description}
                icon={stat.icon}
                alert={stat.alert}
                muted={stat.muted}
                href={stat.href}
                linkOn={stat.linkOn}
                onClick={stat.onClick}
              />
            ))}
          </div>
        </div>
      }
      compact={<CompactStatPanel stats={stats.map(compactStat)} />}
    />
  );
}

/** The link stretched over the whole cell; the cell is its positioning context. */
const STRETCHED_LINK = "after:absolute after:inset-0 focus:outline-none";

export function StatsCard({
  title,
  value,
  unit,
  description,
  icon,
  alert = false,
  muted = false,
  href,
  linkOn = "title",
  onClick,
}: {
  title: string;
  value: string;
  /** "%" prints at the value's size; any other unit prints small and gray beside it. */
  unit?: StatUnit;
  /** One line, or parts that wrap as whole units, separated by a dot that never starts a line. */
  description: string | readonly string[];
  /** Drawn beside the value only while `alert` is set, so color is never the only signal. */
  icon: StatsCardIcon;
  /** Colors the value red and shows the icon — the only color on the row, reserved for a metric that needs attention. */
  alert?: boolean;
  /** Gray value: the metric is off or not available. */
  muted?: boolean;
  /** Makes the whole cell a link. */
  href?: Route;
  /** "description": the description is the visible call to action (green); otherwise the title carries the link. */
  linkOn?: "title" | "description";
  onClick?: () => void;
}) {
  const linked = !!href;
  const titleLink = linked && linkOn === "title";
  const descriptionLink = linked && linkOn === "description";
  const parts = typeof description === "string" ? [description] : description;

  return (
    <div
      className={`relative min-w-0 px-6 py-4${
        linked
          ? " group transition-colors hover:bg-gray-50 has-[:focus-visible]:ring-2 has-[:focus-visible]:ring-inset has-[:focus-visible]:ring-green-600 motion-reduce:transition-none"
          : ""
      }`}
    >
      <dl className="min-w-0">
        <dt className="flex min-w-0 items-center gap-1 text-xs font-medium uppercase tracking-wider text-gray-500">
          <span
            className={`flex min-w-0 flex-1 items-center gap-1${
              titleLink ? " group-hover:text-gray-900 dark:group-hover:text-gray-100" : ""
            }`}
          >
            {titleLink && href ? (
              <>
                <Link href={href} onClick={onClick} className={`truncate ${STRETCHED_LINK}`}>
                  {title}
                </Link>
                <svg
                  className="h-3.5 w-3.5 shrink-0 -translate-x-1 opacity-0 transition group-hover:translate-x-0 group-hover:opacity-100 group-focus-within:translate-x-0 group-focus-within:opacity-100 motion-reduce:transition-none"
                  fill="none"
                  viewBox="0 0 24 24"
                  stroke="currentColor"
                  strokeWidth={2}
                  strokeLinecap="round"
                  strokeLinejoin="round"
                  aria-hidden="true"
                >
                  <path d="M5 12h14M13 6l6 6-6 6" />
                </svg>
              </>
            ) : (
              <span className="truncate">{title}</span>
            )}
          </span>
        </dt>
        <dd
          className={`mt-1 flex items-center gap-1.5 text-2xl font-semibold tabular-nums ${
            alert ? "text-red-600" : muted ? "text-gray-500" : "text-gray-900"
          }`}
        >
          <span>
            {value}
            {unit === "%" && "%"}
            {unit && unit !== "%" && <span className="ml-1 text-sm font-medium text-gray-500">{unit}</span>}
          </span>
          {alert && (
            <svg
              className="h-[18px] w-[18px] shrink-0"
              fill="none"
              viewBox="0 0 24 24"
              stroke="currentColor"
              strokeWidth={2}
              strokeLinecap="round"
              strokeLinejoin="round"
              aria-hidden="true"
            >
              {iconShapes[icon]}
            </svg>
          )}
        </dd>
      </dl>
      <div className="text-sm text-gray-500">
        {descriptionLink && href ? (
          <Link
            href={href}
            onClick={onClick}
            className={`font-medium text-green-700 hover:text-green-800 dark:text-green-400 ${STRETCHED_LINK}`}
          >
            {parts.join(" · ")}
          </Link>
        ) : parts.length === 1 ? (
          parts[0]
        ) : (
          // Each part wraps as a whole; the dot before a part that starts a line sits in the clipped margin.
          <div className="overflow-hidden">
            <div className="-ml-[15px] flex flex-wrap">
              {parts.map((part, i) => (
                <span key={`${i}-${part}`} className="flex min-w-0">
                  <span aria-hidden="true" className="w-[15px] shrink-0 text-center">·</span>
                  {i > 0 && <span className="sr-only">, </span>}
                  <span className="min-w-0">{part}</span>
                </span>
              ))}
            </div>
          </div>
        )}
      </div>
    </div>
  );
}
