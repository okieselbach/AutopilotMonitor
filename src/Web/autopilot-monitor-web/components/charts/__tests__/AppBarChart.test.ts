import { cloneElement, createElement, type ReactElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { describe, expect, it, vi } from "vitest";
import AppBarChart from "../AppBarChart";

// The real container measures the DOM; a fixed size lets the chart draw without one.
vi.mock("recharts", async (importOriginal) => ({
  ...(await importOriginal<typeof import("recharts")>()),
  ResponsiveContainer: ({ children }: { children: ReactElement<{ width: number; height: number }> }) =>
    cloneElement(children, { width: 600, height: 240 }),
}));

const DATA = [
  { month: "2026-05-01", count: 2 },
  { month: "2026-06-01", count: 5 },
];

// The axes sit in a fragment. recharts looks inside one only when its react-is knows the elements of the installed
// React (package.json, overrides): with an older react-is the bars stay and the axes disappear without an error.
describe("AppBarChart axes", () => {
  it.each([
    ["vertical bars", false],
    ["horizontal bars", true],
  ])("draws both axes for %s", (_name, horizontal) => {
    const markup = renderToStaticMarkup(
      createElement(AppBarChart, { data: DATA, categoryKey: "month", valueKey: "count", horizontal, integerTicks: true }),
    );
    expect(markup).toContain("recharts-xAxis");
    expect(markup).toContain("recharts-yAxis");
    expect(markup).toContain("2026-05-01");
  });
});
