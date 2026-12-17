"use client";

import { useEffect, useState } from "react";
import { realmJoinHintText, type RealmJoinFacts, type RealmJoinHintText, type RealmJoinStep } from "../lib/realmJoinStep";

const TICK_MS = 30_000;

// The colours of the time attribution's RealmJoin slices while it runs; amber once it did not start or finish.
const TONE: Record<RealmJoinHintText["tone"], { box: string; dot: string; live: boolean }> = {
  live: { box: "bg-orange-50 border-orange-200 text-orange-800", dot: "bg-orange-500", live: true },
  attention: { box: "bg-amber-50 border-amber-200 text-amber-800", dot: "bg-amber-500", live: false },
};

/**
 * RealmJoin's step in the Enrollment Progress card, in words: while the session waits for
 * RealmJoin to start or RealmJoin installs packages, and once RealmJoin did not start, did not
 * finish or did not complete its first deployment.
 */
export default function RealmJoinHint({
  facts,
  step,
  sessionStatus,
  lastReportMs,
}: {
  facts: RealmJoinFacts;
  step: RealmJoinStep;
  sessionStatus: string | undefined;
  /** The device's last report: its clock can run ahead of the browser's. */
  lastReportMs: number | null;
}) {
  // Minutes are enough.
  const [browserNowMs, setBrowserNowMs] = useState(() => Date.now());
  useEffect(() => {
    const id = setInterval(() => setBrowserNowMs(Date.now()), TICK_MS);
    return () => clearInterval(id);
  }, []);

  const nowMs = lastReportMs === null ? browserNowMs : Math.max(browserNowMs, lastReportMs);
  const text = realmJoinHintText(facts, step, sessionStatus, nowMs);
  if (!text) return null;
  const tone = TONE[text.tone];

  return (
    <div className={`mt-2 flex items-start gap-2 rounded-md border px-3 py-2 text-sm ${tone.box}`}>
      {/* Beside the first line, also when the text wraps on a narrow screen. */}
      <span className={`mt-1.5 h-2 w-2 shrink-0 rounded-full ${tone.dot} ${tone.live ? "motion-safe:animate-pulse" : ""}`} aria-hidden="true" />
      <div className="flex min-w-0 flex-wrap items-baseline gap-x-2 gap-y-0.5">
        {/* Only the phrase is a live region: the ticking minutes would be announced every time. */}
        <span role="status" className="font-medium">{text.phrase}</span>
        <span className="text-xs text-gray-500">{text.detail}</span>
      </div>
    </div>
  );
}
