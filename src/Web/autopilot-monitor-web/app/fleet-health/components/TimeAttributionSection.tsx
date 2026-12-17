"use client";

import React from "react";
import type { PeerBenchmarkResponse } from "@/lib/generated/wire-types.generated";
import { enrollmentClassLabel } from "@/lib/enrollmentClass";
import { formatPeerMinutes, HOW_YOU_COMPARE_ANCHOR, timeAttributionPeerHint } from "@/lib/peerBenchmark";
import { TIME_ATTRIBUTION_SEGMENTS, timeAttributionSegmentLabel } from "@/components/timeAttributionSegments";
import { PeersIcon } from "./peerBenchmarkVisuals";
import { realmJoinNotStartedText } from "../lib/realmJoinNotStarted";

/**
 * F1 fleet time attribution (insights spec §F1 "Surfaces"): renders the sweep-maintained
 * rolling 30-day aggregate rows — per enrollment class (never mixed): stacked segment medians
 * plus the top ESP-blocking apps with their what-if bounds. Below the ≥20-clean-sessions gate
 * the class renders as "insufficient data (n=…)" instead of a small-n median (truthfulness
 * rule 4); flagged/missing exclusions are disclosed, and the what-if wording is always
 * "up to" — it is an upper bound, never a promise.
 */

export interface TimeAttributionSegmentStatDto {
  segmentKey: string;
  medianSeconds: number;
  p75Seconds: number;
  p90Seconds: number;
}

export interface TimeAttributionBlockingAppStatDto {
  appId: string;
  appName: string;
  sessionCount: number;
  medianSeconds: number;
  p75Seconds: number;
  medianSavingSeconds: number;
  p75SavingSeconds: number;
}

export interface TimeAttributionAggregateDto {
  tenantId: string;
  date: string;
  enrollmentClass: string;
  attributionVersion: number;
  cleanSessionCount: number;
  flaggedExcludedCount: number;
  missingBreakdownCount: number;
  segmentStats: TimeAttributionSegmentStatDto[];
  topBlockingApps: TimeAttributionBlockingAppStatDto[];
  /** Sessions of the window in which the agent found RealmJoin. */
  realmJoinSessionCount?: number;
  /** Of those, the sessions in which RealmJoin never started. */
  realmJoinNotStartedCount?: number;
}

export interface TimeAttributionResponseDto {
  success: boolean;
  windowDays: number;
  classes: TimeAttributionAggregateDto[];
  daily: TimeAttributionAggregateDto[];
}

/** UI gate for rendering class statistics (spec: ≥20 clean sessions per class). */
const MIN_SESSIONS_FOR_PANEL = 20;

/** Anchor of the section; the peer benchmark links here for the organization's own figures. */
export const TIME_ATTRIBUTION_ANCHOR = "time-attribution";

/** One class next to the other organizations (Pro details of the peer benchmark), or nothing. */
function PeerHint({ enrollmentClass, peer }: { enrollmentClass: string; peer: PeerBenchmarkResponse | null }) {
  const hint = timeAttributionPeerHint(enrollmentClass, peer);
  if (!hint) return null;
  return (
    <div className="mt-2.5 flex items-start gap-2.5 rounded-md border border-gray-100 bg-gray-50 px-3 py-2 text-[13px] text-gray-700">
      <PeersIcon className="mt-0.5 h-4 w-4 flex-none text-gray-500" />
      <span className="min-w-0 flex-1">
        {hint.kind === "gap" ? (
          <>
            <strong className="font-semibold text-gray-900">{timeAttributionSegmentLabel(hint.segmentKey)}</strong> takes{" "}
            {formatPeerMinutes(hint.own, 1)} here and {formatPeerMinutes(hint.typical, 1)} at a typical organization — longer than at{" "}
            {hint.longerThanPct}% of organizations.
          </>
        ) : hint.kind === "typical" ? (
          "Every segment is within the typical range of other organizations."
        ) : (
          "No segment takes notably longer than at a typical organization."
        )}{" "}
        <a href={`#${HOW_YOU_COMPARE_ANCHOR}`} className="font-medium text-green-700 hover:underline">
          How you compare
        </a>
      </span>
    </div>
  );
}

/** One class's sessions in which RealmJoin never started, from 3 on. */
function RealmJoinNotStartedLine({ cls }: { cls: TimeAttributionAggregateDto }) {
  const text = realmJoinNotStartedText(cls.realmJoinNotStartedCount, cls.realmJoinSessionCount);
  if (!text) return null;
  return (
    <p className="mt-2.5 flex flex-wrap items-center gap-x-2 text-xs leading-[18px] text-gray-600">
      <span className="h-2 w-2 flex-none rounded-full bg-amber-500" aria-hidden="true" />
      {text}
    </p>
  );
}

function formatMinutes(totalSeconds: number): string {
  const s = Math.max(0, Math.round(totalSeconds));
  if (s < 60) return `${s}s`;
  if (s < 3600) return `${Math.round(s / 60)}m`;
  return `${Math.floor(s / 3600)}h ${Math.round((s % 3600) / 60)}m`;
}

export default function TimeAttributionSection({
  data,
  headerNote,
  peer = null,
}: {
  data: TimeAttributionResponseDto | null;
  /** Rendered after the title, e.g. the "not filtered by group tag" marker. */
  headerNote?: React.ReactNode;
  /** The peer benchmark, when the caller sees it: one comparison line per class (Pro details). */
  peer?: PeerBenchmarkResponse | null;
}) {
  if (!data || !data.success) return null;
  const classes = data.classes ?? [];

  return (
    <div id={TIME_ATTRIBUTION_ANCHOR} className="bg-white shadow rounded-lg p-6 mb-8 scroll-mt-20">
      <h2 className="text-lg font-semibold text-gray-900 mb-1">
        Time attribution
        <span
          className="ml-2 text-xs font-normal text-gray-400"
          title="Median time per enrollment segment across clean terminal sessions of the last 30 days. Sessions with data-quality flags are excluded and counted below. Wall clock = the session's authoritative duration (pre-provisioning pause excluded)."
        >
          last {data.windowDays} days · medians per enrollment class
        </span>
        {headerNote}
      </h2>

      {classes.length === 0 ? (
        <div className="text-center py-6 text-gray-400 text-sm">
          No attribution data yet — it appears after the maintenance analysis pass (every four hours) that follows the first finished enrollments.
        </div>
      ) : (
        <div className="space-y-6 mt-4">
          {classes.map(cls => {
            const excludedNote = [
              cls.flaggedExcludedCount > 0 ? `${cls.flaggedExcludedCount} flagged excluded` : null,
              cls.missingBreakdownCount > 0 ? `${cls.missingBreakdownCount} without breakdown` : null,
            ].filter(Boolean).join(" · ");

            if (cls.cleanSessionCount < MIN_SESSIONS_FOR_PANEL) {
              return (
                <div key={cls.enrollmentClass}>
                  <div className="flex items-baseline justify-between flex-wrap gap-1">
                    <span className="text-sm font-medium text-gray-700">
                      {enrollmentClassLabel(cls.enrollmentClass)}
                    </span>
                    <span className="text-xs text-gray-400">
                      insufficient data (n={cls.cleanSessionCount}, needs {MIN_SESSIONS_FOR_PANEL})
                      {excludedNote ? ` · ${excludedNote}` : ""}
                    </span>
                  </div>
                  <RealmJoinNotStartedLine cls={cls} />
                </div>
              );
            }

            const parts = TIME_ATTRIBUTION_SEGMENTS
              .map(meta => ({
                ...meta,
                stat: cls.segmentStats.find(s => s.segmentKey === meta.key),
              }))
              .filter(p => p.stat && p.stat.medianSeconds > 0) as
                ({ key: string; label: string; color: string; stat: TimeAttributionSegmentStatDto })[];
            const stackTotal = parts.reduce((sum, p) => sum + p.stat.medianSeconds, 0);

            return (
              <div key={cls.enrollmentClass}>
                <div className="flex items-baseline justify-between flex-wrap gap-1 mb-1.5">
                  <span className="text-sm font-medium text-gray-700">
                    {enrollmentClassLabel(cls.enrollmentClass)}
                    <span className="ml-2 text-xs font-normal text-gray-400">
                      n={cls.cleanSessionCount} · median total ≈ {formatMinutes(stackTotal)}
                    </span>
                  </span>
                  {excludedNote && <span className="text-xs text-gray-400">{excludedNote}</span>}
                </div>
                {stackTotal > 0 && (
                  <div className="w-full h-4 rounded overflow-hidden flex" role="img"
                    aria-label={`Median enrollment time by segment (${cls.enrollmentClass})`}>
                    {parts.map(p => (
                      <div
                        key={p.key}
                        className={`${p.color} h-full`}
                        style={{ width: `${(p.stat.medianSeconds / stackTotal) * 100}%` }}
                        title={`${p.label}: median ${formatMinutes(p.stat.medianSeconds)} · p90 ${formatMinutes(p.stat.p90Seconds)}`}
                      />
                    ))}
                  </div>
                )}
                <div className="mt-1.5 flex flex-wrap gap-x-4 gap-y-0.5">
                  {parts.map(p => (
                    <span key={p.key} className="inline-flex items-center text-xs text-gray-500">
                      <span className={`w-2 h-2 rounded-sm mr-1 ${p.color}`} />
                      {p.label} <span className="ml-1 text-gray-400">{formatMinutes(p.stat.medianSeconds)}</span>
                    </span>
                  ))}
                </div>
                <RealmJoinNotStartedLine cls={cls} />
                <PeerHint enrollmentClass={cls.enrollmentClass} peer={peer} />
              </div>
            );
          })}

          {/* Top ESP-blocking apps — one table, rows stay class-scoped (no cross-class math) */}
          {(() => {
            const rows = classes
              .filter(c => c.cleanSessionCount >= MIN_SESSIONS_FOR_PANEL)
              .flatMap(c => c.topBlockingApps.map(app => ({ cls: c.enrollmentClass, app })))
              .sort((a, b) => b.app.medianSeconds - a.app.medianSeconds)
              .slice(0, 10);
            if (rows.length === 0) return null;
            return (
              <div>
                <h3 className="text-sm font-semibold text-gray-700 mb-2">
                  Top time-consuming blocking apps
                  <span className="ml-2 text-xs font-normal text-gray-400"
                    title="ESP-blocking membership is positive evidence from the device's own tracking lists. Savings are an upper bound from removing the app off the critical path — real savings may be lower.">
                    what-if savings are “up to” bounds
                  </span>
                </h3>
                <div className="overflow-x-auto">
                  <table className="min-w-full text-sm">
                    <thead>
                      <tr className="text-left text-xs text-gray-400 border-b border-gray-100">
                        <th className="py-1.5 pr-4 font-medium">App</th>
                        <th className="py-1.5 pr-4 font-medium">Class</th>
                        <th className="py-1.5 pr-4 font-medium text-right">Sessions</th>
                        <th className="py-1.5 pr-4 font-medium text-right">Median install</th>
                        <th className="py-1.5 font-medium text-right">Removing it saves</th>
                      </tr>
                    </thead>
                    <tbody>
                      {rows.map(({ cls, app }) => (
                        <tr key={`${cls}|${app.appId}`} className="border-b border-gray-50">
                          <td className="py-1.5 pr-4 text-gray-700 max-w-[220px] truncate" title={app.appName || app.appId}>
                            {app.appName || app.appId}
                          </td>
                          <td className="py-1.5 pr-4 text-xs text-gray-400">{enrollmentClassLabel(cls)}</td>
                          <td className="py-1.5 pr-4 text-right text-gray-500">{app.sessionCount}</td>
                          <td className="py-1.5 pr-4 text-right text-gray-700">{formatMinutes(app.medianSeconds)}</td>
                          <td className="py-1.5 text-right text-gray-700">
                            up to {formatMinutes(app.medianSavingSeconds)}
                            <span className="text-xs text-gray-400"> (p75 {formatMinutes(app.p75SavingSeconds)})</span>
                          </td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
              </div>
            );
          })()}
        </div>
      )}
    </div>
  );
}
