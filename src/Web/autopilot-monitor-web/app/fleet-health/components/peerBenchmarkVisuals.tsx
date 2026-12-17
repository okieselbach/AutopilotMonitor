import { PEER_ASSESSMENT_LABELS, type PeerAssessment } from "@/lib/peerBenchmark";

/*
 * Small visual parts of the peer benchmark. The position bar and the neutral chip use arbitrary
 * colour values on purpose: the global dark-mode overrides map bg-gray-100 to the card colour,
 * which would make the track invisible on a dark card (same trap as SegmentedControl).
 */

const DOT_COLORS: Record<PeerAssessment, string> = {
  behind: "bg-red-600",
  below: "bg-amber-500",
  about: "bg-gray-500",
  above: "bg-green-600",
  ahead: "bg-green-600",
};

const CHIP_COLORS: Record<PeerAssessment, string> = {
  behind: "bg-red-50 text-red-700",
  below: "bg-amber-50 text-amber-800",
  about: "bg-[#f3f4f6] text-gray-700 dark:bg-[#334155]",
  above: "bg-green-50 text-green-700",
  ahead: "bg-green-100 text-green-800",
};

/**
 * Where the organization stands among the other organizations: the track runs from the slowest
 * (or lowest) on the left to the fastest (or highest) on the right; the band is the middle half,
 * the marker the typical organization, the dot the own position (`betterThanPct`).
 */
export function PositionBar({
  betterThanPct,
  assessment,
  size = "md",
  title,
}: {
  betterThanPct: number;
  assessment: PeerAssessment;
  size?: "md" | "sm";
  title?: string;
}) {
  const left = Math.min(100, Math.max(0, betterThanPct));
  const md = size === "md";
  return (
    <div
      className={`relative w-full rounded-full bg-[#f3f4f6] dark:bg-[#334155] ${md ? "h-2" : "h-1.5"}`}
      title={title}
      aria-hidden="true"
    >
      <div className="absolute inset-y-0 left-1/4 w-1/2 rounded-full bg-[#d1d5db] dark:bg-[#64748b]" />
      <div className={`absolute left-1/2 -ml-px w-0.5 rounded-sm bg-[#4b5563] dark:bg-[#cbd5e1] ${md ? "-top-1 h-4" : "-top-1 h-3.5"}`} />
      <div
        className={`absolute -top-1 rounded-full border-2 border-white shadow-[0_0_0_1px_rgba(17,24,39,0.2)] dark:border-[#1e293b] ${DOT_COLORS[assessment]} ${
          md ? "h-4 w-4 -ml-2" : "h-3.5 w-3.5 -ml-[7px]"
        }`}
        style={{ left: `${left}%` }}
      />
    </div>
  );
}

export function AssessmentChip({ assessment }: { assessment: PeerAssessment }) {
  return (
    <span className={`inline-flex whitespace-nowrap rounded-full px-2 py-0.5 text-xs font-semibold ${CHIP_COLORS[assessment]}`}>
      {PEER_ASSESSMENT_LABELS[assessment]}
    </span>
  );
}

/** The edition marker on the parts only Pro gets (same colours as the plan badge in Settings). */
export function ProBadge() {
  return (
    <span className="inline-block rounded-full border border-purple-300 bg-purple-100 px-[7px] align-[1px] text-[11px] font-semibold leading-4 text-purple-700">
      Pro
    </span>
  );
}

/** The arrow of a part that opens and closes: it points right while closed and down while open. */
export function DisclosureChevron({ open, className }: { open: boolean; className: string }) {
  return (
    <svg
      className={`flex-none text-gray-400 transition-transform duration-200 ${open ? "rotate-90" : ""} ${className}`}
      fill="none"
      stroke="currentColor"
      viewBox="0 0 24 24"
      aria-hidden="true"
    >
      <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M9 5l7 7-7 7" />
    </svg>
  );
}

/** Two people: the comparison with other organizations (Time attribution line). */
export function PeersIcon({ className = "" }: { className?: string }) {
  return (
    <svg className={className} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={1.8} strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <path d="M17 20h5v-2a3 3 0 00-5.356-1.857M17 20H7m10 0v-2c0-.656-.126-1.283-.356-1.857M7 20H2v-2a3 3 0 015.356-1.857M7 20v-2c0-.656.126-1.283.356-1.857m0 0a5.002 5.002 0 019.288 0M15 7a3 3 0 11-6 0 3 3 0 016 0zm6 3a2 2 0 11-4 0 2 2 0 014 0zM7 10a2 2 0 11-4 0 2 2 0 014 0z" />
    </svg>
  );
}

export function InfoIcon({ className = "" }: { className?: string }) {
  return (
    <svg className={className} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={1.8} strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <path d="M13 16h-1v-4h-1m1-4h.01M21 12a9 9 0 11-18 0 9 9 0 0118 0z" />
    </svg>
  );
}
