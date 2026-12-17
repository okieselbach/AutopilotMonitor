import { describe, expect, it } from "vitest";
import type { PeerBenchmarkMonth } from "@/lib/generated/wire-types.generated";
import {
  availableTrendMetrics,
  hasTrend,
  monthAxisLabel,
  monthLongLabel,
  retentionNote,
  trendAriaLabel,
  trendLineItems,
  trendMarks,
  trendPointNote,
  trendPositionHeader,
  trendRow,
  trendRowSentence,
  trendRuns,
  trendScale,
  trendSummary,
  visibleAxisLabels,
  type TrendMetricKey,
  type TrendMetricSpec,
} from "../peerBenchmarkTrend";
import { FULL_YEAR_MONTHS, RETENTION_COMPUTED_AT, RETENTION_MONTHS, START_MONTHS } from "./peerBenchmarkTrendSamples";

const spec = (key: TrendMetricKey): TrendMetricSpec => {
  const found = availableTrendMetrics(FULL_YEAR_MONTHS).find((s) => s.key === key);
  if (!found) throw new Error(key);
  return found;
};

/** A copy of the months with the own figures of the given indexes taken out, as the backend leaves them out. */
const withoutOwn = (months: PeerBenchmarkMonth[], indexes: number[]): PeerBenchmarkMonth[] =>
  months.map((m, i) => {
    if (!indexes.includes(i)) return m;
    const strip = (metric: PeerBenchmarkMonth["duration"]) => ({ typical: metric.typical, p25: metric.p25, p75: metric.p75 });
    return { month: m.month, soFar: m.soFar, duration: strip(m.duration), successRate: strip(m.successRate) };
  });

describe("when Over the months appears", () => {
  it("needs two months: one point is no development", () => {
    expect(hasTrend(undefined)).toBe(false);
    expect(hasTrend(START_MONTHS.slice(0, 1))).toBe(false);
    expect(hasTrend(START_MONTHS.slice(0, 2))).toBe(true);
  });

  it("offers first-time-right only when two months carry it, and the Pro line names what it offers", () => {
    expect(availableTrendMetrics(START_MONTHS).map((s) => s.label)).toEqual(["Enrollment time", "Success rate", "First-time-right"]);
    expect(trendLineItems(START_MONTHS)).toBe("enrollment time, success rate, first-time-right");
    expect(availableTrendMetrics(RETENTION_MONTHS).map((s) => s.key)).toEqual(["duration", "successRate"]);
    expect(trendLineItems(RETENTION_MONTHS)).toBe("enrollment time, success rate");

    const oneFirstTimeRight = START_MONTHS.map((m, i) => (i === 0 ? m : { ...m, firstTimeRight: undefined }));
    expect(availableTrendMetrics(oneFirstTimeRight).map((s) => s.key)).toEqual(["duration", "successRate"]);
  });

  it("states the window of each point, and none for a view-only organization", () => {
    expect(trendPointNote(30, false)).toBe("Each point covers the 30 days up to its month's end.");
    expect(trendPointNote(60, false)).toBe("Each point covers the 60 days up to its month's end.");
    expect(trendPointNote(60, true)).toBe("Each point shows the comparison as it stood at its month's end.");
  });
});

describe("month labels", () => {
  it("name the current month as so far", () => {
    expect(START_MONTHS.map(monthAxisLabel)).toEqual([
      { name: "Oct", note: null },
      { name: "Nov", note: null },
      { name: "Dec", note: null },
      { name: "Jan", note: "(so far)" },
    ]);
    expect(START_MONTHS.map(monthLongLabel)).toEqual(["October 2026", "November 2026", "December 2026", "January 2027 (so far)"]);
  });

  it("show the last label always and thin the others where they would touch", () => {
    const labels = FULL_YEAR_MONTHS.map((m) => monthAxisLabel(m).name);
    // A full year in a card beside the open sidebar: with "(so far)" on its own line every month keeps its label.
    expect(visibleAxisLabels(labels, 42, 6.2).every(Boolean)).toBe(true);
    const tight = visibleAxisLabels(labels, 16, 6.2);
    expect(tight[labels.length - 1]).toBe(true);
    expect(tight.filter(Boolean).length).toBeLessThan(labels.length);
    // Shown labels keep their distance.
    const shown = tight.flatMap((s, i) => (s ? [i] : []));
    for (let k = 1; k < shown.length; k++) {
      const [a, b] = [shown[k - 1], shown[k]];
      expect((b - a) * 16).toBeGreaterThanOrEqual(((labels[a].length + labels[b].length) * 6.2) / 2 + 8);
    }
  });
});

describe("table rows and tooltip", () => {
  it("show the month next to the typical organization and the position", () => {
    expect(trendRow(START_MONTHS[2], spec("duration"))).toEqual({
      label: "December 2026",
      you: "34 min",
      typical: "27 min",
      middleHalf: "19–41 min",
      position: "35%",
      positionSentence: "Faster than 35% of organizations",
    });
    expect(trendRow(START_MONTHS[3], spec("successRate"))).toMatchObject({
      label: "January 2027 (so far)",
      you: "97.1%",
      typical: "94.0%",
      middleHalf: "88–98%",
      positionSentence: "Higher than 65% of organizations",
    });
    expect(trendPositionHeader("time")).toBe("Faster than … of organizations");
    expect(trendPositionHeader("rate")).toBe("Higher than … of organizations");
  });

  it("leave the own figure and position out of a month without them", () => {
    const row = trendRow(RETENTION_MONTHS[0], spec("duration"));
    expect(row).toEqual({ label: "October 2026", you: null, typical: "28 min", middleHalf: "20–42 min", position: null, positionSentence: null });
    expect(trendRow(RETENTION_MONTHS[0], spec("firstTimeRight"))).toBeNull();
    expect(trendRowSentence(row!)).toBe("October 2026: no figure of yours, typical organization 28 min, middle half 20–42 min.");
    expect(trendRowSentence(trendRow(START_MONTHS[2], spec("duration"))!)).toBe(
      "December 2026: you 34 min, typical organization 27 min, middle half 19–41 min. Faster than 35% of organizations.",
    );
  });
});

describe("the development sentence", () => {
  it("sets the first month with an own figure against the latest", () => {
    expect(trendSummary(FULL_YEAR_MONTHS, spec("duration"))).toBe(
      "Since November 2026: from 37 to 22 min, and from faster than 30% to faster than 65% of organizations.",
    );
    expect(trendSummary(FULL_YEAR_MONTHS, spec("successRate"))).toBe(
      "Since November 2026: from 93.1% to 97.4%, and from higher than 30% to higher than 65% of organizations.",
    );
    expect(trendSummary(RETENTION_MONTHS, spec("duration"))).toBe(
      "Since April 2027: from 26 to 25 min, and from faster than 45% to faster than 50% of organizations.",
    );
  });

  it("needs three months with an own figure", () => {
    expect(trendSummary(START_MONTHS.slice(0, 2), spec("duration"))).toBeNull();
    expect(trendSummary(withoutOwn(START_MONTHS, [0, 1]), spec("duration"))).toBeNull();
    expect(trendSummary(START_MONTHS.slice(0, 3), spec("duration"))).not.toBeNull();
  });

  it("says when a figure or a position did not move, and reads the ends of the scale", () => {
    const flat = START_MONTHS.map((m) => ({ ...m, duration: { ...m.duration, own: 1620, betterThanPct: 50 } }));
    expect(trendSummary(flat, spec("duration"))).toBe("Since October 2026: unchanged at 27 min, and still faster than 50% of organizations.");
    const ends = START_MONTHS.map((m, i) => ({ ...m, duration: { ...m.duration, betterThanPct: i === 0 ? 0 : 40 } }));
    expect(trendSummary(ends, spec("duration"))).toBe(
      "Since October 2026: from 41 to 31 min, and from slower than every other organization to faster than 40% of organizations.",
    );
  });
});

describe("the chart's accessible name", () => {
  it("lists up to four values and names the first and last of more", () => {
    expect(trendAriaLabel(START_MONTHS, spec("duration"))).toBe(
      "Median enrollment time per month, October 2026 to January 2027 so far: you 41, 37, 34 and 31 min; typical organization 28, 27, 27 and 27 min.",
    );
    expect(trendAriaLabel(FULL_YEAR_MONTHS, spec("duration"))).toBe(
      "Median enrollment time per month, November 2026 to October 2027 so far: you from 37 to 22 min; typical organization from 27 to 25 min.",
    );
    expect(trendAriaLabel(START_MONTHS, spec("successRate"))).toBe(
      "Success rate per month, October 2026 to January 2027 so far: you 96.2%, 96.8%, 97.0% and 97.1%; typical organization 94.1%, 94.0%, 94.0% and 94.0%.",
    );
  });

  it("says where the own line starts or how many months it has", () => {
    expect(trendAriaLabel(RETENTION_MONTHS, spec("duration"))).toBe(
      "Median enrollment time per month, October 2026 to June 2027 so far: you from April only: 26, 25 and 25 min; typical organization from 28 to 25 min.",
    );
    expect(trendAriaLabel(withoutOwn(START_MONTHS, [1]), spec("duration"))).toBe(
      "Median enrollment time per month, October 2026 to January 2027 so far: you in 3 of 4 months: 41, 34 and 31 min; typical organization 28, 27, 27 and 27 min.",
    );
  });
});

describe("the retention note", () => {
  it("appears when months lack own figures because they are older than a retention under 365 days", () => {
    expect(retentionNote(RETENTION_MONTHS, 90, RETENTION_COMPUTED_AT)).toBe(
      "Your own months go back 90 days, your data retention. Keep up to 365 days under Configuration → Maintenance → Data Management to see a full year.",
    );
  });

  it("stays away with a full-year or unlimited retention, without such months, or without a computation time", () => {
    expect(retentionNote(RETENTION_MONTHS, 365, RETENTION_COMPUTED_AT)).toBeNull();
    expect(retentionNote(RETENTION_MONTHS, 0, RETENTION_COMPUTED_AT)).toBeNull();
    expect(retentionNote(RETENTION_MONTHS, undefined, RETENTION_COMPUTED_AT)).toBeNull();
    expect(retentionNote(RETENTION_MONTHS, 90, undefined)).toBeNull();
    // Every month carries own figures.
    expect(retentionNote(START_MONTHS, 90, "2027-01-17T03:00:00Z")).toBeNull();
    // A month without own figures that ended after the oldest day the retention keeps had too few enrollments.
    expect(retentionNote(withoutOwn(START_MONTHS, [2]), 90, "2027-01-17T03:00:00Z")).toBeNull();
    expect(retentionNote(withoutOwn(START_MONTHS, [0]), 90, "2027-01-17T03:00:00Z")).toBeNull();
    // October ended on November 1: older than the 90 days kept on February 5, newer than those kept on January 17.
    expect(retentionNote(withoutOwn(START_MONTHS, [0]), 90, "2027-02-05T03:00:00Z")).not.toBeNull();
    // March ended on April 1 at 00:00: kept while that is the oldest instant the retention keeps, gone three hours later.
    const fromMarch = RETENTION_MONTHS.slice(5);
    expect(retentionNote(fromMarch, 90, "2027-06-30T00:00:00Z")).toBeNull();
    expect(retentionNote(fromMarch, 90, "2027-06-30T03:12:00Z")).not.toBeNull();
  });
});

describe("what the chart draws", () => {
  it("never bridges a month without a value", () => {
    expect(trendRuns([true, true, false, true, true, false])).toEqual([[0, 1], [3, 4]]);
    expect(trendRuns([false, false])).toEqual([]);
    const marks = trendMarks(withoutOwn(START_MONTHS, [1]), "duration");
    expect(marks.ownRuns).toEqual([[0], [2, 3]]);
    expect(marks.metricRuns).toEqual([[0, 1, 2, 3]]);
    expect(marks.lastOwnIndex).toBe(3);
  });

  it("starts the own line where the retention ends and the typical line at the first month", () => {
    const marks = trendMarks(RETENTION_MONTHS, "duration");
    expect(marks.ownRuns).toEqual([[6, 7, 8]]);
    expect(marks.metricRuns).toEqual([[0, 1, 2, 3, 4, 5, 6, 7, 8]]);
    expect(trendMarks(RETENTION_MONTHS, "firstTimeRight")).toEqual({ ownRuns: [], metricRuns: [], lastOwnIndex: null });
  });

  it("starts minutes at zero and fits rates between a step below their lowest value and 100%", () => {
    expect(trendScale([41, 28, 20, 42], "minutes")).toEqual({ min: 0, max: 50, ticks: [0, 10, 20, 30, 40, 50] });
    expect(trendScale([3.2, 2.5], "minutes")).toEqual({ min: 0, max: 4, ticks: [0, 1, 2, 3, 4] });
    expect(trendScale([97.1, 94, 88.2, 97.6], "percent")).toEqual({ min: 85, max: 100, ticks: [85, 90, 95, 100] });
    expect(trendScale([81, 95, 90.1], "percent")).toEqual({ min: 80, max: 95, ticks: [80, 85, 90, 95] });
    expect(trendScale([100, 100], "percent")).toEqual({ min: 99, max: 100, ticks: [99, 100] });
  });
});
