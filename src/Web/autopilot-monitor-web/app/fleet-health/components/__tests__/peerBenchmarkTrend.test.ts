import { describe, expect, it } from "vitest";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import type { PeerBenchmarkGroupResult, PeerBenchmarkMetric, PeerBenchmarkMonth, PeerBenchmarkResponse } from "@/lib/generated/wire-types.generated";
import { FULL_YEAR_MONTHS, RETENTION_COMPUTED_AT, RETENTION_MONTHS, START_MONTHS } from "@/lib/__tests__/peerBenchmarkTrendSamples";
import HowYouCompareSection from "../HowYouCompareSection";
import PeerBenchmarkTrend from "../PeerBenchmarkTrend";

const metric = (own: number, typical: number, betterThanPct: number): PeerBenchmarkMetric => ({
  own, typical, p25: typical * 0.7, p75: typical * 1.4, betterThanPct,
});

const group = (months: PeerBenchmarkMonth[] | undefined, details = true): PeerBenchmarkGroupResult => ({
  group: "user_driven",
  windowDays: 30,
  minEnrollments: 20,
  ownSucceeded: 140,
  ownFailed: 2,
  smallGroup: false,
  duration: metric(1860, 1620, 40),
  successRate: metric(97.1, 94, 65),
  ownDurationPercentiles: [],
  ownSegments: [],
  ...(details ? { details: { segments: [], apps: [] } } : {}),
  ...(months ? { months } : {}),
});

const response = (g: PeerBenchmarkGroupResult, detailsIncluded = true): PeerBenchmarkResponse => ({
  success: true,
  computedAtUtc: "2027-01-17T03:12:00Z",
  detailsIncluded,
  groups: [g],
  notCompared: [],
  virtualMachineEnrollments: 0,
  viewOnly: false,
  retentionDays: 90,
});

const section = (data: PeerBenchmarkResponse) =>
  renderToStaticMarkup(createElement(HowYouCompareSection, { state: { status: "ready", data }, showUpgrade: false }));

/** What a reader sees: the markup without tags. */
const visibleText = (html: string) =>
  html.replace(/<[^>]+>/g, "").replace(/&#x27;/g, "'").replace(/&quot;/g, '"').replace(/&amp;/g, "&").replace(/\s+/g, " ");

describe("How you compare carries two Pro lines", () => {
  it("Over the months first, then Where your minutes go, each opening its own part", () => {
    const html = section(response(group(START_MONTHS)));
    const text = visibleText(html);
    expect(text).toContain("Over the months: enrollment time, success rate, first-time-right");
    expect(text).toContain("Where your minutes go: segments, what stands out, apps");
    expect(text.indexOf("Over the months:")).toBeLessThan(text.indexOf("Where your minutes go:"));
    expect(html).toContain('aria-controls="how-you-compare-months"');
    expect(html).toContain('aria-controls="how-you-compare-details"');
  });

  it("without the months line when the group has fewer than two months", () => {
    expect(visibleText(section(response(group(START_MONTHS.slice(0, 1)))))).not.toContain("Over the months");
    expect(visibleText(section(response(group(undefined))))).not.toContain("Over the months");
  });

  it("names how the minutes develop in the Community line", () => {
    const text = visibleText(section(response(group(undefined, false), false)));
    expect(text).toContain("Pro also shows where your minutes go and how they develop.");
    expect(text).not.toContain("Over the months:");
  });
});

describe("Over the months", () => {
  const render = (months: PeerBenchmarkMonth[], over: { retentionDays?: number; computedAtUtc?: string; viewOnly?: boolean } = {}) =>
    renderToStaticMarkup(createElement(PeerBenchmarkTrend, { months, windowDays: 30, viewOnly: false, ...over }));

  it("explains the points without repeating the Pro line, offers the metrics and the table view, and names the series", () => {
    const html = render(START_MONTHS);
    const text = visibleText(html);
    expect(text).toContain("Each point covers the 30 days up to its month's end.");
    expect(text).not.toContain("Over the months");
    expect(text).toContain("Enrollment timeSuccess rateFirst-time-right");
    expect(text).toContain("YouTypical organizationMiddle half of organizations");
    expect(text).toContain("Show as table ▾");
    expect(html).toContain('role="img"');
    expect(html).toContain(
      'aria-label="Median enrollment time per month, October 2026 to January 2027 so far: you 41, 37, 34 and 31 min; typical organization 28, 27, 27 and 27 min."',
    );
  });

  it("states the development once a year of months is there", () => {
    expect(visibleText(render(FULL_YEAR_MONTHS, { retentionDays: 365, computedAtUtc: "2027-10-20T03:00:00Z" }))).toContain(
      "Since November 2026: from 37 to 22 min, and from faster than 30% to faster than 65% of organizations.",
    );
    expect(visibleText(render(START_MONTHS.slice(0, 2)))).not.toContain("Since ");
  });

  it("explains own months cut by a short data retention", () => {
    const text = visibleText(render(RETENTION_MONTHS, { retentionDays: 90, computedAtUtc: RETENTION_COMPUTED_AT }));
    expect(text).toContain("Your own months go back 90 days, your data retention. Keep up to 365 days under Configuration → Maintenance → Data Management to see a full year.");
    expect(text).toContain("Enrollment timeSuccess rate");
    expect(text).not.toContain("First-time-right");
    expect(visibleText(render(RETENTION_MONTHS, { retentionDays: 365, computedAtUtc: RETENTION_COMPUTED_AT }))).not.toContain("data retention");
  });
});
