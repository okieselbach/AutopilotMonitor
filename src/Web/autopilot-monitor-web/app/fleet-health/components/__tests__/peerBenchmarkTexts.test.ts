import { describe, expect, it } from "vitest";
import { createElement, type ReactElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import type {
  PeerBenchmarkGroupResult,
  PeerBenchmarkMetric,
  PeerBenchmarkResponse,
  PeerBenchmarkSegmentComparison,
  TimeAttributionMetricsResponse,
} from "@/lib/generated/wire-types.generated";
import HowYouCompareSection from "../HowYouCompareSection";
import PeerBenchmarkDetails from "../PeerBenchmarkDetails";
import TimeAttributionSection from "../TimeAttributionSection";

const metric = (own: number, typical: number, betterThanPct: number): PeerBenchmarkMetric => ({
  own, typical, p25: typical * 0.7, p75: typical * 1.4, betterThanPct,
});

const segment = (segmentKey: string, own: number, typical: number, betterThanPct: number): PeerBenchmarkSegmentComparison => ({
  segmentKey, duration: metric(own, typical, betterThanPct),
});

/** What a reader sees: the markup without tags. */
const visibleText = (element: ReactElement) => renderToStaticMarkup(element).replace(/<[^>]+>/g, "").replace(/\s+/g, " ");

const userDriven = (over: Partial<PeerBenchmarkGroupResult> = {}): PeerBenchmarkGroupResult => ({
  group: "user_driven",
  windowDays: 30,
  minEnrollments: 20,
  ownSucceeded: 140,
  ownFailed: 2,
  smallGroup: false,
  duration: metric(2700, 2400, 35),
  successRate: metric(98.6, 95, 70),
  ownDurationPercentiles: [],
  ownSegments: [],
  ...over,
});

const response = (group: PeerBenchmarkGroupResult, viewOnly = false): PeerBenchmarkResponse => ({
  success: true,
  detailsIncluded: true,
  groups: [group],
  notCompared: [],
  virtualMachineEnrollments: 0,
  viewOnly,
});

const peer = (segments: PeerBenchmarkSegmentComparison[]) => response(userDriven({ details: { segments, apps: [] } }));

const timeAttribution: TimeAttributionMetricsResponse = {
  success: true,
  windowDays: 30,
  daily: [],
  classes: [{
    date: "2026-12-01",
    tenantId: "00000000-0000-0000-0000-000000000001",
    enrollmentClass: "user_driven",
    attributionVersion: 6,
    cleanSessionCount: 140,
    flaggedExcludedCount: 0,
    missingBreakdownCount: 0,
    realmJoinSessionCount: 0,
    realmJoinNotStartedCount: 0,
    segmentStats: [{ segmentKey: "user_esp", medianSeconds: 600, p75Seconds: 900, p90Seconds: 1200 }],
    topBlockingApps: [],
    computedAt: "2026-12-01T04:00:00Z",
  }],
};

describe("RealmJoin positions count among the organizations that use it", () => {
  it("in the Time attribution hint", () => {
    const realmJoin = visibleText(createElement(TimeAttributionSection, {
      data: timeAttribution,
      peer: peer([segment("user_esp", 600, 620, 50), segment("realmjoin", 2040, 900, 15)]),
    }));
    expect(realmJoin).toContain(
      "RealmJoin takes 34.0 min here and 15.0 min at a typical organization that uses RealmJoin — longer than at 85% of organizations that use it.",
    );

    const espApps = visibleText(createElement(TimeAttributionSection, {
      data: timeAttribution,
      peer: peer([segment("esp_apps", 900, 300, 20), segment("realmjoin", 900, 900, 50)]),
    }));
    expect(espApps).toContain("Apps (ESP) takes 15.0 min here and 5.0 min at a typical organization — longer than at 80% of organizations.");
  });

  it("in the strength of What stands out", () => {
    const realmJoin = visibleText(createElement(PeerBenchmarkDetails, {
      details: { segments: [segment("esp_apps", 300, 330, 55), segment("realmjoin", 600, 1500, 80)], apps: [] },
      ownSegments: [],
    }));
    expect(realmJoin).toContain("RealmJoin is shorter than at most organizations that use it: 10.0 min against 25.0 min.");

    const espApps = visibleText(createElement(PeerBenchmarkDetails, {
      details: { segments: [segment("esp_apps", 120, 300, 85), segment("realmjoin", 900, 900, 50)], apps: [] },
      ownSegments: [],
    }));
    expect(espApps).toContain("Apps (ESP) is shorter than at most organizations: 2.0 min against 5.0 min.");
  });
});

describe("How you compare names no window or minimum of a view-only organization's peers", () => {
  const render = (data: PeerBenchmarkResponse) =>
    renderToStaticMarkup(createElement(HowYouCompareSection, { state: { status: "ready", data }, showUpgrade: false }));
  const subtitle = (html: string) => /How you compare<span[^>]*>([^<]*)<\/span>/.exec(html)?.[1];

  it("in the subtitle and the footer, while the line at the numbers states its own window", () => {
    const viewOnly = render(response(userDriven({ windowDays: 60, minEnrollments: 10 }), true));
    expect(subtitle(viewOnly)).toBe("with other organizations");
    expect(viewOnly).toContain("Your figures include virtual machines and cover the last 60 days.");
    expect(viewOnly).toContain("Compared with other organizations that had enough user-driven enrollments.");

    const takesPart = render(response(userDriven()));
    expect(subtitle(takesPart)).toBe("with other organizations · last 30 days");
    expect(takesPart).toContain("Compared with other organizations that had at least 20 user-driven enrollments in the last 30 days.");
  });
});
