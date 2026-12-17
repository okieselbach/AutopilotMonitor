"use client";

import { useState } from "react";
import type { PeerBenchmarkDetails as PeerBenchmarkDetailsDto, PeerBenchmarkOwnSegment } from "@/lib/generated/wire-types.generated";
import {
  appRows,
  formatPeerMinutes,
  middleHalfText,
  organizationsText,
  PEER_BENCHMARK_MIN_ORGANIZATIONS,
  positionPercentText,
  realmJoinNote,
  segmentAssessment,
  segmentRows,
  standouts,
  typicalOrganizationText,
  type PeerStandout,
} from "@/lib/peerBenchmark";
import { TIME_ATTRIBUTION_SEGMENTS, timeAttributionSegmentLabel } from "@/components/timeAttributionSegments";
import { AssessmentChip, PositionBar } from "./peerBenchmarkVisuals";
import { TIME_ATTRIBUTION_ANCHOR } from "./TimeAttributionSection";

/** Apps shown before "Show all": the ones most organizations install faster come first. */
const APP_ROWS_COLLAPSED = 8;

const segmentOrder = (key: string) => {
  const i = TIME_ATTRIBUTION_SEGMENTS.findIndex(s => s.key === key);
  return i < 0 ? TIME_ATTRIBUTION_SEGMENTS.length : i;
};

const segmentColor = (key: string) => TIME_ATTRIBUTION_SEGMENTS.find(s => s.key === key)?.color ?? "bg-gray-300";

const plural = (n: number, one: string, many: string) => `${n} ${n === 1 ? one : many}`;

function StandoutText({ item }: { item: PeerStandout }) {
  switch (item.kind) {
    case "gap":
      return (
        <>
          <strong className="font-semibold text-gray-900">{timeAttributionSegmentLabel(item.segmentKey)} is your largest gap:</strong>{" "}
          {formatPeerMinutes(item.own, 1)} against {formatPeerMinutes(item.typical, 1)} at {typicalOrganizationText(item.segmentKey)}.
          {item.blockingApps && (
            <>
              {" "}Your enrollments wait on {plural(item.blockingApps.own, "blocking app", "blocking apps")}; a typical organization
              blocks on {item.blockingApps.typical}.
            </>
          )}
          {item.segmentKey === "esp_apps" && (
            <>
              {" "}
              <a href={`#${TIME_ATTRIBUTION_ANCHOR}`} className="font-medium text-green-700 hover:underline">
                Review blocking apps
              </a>
            </>
          )}
        </>
      );
    case "blocking_apps":
      return (
        <>
          <strong className="font-semibold text-gray-900">
            Your enrollments wait on {plural(item.own, "blocking app", "blocking apps")}
          </strong>{" "}
          — a typical organization blocks on {item.typical}.
        </>
      );
    case "os_update":
      return (
        <>
          <strong className="font-semibold text-gray-900">
            {Math.round(item.own)}% of your enrollments install a Windows quality update during OOBE
          </strong>{" "}
          — at a typical organization it is {Math.round(item.typical)}%. A more recent installation image leaves less to install.
        </>
      );
    case "strength":
      return (
        <>
          <strong className="font-semibold text-gray-900">
            {timeAttributionSegmentLabel(item.segmentKey)} is shorter than at most {organizationsText(item.segmentKey)}:
          </strong>{" "}
          {formatPeerMinutes(item.own, 1)} against {formatPeerMinutes(item.typical, 1)}.
        </>
      );
  }
}

const STANDOUT_DOTS: Record<PeerStandout["kind"], string> = {
  gap: "bg-red-600",
  blocking_apps: "bg-amber-500",
  os_update: "bg-amber-500",
  strength: "bg-green-600",
};

/** Pro: where the time differs, what stands out, and the apps next to other organizations. */
export default function PeerBenchmarkDetails({ details, ownSegments }: { details: PeerBenchmarkDetailsDto; ownSegments: PeerBenchmarkOwnSegment[] }) {
  const [allApps, setAllApps] = useState(false);
  const segments = [...segmentRows(details)].sort((a, b) => segmentOrder(a.segmentKey) - segmentOrder(b.segmentKey));
  const realmJoin = realmJoinNote(details, ownSegments);
  const items = standouts(details);
  const apps = appRows(details);
  const shownApps = allApps ? apps : apps.slice(0, APP_ROWS_COLLAPSED);

  return (
    <>
      {segments.length > 0 && (
        <>
          <h3 className="mt-5 text-sm font-semibold text-gray-700">
            Where your time differs
            <span className="ml-2 text-xs font-normal text-gray-500">
              median per enrollment segment · each segment is compared on its own, so the rows don&apos;t add up to the total
            </span>
          </h3>
          <div className="mt-3 overflow-x-auto">
            <table className="w-full min-w-[640px] text-sm">
              <thead>
                <tr className="border-b border-gray-200 text-left text-xs text-gray-500">
                  <th scope="col" className="w-[22%] py-2 pr-4 font-medium">Segment</th>
                  <th scope="col" className="w-[10%] py-2 pr-4 text-right font-medium">You</th>
                  <th scope="col" className="w-[16%] py-2 pr-4 text-right font-medium">Typical organization</th>
                  <th scope="col" className="w-[36%] py-2 pl-6 pr-4 font-medium">Faster than … of organizations</th>
                  <th scope="col" className="w-[16%] py-2 font-medium">Assessment</th>
                </tr>
              </thead>
              <tbody>
                {segments.map(s => (
                  <tr key={s.segmentKey} className="border-b border-gray-100 last:border-b-0">
                    <th scope="row" className="py-2.5 pr-4 text-left font-normal text-gray-700">
                      <span className="flex items-center gap-2">
                        <span className={`h-2.5 w-2.5 flex-none rounded-sm ${segmentColor(s.segmentKey)}`} />
                        {timeAttributionSegmentLabel(s.segmentKey)}
                      </span>
                    </th>
                    <td className="whitespace-nowrap py-2.5 pr-4 text-right font-semibold text-gray-900">{formatPeerMinutes(s.duration.own, 1)}</td>
                    <td className="whitespace-nowrap py-2.5 pr-4 text-right text-gray-700">{formatPeerMinutes(s.duration.typical, 1)}</td>
                    <td className="py-2.5 pl-6 pr-4">
                      <div className="flex items-center gap-3">
                        <div className="flex-1">
                          <PositionBar
                            size="sm"
                            betterThanPct={s.duration.betterThanPct}
                            assessment={segmentAssessment(s.duration.betterThanPct)}
                            title={`Middle half of organizations: ${middleHalfText(s.duration, "minutes", 1)}`}
                          />
                        </div>
                        <span className="w-10 text-right text-[13px] text-gray-700">{positionPercentText(s.duration.betterThanPct)}</span>
                      </div>
                    </td>
                    <td className="py-2.5">
                      <AssessmentChip assessment={segmentAssessment(s.duration.betterThanPct)} />
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          {realmJoin && <p className="mt-3 text-xs leading-[18px] text-gray-500">{realmJoin}</p>}
        </>
      )}

      <div className="mt-5 rounded-lg border border-gray-200 bg-gray-50 px-5 py-4">
        <div className="flex items-center gap-2 text-sm font-semibold text-gray-900">
          <svg className="h-[18px] w-[18px] text-yellow-600" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={1.8} strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
            <path d="M9.663 17h4.673M12 3v1m6.364 1.636l-.707.707M21 12h-1M4 12H3m3.343-5.657l-.707-.707m2.828 9.9a5 5 0 117.072 0l-.548.547A3.374 3.374 0 0014 18.469V19a2 2 0 11-4 0v-.531c0-.895-.356-1.754-.988-2.386l-.548-.547z" />
          </svg>
          What stands out
        </div>
        {items.length === 0 ? (
          <p className="mt-2 text-sm text-gray-600">Nothing stands out against a typical organization.</p>
        ) : (
          <ul className="mt-2.5 flex flex-col gap-2.5">
            {items.map(item => (
              <li key={item.kind} className="flex gap-2.5 text-sm text-gray-700">
                <span className={`mt-1.5 h-2 w-2 flex-none rounded-full ${STANDOUT_DOTS[item.kind]}`} />
                <span>
                  <StandoutText item={item} />
                </span>
              </li>
            ))}
          </ul>
        )}
      </div>

      <div className="mt-6">
        <div className="flex flex-wrap items-center gap-x-2 gap-y-1">
          <h3 className="text-sm font-semibold text-gray-700">
            Apps compared with other organizations
          </h3>
          <span className="text-xs text-gray-500">
            only apps that at least {PEER_BENCHMARK_MIN_ORGANIZATIONS} organizations install · final install attempt
          </span>
        </div>
        {apps.length === 0 ? (
          <p className="mt-2 text-sm text-gray-500">
            None of your apps is installed by at least {PEER_BENCHMARK_MIN_ORGANIZATIONS} other organizations in this group yet.
          </p>
        ) : (
          <>
            <div className="mt-2.5 overflow-x-auto">
              <table className="w-full min-w-[640px] text-sm">
                <thead>
                  <tr className="border-b border-gray-200 text-left text-xs text-gray-500">
                    <th scope="col" className="w-[40%] py-2 pr-4 font-medium">App</th>
                    <th scope="col" className="w-[12%] py-2 pr-4 text-right font-medium">You</th>
                    <th scope="col" className="w-[14%] py-2 pr-4 text-right font-medium">Typical</th>
                    <th scope="col" className="w-[34%] py-2 pl-6 font-medium">Faster than … of organizations</th>
                  </tr>
                </thead>
                <tbody>
                  {shownApps.map(app => (
                    <tr key={app.appName} className="border-b border-gray-100 last:border-b-0">
                      <th scope="row" className="max-w-[260px] truncate py-2.5 pr-4 text-left font-normal text-gray-700" title={app.appName}>
                        {app.appName}
                      </th>
                      <td className="whitespace-nowrap py-2.5 pr-4 text-right font-semibold text-gray-900">{formatPeerMinutes(app.installDuration.own, 1)}</td>
                      <td className="whitespace-nowrap py-2.5 pr-4 text-right text-gray-700">{formatPeerMinutes(app.installDuration.typical, 1)}</td>
                      <td className="py-2.5 pl-6">
                        <div className="flex items-center gap-3">
                          <div className="flex-1">
                            <PositionBar
                              size="sm"
                              betterThanPct={app.installDuration.betterThanPct}
                              assessment={segmentAssessment(app.installDuration.betterThanPct)}
                              title={`Middle half of organizations: ${middleHalfText(app.installDuration, "minutes", 1)}`}
                            />
                          </div>
                          <span className="w-10 text-right text-[13px] text-gray-700">{positionPercentText(app.installDuration.betterThanPct)}</span>
                        </div>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
            {apps.length > APP_ROWS_COLLAPSED && (
              <button
                type="button"
                onClick={() => setAllApps(v => !v)}
                className="mt-2 text-sm font-medium text-green-700 hover:underline"
              >
                {allApps ? "Show fewer apps" : `Show all ${apps.length} apps`}
              </button>
            )}
          </>
        )}
      </div>
    </>
  );
}
