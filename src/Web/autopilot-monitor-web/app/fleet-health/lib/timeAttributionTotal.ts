import type { TimeAttributionDailyAggregate } from "@/lib/generated/wire-types.generated";

export function formatMinutes(totalSeconds: number): string {
  const s = Math.max(0, Math.round(totalSeconds));
  if (s < 60) return `${s}s`;
  // Rounded to minutes before the hours are split off: 7170 s is 2h 0m, not 1h 60m.
  const minutes = Math.round(s / 60);
  return minutes < 60 ? `${minutes}m` : `${Math.floor(minutes / 60)}h ${minutes % 60}m`;
}

/**
 * The class's median enrollment duration, as the backend measured it. Never derived from the segments: their
 * medians do not add up to it. Null on a row without it, so the page shows no total rather than a wrong one.
 */
export function medianTotalText(cls: Pick<TimeAttributionDailyAggregate, "totalStats">): { text: string; title: string } | null {
  const total = cls.totalStats;
  if (!total) return null;
  return {
    text: `median total ${formatMinutes(total.medianSeconds)}`,
    title: `Median enrollment duration; p90 ${formatMinutes(total.p90Seconds)}. The segments' medians do not add up to it.`,
  };
}
