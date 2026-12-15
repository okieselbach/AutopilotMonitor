import { describe, it, expect } from "vitest";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import type { LocationMetrics } from "@/lib/generated/wire-types.generated";
import { makeGlobalAverages, makeLocationMetrics } from "@/test/factories";
import { LocationTable, sortLocations } from "../LocationTable";
import { benchmarkPopulation } from "../LocationTableNote";
import { locationRowId, locationSelectionKey } from "../locationSelection";

const noop = () => {};
const frankfurt = makeLocationMetrics({ locationKey: "Frankfurt am Main, Hesse, DE", city: "Frankfurt am Main" });
const munich = makeLocationMetrics({ locationKey: "Munich, Bavaria, DE", city: "Munich" });

function render(rows: LocationMetrics[], cloudPcRows: LocationMetrics[], cloudPcSessions = 0) {
  return renderToStaticMarkup(
    createElement(LocationTable, {
      rows,
      cloudPcRows,
      cloudPcSessions,
      globalAverages: makeGlobalAverages(),
      population: benchmarkPopulation(cloudPcRows.length > 0),
      sortBy: "sessionCount",
      sortDesc: true,
      onSort: noop,
      selectedKey: null,
      onHover: noop,
      onOpen: noop,
    }),
  );
}

describe("locationSelection", () => {
  it("gives the same location different keys and row ids for physical devices and Cloud PCs", () => {
    const physical = locationSelectionKey(frankfurt.locationKey, false);
    const cloudPc = locationSelectionKey(frankfurt.locationKey, true);
    expect(physical).not.toBe(cloudPc);
    expect(locationRowId(physical)).not.toBe(locationRowId(cloudPc));
    expect(locationRowId(cloudPc)).toMatch(/^loc-[A-Za-z0-9-]+$/);
  });
});

describe("LocationTable", () => {
  it("without Cloud PCs shows only the physical rows, no band and no badge", () => {
    const html = render([frankfurt, munich], []);
    expect(html).toContain("Munich, Bavaria, DE");
    expect(html).not.toContain("Windows 365 Cloud PCs");
    expect(html).not.toContain(">Cloud PC<");
    expect(html).toContain(benchmarkPopulation(false));
  });

  it("lists a location in both groups as two rows with their own anchors, Cloud PCs below the band", () => {
    const html = render([frankfurt], [frankfurt], 3);
    const physicalId = locationRowId(locationSelectionKey(frankfurt.locationKey, false));
    const cloudPcId = locationRowId(locationSelectionKey(frankfurt.locationKey, true));
    expect(html).toContain(`id="${physicalId}"`);
    expect(html).toContain(`id="${cloudPcId}"`);
    expect(html.indexOf(`id="${physicalId}"`)).toBeLessThan(html.indexOf("Windows 365 Cloud PCs"));
    expect(html.indexOf("Windows 365 Cloud PCs")).toBeLessThan(html.indexOf(`id="${cloudPcId}"`));
    expect(html).toContain("1 location · 3 sessions");
    expect(html.match(/>Cloud PC</g)?.length).toBe(1);
    expect(html).toContain(benchmarkPopulation(true));
  });

  it("with Cloud PCs only says that no physical device has location data", () => {
    const html = render([], [frankfurt, munich], 1);
    expect(html).toContain("No physical devices with location data in the selected time range.");
    expect(html).toContain("2 locations · 1 session<");
  });
});

describe("sortLocations", () => {
  it("sorts by the chosen column in both directions without touching the input", () => {
    const input = [munich, makeLocationMetrics({ locationKey: "Hamburg", sessionCount: 25 }), frankfurt];
    expect(sortLocations(input, "sessionCount", true).map((l) => l.locationKey)[0]).toBe("Hamburg");
    expect(sortLocations(input, "sessionCount", false).map((l) => l.locationKey).at(-1)).toBe("Hamburg");
    expect(input[1].locationKey).toBe("Hamburg");
  });
});
