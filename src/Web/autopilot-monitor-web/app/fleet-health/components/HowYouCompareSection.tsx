"use client";

import React, { useEffect, useEffectEvent, useState } from "react";
import type { PeerBenchmarkMetric, PeerBenchmarkResponse } from "@/lib/generated/wire-types.generated";
import type { PeerBenchmarkState } from "@/hooks/usePeerBenchmark";
import { useCollapsedGroups } from "@/hooks/useCollapsedGroups";
import { useLocationHash } from "@/hooks/useLocationHash";
import { peerBenchmarkGroupLabel } from "@/lib/enrollmentClass";
import {
  emptyState,
  footerText,
  formatPeerMinutes,
  formatPeerPercent,
  hasBothJoinTypes,
  HOW_YOU_COMPARE_ANCHOR,
  introSentence,
  joinTypeNote,
  middleHalfText,
  notComparedLine,
  positionSentence,
  sectionSubtitle,
  smallGroupNote,
  tileAssessment,
  viewOnlyNote,
} from "@/lib/peerBenchmark";
import { hasTrend, trendLineItems } from "@/lib/peerBenchmarkTrend";
import { formatShortDateTime } from "@/lib/formatting";
import { SegmentedControl } from "@/components/SegmentedControl";
import { DocsLink } from "@/components/DocsLink";
import { DOCS_PATHS } from "@/lib/docsPaths";
import { Bar, CardSkeleton } from "@/components/skeletons/PageSkeleton";
import PeerBenchmarkDetails from "./PeerBenchmarkDetails";
import PeerBenchmarkProHint from "./PeerBenchmarkProHint";
import PeerBenchmarkTrend from "./PeerBenchmarkTrend";
import { TIME_ATTRIBUTION_ANCHOR } from "./TimeAttributionSection";
import { AssessmentChip, DisclosureChevron, InfoIcon, PositionBar, ProBadge } from "./peerBenchmarkVisuals";

/** From this many groups the kind selector is a dropdown: a segmented row would wrap. */
const SELECT_FROM_GROUPS = 5;

/** Whether the section is closed is kept per browser; the token is the section's anchor. */
const COLLAPSE_STORAGE_KEY = "fleet-health:collapsed-sections";
const COLLAPSE_SCOPE = "sections";
/**
 * The Pro parts start closed, so this scope inverts the hook's sense: a token in it marks a part the
 * viewer left open. Each part keeps its own state per browser.
 */
const OPEN_PRO_PARTS_SCOPE = "open-pro-parts";

const TITLE_ID = `${HOW_YOU_COMPARE_ANCHOR}-title`;
const BODY_ID = `${HOW_YOU_COMPARE_ANCHOR}-body`;
const MONTHS_ID = `${HOW_YOU_COMPARE_ANCHOR}-months`;
const DETAILS_ID = `${HOW_YOU_COMPARE_ANCHOR}-details`;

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

/** Header content and open state, shared by the comparison and its empty states. */
interface SectionShell {
  headerNote?: React.ReactNode;
  collapsed: boolean;
  onToggle: () => void;
}

/** The section card: its whole header opens and closes it; closed, only the header stays. */
function SectionCard({ subtitle, headerNote, collapsed, onToggle, children }: SectionShell & { subtitle: string; children: React.ReactNode }) {
  return (
    <section id={HOW_YOU_COMPARE_ANCHOR} aria-labelledby={TITLE_ID} className="mb-8 scroll-mt-20 rounded-lg bg-white p-6 shadow">
      <h2 id={TITLE_ID} className="text-lg font-semibold text-gray-900">
        <button
          type="button"
          onClick={onToggle}
          aria-expanded={!collapsed}
          aria-controls={BODY_ID}
          className="flex w-full items-center justify-between gap-3 text-left"
        >
          <span className="min-w-0">
            How you compare
            <span className="ml-2 text-xs font-normal text-gray-500">{subtitle}</span>
            {headerNote}
          </span>
          <DisclosureChevron open={!collapsed} className="h-5 w-5" />
        </button>
      </h2>
      {!collapsed && <div id={BODY_ID}>{children}</div>}
    </section>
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

/** Pro: the line that opens one part. Closed until the viewer opens it; then it stays as they left it. */
function ProPartToggle({ controls, title, items, open, onToggle }: { controls: string; title: string; items: string; open: boolean; onToggle: () => void }) {
  return (
    <button
      type="button"
      onClick={onToggle}
      aria-expanded={open}
      aria-controls={controls}
      className="mt-4 flex items-center gap-2 text-left text-[13px] text-gray-500 hover:text-gray-700"
    >
      <ProBadge />
      <span>
        <span className="font-medium text-gray-700">{title}</span>{" "}
        {items}
      </span>
      <DisclosureChevron open={open} className="h-4 w-4" />
    </button>
  );
}

function EmptyStateView({ response, shell }: { response: PeerBenchmarkResponse; shell: SectionShell }) {
  const empty = emptyState(response);
  if (!empty) return null;
  const rest = notComparedLine(response, empty.kind === "virtual_machines_only" ? undefined : empty.entry);
  if (empty.kind === "too_few_organizations") {
    return (
      <SectionCard subtitle={sectionSubtitle(empty.entry.windowDays, response.viewOnly)} {...shell}>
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
    <SectionCard subtitle="with other organizations" {...shell}>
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
  const sections = useCollapsedGroups(COLLAPSE_STORAGE_KEY);
  const collapsed = sections.collapsed(COLLAPSE_SCOPE).has(HOW_YOU_COMPARE_ANCHOR);
  const openProParts = sections.collapsed(OPEN_PRO_PARTS_SCOPE);
  const monthsOpen = openProParts.has(MONTHS_ID);
  const detailsOpen = openProParts.has(DETAILS_ID);

  // A #how-you-compare link (session page, Time attribution) asks for the comparison, so it opens
  // a section closed earlier. Only the arrival of the link opens it: the fragment stays in the URL,
  // and closing the section again must hold.
  const linked = useLocationHash() === `#${HOW_YOU_COMPARE_ANCHOR}`;
  const openSection = useEffectEvent(() => sections.expand(COLLAPSE_SCOPE, HOW_YOU_COMPARE_ANCHOR));
  useEffect(() => {
    if (linked) openSection();
  }, [linked]);

  if (state.status === "loading") {
    return (
      <div className="mb-8 rounded-lg bg-white p-6 shadow" aria-busy="true" aria-label="Loading comparison">
        <Bar className="h-5 w-56" />
        {!collapsed && (
          <>
            <Bar className="mt-3 h-3 w-80 max-w-full" />
            <div className="mt-5 grid grid-cols-[repeat(auto-fit,minmax(240px,1fr))] gap-5">
              <CardSkeleton />
              <CardSkeleton />
              <CardSkeleton />
            </div>
          </>
        )}
      </div>
    );
  }
  if (state.status !== "ready") return null;

  const shell: SectionShell = {
    headerNote,
    collapsed,
    onToggle: () => sections.toggle(COLLAPSE_SCOPE, HOW_YOU_COMPARE_ANCHOR),
  };
  const response = state.data;
  const groups = response.groups ?? [];
  if (groups.length === 0) return <EmptyStateView response={response} shell={shell} />;

  const group = groups.find(g => g.group === selectedGroup) ?? groups[0];
  const months = group.months ?? [];
  const bothJoinTypes = hasBothJoinTypes(response, group.group);
  const joinNote = joinTypeNote(group, bothJoinTypes);
  const note = smallGroupNote(group);
  const viewOnly = viewOnlyNote(response, group);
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
    <SectionCard subtitle={sectionSubtitle(group.windowDays, response.viewOnly)} {...shell}>
      {groups.length >= 2 && (
        <div className="mt-4 flex">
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
          ) : (
            <SegmentedControl
              className="flex-wrap"
              options={groups.map(g => ({ value: g.group, label: peerBenchmarkGroupLabel(g.group) }))}
              value={group.group}
              onChange={setSelectedGroup}
            />
          )}
        </div>
      )}

      <p className={`${groups.length >= 2 ? "mt-3" : "mt-2"} text-sm text-gray-600`}>
        {introSentence(group)}{" "}
        <span className="text-gray-500">
          {joinNote && `${joinNote} `}“Typical” is the median organization: half are faster, half are slower.
        </span>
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
      {viewOnly && <p className="mt-3 text-xs text-gray-500">{viewOnly}</p>}

      {hasTrend(months) && (
        <>
          <ProPartToggle
            controls={MONTHS_ID}
            title="Over the months:"
            items={trendLineItems(months)}
            open={monthsOpen}
            onToggle={() => sections.toggle(OPEN_PRO_PARTS_SCOPE, MONTHS_ID)}
          />
          {monthsOpen && (
            <div id={MONTHS_ID}>
              <PeerBenchmarkTrend
                months={months}
                windowDays={group.windowDays}
                viewOnly={response.viewOnly}
                retentionDays={response.retentionDays}
                computedAtUtc={response.computedAtUtc}
              />
            </div>
          )}
        </>
      )}

      {group.details ? (
        <>
          <ProPartToggle
            controls={DETAILS_ID}
            title="Where your minutes go:"
            items="segments, what stands out, apps"
            open={detailsOpen}
            onToggle={() => sections.toggle(OPEN_PRO_PARTS_SCOPE, DETAILS_ID)}
          />
          {detailsOpen && (
            <div id={DETAILS_ID}>
              <PeerBenchmarkDetails key={group.group} details={group.details} ownSegments={group.ownSegments} />
            </div>
          )}
        </>
      ) : (
        !response.detailsIncluded && <PeerBenchmarkProHint showUpgrade={showUpgrade} />
      )}

      <NotComparedLine text={notComparedLine(response)} />

      <div className="mt-6 flex flex-wrap items-start justify-between gap-3 border-t border-gray-200 pt-4 text-xs text-gray-500">
        <p
          className="max-w-[820px]"
          title={response.computedAtUtc ? `Last computed ${formatShortDateTime(response.computedAtUtc)}` : undefined}
        >
          {footerText(group, response.viewOnly)}
        </p>
        <DocsLink path={DOCS_PATHS.fleetHealthHowYouCompare} label="How comparisons work" />
      </div>
    </SectionCard>
  );
}
