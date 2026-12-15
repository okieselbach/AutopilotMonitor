import { describe, it, expect } from "vitest";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { LocationTableNote, LOCATION_TABLE_NOTE, benchmarkPopulation } from "../LocationTableNote";
import { DOCS_PATHS } from "@/lib/docsPaths";
import { DOCS_URL } from "@/lib/config";

describe("LocationTableNote", () => {
  const html = renderToStaticMarkup(createElement(LocationTableNote, { hasCloudPcs: false }));

  it("states the population behind the duration columns and the basis of vs Global", () => {
    expect(LOCATION_TABLE_NOTE.duration).toMatch(/succeeded/i);
    expect(LOCATION_TABLE_NOTE.duration).toMatch(/P95/);
    expect(LOCATION_TABLE_NOTE.vsGlobal(false)).toMatch(/Avg Duration/);
    expect(LOCATION_TABLE_NOTE.vsGlobal(false)).toMatch(/own fleet/i);
    expect(LOCATION_TABLE_NOTE.vsGlobal(false)).toMatch(/positive = slower/i);
    expect(html).toContain(LOCATION_TABLE_NOTE.duration);
    expect(html).toContain(LOCATION_TABLE_NOTE.vsGlobal(false));
  });

  it("names the physical devices as the benchmark once Cloud PCs are on the page", () => {
    // The benchmark never covers Cloud PCs: next to their rows "your own fleet" would claim too much.
    const withCloudPcs = renderToStaticMarkup(createElement(LocationTableNote, { hasCloudPcs: true }));
    expect(benchmarkPopulation(true)).toBe("your own physical devices");
    expect(LOCATION_TABLE_NOTE.vsGlobal(true)).not.toMatch(/own fleet/i);
    expect(withCloudPcs).toContain(LOCATION_TABLE_NOTE.vsGlobal(true));
    expect(withCloudPcs).toContain("your own physical devices");
    expect(html).not.toContain("physical devices");
  });

  it("links the calculation section of the geo guide and the statistics concept page", () => {
    expect(html).toContain(`href="${DOCS_URL}${DOCS_PATHS.geographicPerformanceNumbers}"`);
    expect(html).toContain(`href="${DOCS_URL}${DOCS_PATHS.statistics}"`);
    expect(DOCS_PATHS.geographicPerformanceNumbers).toMatch(/#how-the-numbers-are-calculated$/);
    expect(DOCS_PATHS.statistics).toBe("/concepts/averages-medians-and-percentiles");
  });
});
