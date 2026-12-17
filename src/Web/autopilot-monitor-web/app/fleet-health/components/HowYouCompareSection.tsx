"use client";

import React, { useState } from "react";
import type { PeerBenchmarkMetric, PeerBenchmarkResponse } from "@/lib/generated/wire-types.generated";
import type { PeerBenchmarkState } from "@/hooks/usePeerBenchmark";
import { peerBenchmarkGroupLabel } from "@/lib/enrollmentClass";
import {
  emptyState,
  footerText,
  formatPeerMinutes,
  formatPeerPercent,
  hasBothJoinTypes,
  HOW_YOU_COMPARE_ANCHOR,
  introSentence,
  middleHalfText,
  notComparedLine,
  positionSentence,
  smallGroupNote,
  tileAssessment,
} from "@/lib/peerBenchmark";
import { formatShortDateTime } from "@/lib/formatting";
import { SegmentedControl } from "@/components/SegmentedControl";
import { DocsLink } from "@/components/DocsLink";
import { DOCS_PATHS } from "@/lib/docsPaths";
import { Bar, CardSkeleton } from "@/components/skeletons/PageSkeleton";
import PeerBenchmarkDetails from "./PeerBenchmarkDetails";
import PeerBenchmarkProHint from "./PeerBenchmarkProHint";
import { TIME_ATTRIBUTION_ANCHOR } from "./TimeAttributionSection";
import { AssessmentChip, InfoIcon, PositionBar } from "./peerBenchmarkVisuals";

/** From this many groups the kind selector is a dropdown: a segmented row would wrap. */
const SELECT_FROM_GROUPS = 5;

interface TileSpec {
  label: string;
  metric: PeerBenchmarkMetric;
  direction: "time" | "rate";
  format: (value: number) => string;
  middle: string;
}

function MetricTile({ label, metric, direction, format, middle }: TileSpec) {
  const assessment = tileAssessment(metric.betterThanPct);
  const [low, high] = direction === "time" ? ["slower", "faster"] : ["lower", "higher"];
  return (
    <div className="rounded-lg border border-gray-200 px-4 py-5">
      <div className="text-sm font-medium text-gray-500">{label}</div>
      <div className="mt-1.5 flex flex-wrap items-baseline justify-between gap-x-2 gap-y-1">
        <div>
          <span className="text-3xl font-bold text-gray-900">{format(metric.own)}</span>
          <span className="ml-1.5 text-[13px] text-gray-500">you</span>
        </div>
        <div className="text-[13px] text-gray-600">
          typical <strong className="font-semibold text-gray-900">{format(metric.typical)}</strong>
        </div>
      </div>
      <div className="mt-[18px]">
        <PositionBar betterThanPct={metric.betterThanPct} assessment={assessment} title={`Middle half of organizations: ${middle}`} />
      </div>
      <div className="mt-2 flex justify-between gap-2 text-xs text-gray-500">
        <span>{low}</span>
        <span className="text-center">middle half: {middle}</span>
        <span>{high}</span>
      </div>
      <div className="mt-3.5 flex flex-wrap items-center gap-x-1.5 gap-y-1">
        <AssessmentChip assessment={assessment} />
        <span className="text-[13px] text-gray-700">{positionSentence(direction, metric.betterThanPct)}</span>
      </div>
    </div>
  );
}

function SectionCard({ children }: { children: React.ReactNode }) {
  return (
    <section id={HOW_YOU_COMPARE_ANCHOR} aria-labelledby={`${HOW_YOU_COMPARE_ANCHOR}-title`} className="mb-8 scroll-mt-20 rounded-lg bg-white p-6 shadow">
      {children}
    </section>
  );
}

function Title({ subtitle, headerNote }: { subtitle: string; headerNote?: React.ReactNode }) {
  return (
    <h2 id={`${HOW_YOU_COMPARE_ANCHOR}-title`} className="text-lg font-semibold text-gray-900">
      How you compare
      <span className="ml-2 text-xs font-normal text-gray-500">{subtitle}</span>
      {headerNote}
    </h2>
  );
}

/** The quiet line under the comparison: kinds that are not compared and why. */
function NotComparedLine({ text }: { text: string | null }) {
  if (!text) return null;
  return (
    <div className="mt-4 flex items-start gap-2 text-[13px] text-gray-500">
      <InfoIcon className="mt-px h-4 w-4 flex-none" />
      <span className="min-w-0 flex-1">{text}</span>
    </div>
  );
}

function EmptyStateView({ response, headerNote }: { response: PeerBenchmarkResponse; headerNote?: React.ReactNode }) {
  const empty = emptyState(response);
  if (!empty) return null;
  const rest = notComparedLine(response, empty.kind === "virtual_machines_only" ? undefined : empty.entry);
  if (empty.kind === "too_few_organizations") {
    return (
      <SectionCard>
        <Title subtitle={`with other organizations · last ${empty.entry.windowDays} days`} headerNote={headerNote} />
        <div className="mt-5 flex flex-col items-start rounded-lg border border-dashed border-gray-300 p-6">
          <svg className="h-10 w-10 text-gray-400" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={1.5} strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
            <path d="M9 19v-6a2 2 0 00-2-2H5a2 2 0 00-2 2v6a2 2 0 002 2h2a2 2 0 002-2zm0 0V9a2 2 0 012-2h2a2 2 0 012 2v10m-6 0a2 2 0 002 2h2a2 2 0 002-2m0 0V5a2 2 0 012-2h2a2 2 0 012 2v14a2 2 0 01-2 2h-2a2 2 0 01-2-2z" />
          </svg>
          <div className="mt-3 text-[15px] font-semibold text-gray-900">{empty.title}</div>
          <p className="mt-1 max-w-[820px] text-sm text-gray-600">{empty.text}</p>
          <p className="mt-2 text-sm text-gray-600">
            Your own figures are in{" "}
            <a href={`#${TIME_ATTRIBUTION_ANCHOR}`} className="font-medium text-green-700 hover:underline">
              Time attribution
            </a>
            .
          </p>
        </div>
        <NotComparedLine text={rest} />
      </SectionCard>
    );
  }
  return (
    <SectionCard>
      <Title subtitle="with other organizations" headerNote={headerNote} />
      <p className="mt-1.5 text-sm text-gray-600">{empty.text}</p>
      <NotComparedLine text={rest} />
    </SectionCard>
  );
}

/**
 * "How you compare" on Fleet Health: the organization next to the other organizations of the same
 * kind of enrollment. The backend sends only what the caller may see (the details only with Pro)
 * and only figures that at least 10 other organizations carry; the windows are fixed per group, so
 * the page's time range does not apply. Renders nothing while the comparison is off or refused.
 */
export default function HowYouCompareSection({
  state,
  headerNote,
  showUpgrade,
}: {
  state: PeerBenchmarkState;
  /** Rendered after the title, e.g. the "not filtered by group tag" marker. */
  headerNote?: React.ReactNode;
  /** The Community flyout links to the plan page only in the caller's own tenant. */
  showUpgrade: boolean;
}) {
  const [selectedGroup, setSelectedGroup] = useState<string | null>(null);

  if (state.status === "loading") {
    return (
      <div className="mb-8 rounded-lg bg-white p-6 shadow" aria-busy="true" aria-label="Loading comparison">
        <Bar className="h-5 w-56" />
        <Bar className="mt-3 h-3 w-80 max-w-full" />
        <div className="mt-5 grid grid-cols-[repeat(auto-fit,minmax(240px,1fr))] gap-5">
          <CardSkeleton />
          <CardSkeleton />
          <CardSkeleton />
        </div>
      </div>
    );
  }
  if (state.status !== "ready") return null;

  const response = state.data;
  const groups = response.groups ?? [];
  if (groups.length === 0) return <EmptyStateView response={response} headerNote={headerNote} />;

  const group = groups.find(g => g.group === selectedGroup) ?? groups[0];
  const note = smallGroupNote(group);
  const tiles: TileSpec[] = [
    {
      label: "Median enrollment time",
      metric: group.duration,
      direction: "time",
      format: v => formatPeerMinutes(v),
      middle: middleHalfText(group.duration, "minutes"),
    },
    {
      label: "Success rate",
      metric: group.successRate,
      direction: "rate",
      format: v => formatPeerPercent(v),
      middle: middleHalfText(group.successRate, "percent"),
    },
  ];
  if (group.firstTimeRight) {
    tiles.push({
      label: "First-time-right",
      metric: group.firstTimeRight,
      direction: "rate",
      format: v => formatPeerPercent(v),
      middle: middleHalfText(group.firstTimeRight, "percent"),
    });
  }

  return (
    <SectionCard>
      <div className="flex flex-wrap items-center justify-between gap-3">
        <Title subtitle={`with other organizations · last ${group.windowDays} days`} headerNote={headerNote} />
        {groups.length >= SELECT_FROM_GROUPS ? (
          <select
            value={group.group}
            onChange={e => setSelectedGroup(e.target.value)}
            aria-label="Kind of enrollment"
            className="max-w-full rounded-md border border-gray-300 bg-white px-2 py-1.5 text-sm text-gray-900"
          >
            {groups.map(g => (
              <option key={g.group} value={g.group}>
                {peerBenchmarkGroupLabel(g.group)}
              </option>
            ))}
          </select>
        ) : groups.length >= 2 ? (
          <SegmentedControl
            className="flex-wrap"
            options={groups.map(g => ({ value: g.group, label: peerBenchmarkGroupLabel(g.group) }))}
            value={group.group}
            onChange={setSelectedGroup}
          />
        ) : null}
      </div>

      <p className="mt-2 text-sm text-gray-600">
        {introSentence(group, hasBothJoinTypes(response, group.group))}{" "}
        <span className="text-gray-500">“Typical” is the median organization: half are faster, half are slower.</span>
      </p>

      {note && (
        <div className="mt-3 flex items-start gap-2.5 rounded-lg border border-blue-200 bg-blue-50 px-3.5 py-2.5 text-sm text-blue-900">
          <InfoIcon className="mt-px h-[18px] w-[18px] flex-none text-blue-600" />
          <span className="min-w-0 flex-1">{note}</span>
        </div>
      )}

      <div className="mt-5 grid grid-cols-[repeat(auto-fit,minmax(240px,1fr))] gap-5">
        {tiles.map(tile => (
          <MetricTile key={tile.label} {...tile} />
        ))}
      </div>

      {group.details ? (
        <PeerBenchmarkDetails key={group.group} details={group.details} />
      ) : (
        !response.detailsIncluded && <PeerBenchmarkProHint showUpgrade={showUpgrade} />
      )}

      <NotComparedLine text={notComparedLine(response)} />

      <div className="mt-6 flex flex-wrap items-start justify-between gap-3 border-t border-gray-200 pt-4 text-xs text-gray-500">
        <p
          className="max-w-[820px]"
          title={response.computedAtUtc ? `Last computed ${formatShortDateTime(response.computedAtUtc)}` : undefined}
        >
          {footerText(group)}
        </p>
        <DocsLink path={DOCS_PATHS.fleetHealthHowYouCompare} label="How comparisons work" />
      </div>
    </SectionCard>
  );
}
