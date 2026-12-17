"use client";

import Link from "next/link";
import type { Route } from "next";
import type { SessionTimeBreakdown } from "@/lib/generated/wire-types.generated";
import { api } from "@/lib/api";
import { usePeerBenchmark, usePeerBenchmarkVisible } from "@/hooks/usePeerBenchmark";
import { formatPeerMinutes, sessionComparedSeconds, sessionDurationClause, sessionSegmentStandout } from "@/lib/peerBenchmark";
import { timeAttributionSegmentLabel } from "@/components/timeAttributionSegments";

/**
 * One succeeded enrollment in context: where its duration falls among the organization's own
 * enrollments of the same comparison group, next to the typical organization, and the segment
 * where it took clearly longer than usual. Every edition; shown only when the caller sees the
 * peer benchmark and the session's group is compared.
 */
export default function PeerBenchmarkSessionHint({
  tenantId,
  crossTenant,
  group,
  breakdown,
  compareHref,
}: {
  /** The session's tenant (feature flags and the cross-tenant read). */
  tenantId: string | null;
  /** The session belongs to another tenant than the caller's: name it in the read. */
  crossTenant: boolean;
  /** The session's comparison group; absent for a virtual machine. */
  group: string | undefined;
  breakdown: SessionTimeBreakdown;
  /** Fleet Health's comparison, when the caller can open it for this tenant. */
  compareHref?: Route;
}) {
  const visible = usePeerBenchmarkVisible(group && tenantId ? tenantId : null);
  const endpoint = visible && tenantId ? api.metrics.peerBenchmark(crossTenant ? tenantId : undefined) : null;
  const state = usePeerBenchmark(endpoint);
  if (state.status !== "ready" || !group) return null;

  const result = (state.data.groups ?? []).find(g => g.group === group);
  const totals = new Map<string, number>();
  for (const span of breakdown.segments) {
    totals.set(span.segmentKey, (totals.get(span.segmentKey) ?? 0) + span.seconds);
  }
  const { seconds, realmJoinWaitLeftOut } = sessionComparedSeconds(breakdown.wallClockSeconds, totals);
  const clause = result && seconds > 0 ? sessionDurationClause(result, seconds) : null;
  if (!result || !clause) return null;
  const standout = sessionSegmentStandout(totals, result.ownSegments);

  return (
    <div className="mt-3 rounded-md border border-gray-100 bg-gray-50 px-3.5 py-2.5 text-sm text-gray-700">
      <div>
        <strong className="font-semibold text-gray-900">{formatPeerMinutes(seconds)}</strong>
        {realmJoinWaitLeftOut && " without the wait for RealmJoin"} {clause}. Your median:{" "}
        {formatPeerMinutes(result.duration.own)} · typical organization: {formatPeerMinutes(result.duration.typical)}.
      </div>
      {(standout || compareHref) && (
        <div className="mt-0.5">
          {standout && (
            <>
              {timeAttributionSegmentLabel(standout.segmentKey)} took {formatPeerMinutes(standout.sessionSeconds, 1)}; at your
              organization it usually takes {formatPeerMinutes(standout.ownMedianSeconds, 1)}.{" "}
            </>
          )}
          {compareHref && (
            <Link href={compareHref} className="font-medium text-green-700 hover:underline">
              Compare with other organizations
            </Link>
          )}
        </div>
      )}
    </div>
  );
}
