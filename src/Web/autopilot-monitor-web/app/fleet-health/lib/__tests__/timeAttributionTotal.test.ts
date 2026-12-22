import { describe, expect, it } from "vitest";
import { formatMinutes, medianTotalText } from "../timeAttributionTotal";

describe("medianTotalText", () => {
  it("shows the measured median with its p90", () => {
    expect(medianTotalText({ totalStats: { medianSeconds: 3732, p75Seconds: 4800, p90Seconds: 5700 } })).toEqual({
      text: "median total 1h 2m",
      title: "Median enrollment duration; p90 1h 35m. The segments' medians do not add up to it.",
    });
  });

  it("shows nothing on a row written before the total existed", () => {
    expect(medianTotalText({})).toBeNull();
  });
});

describe("formatMinutes", () => {
  it.each([[42, "42s"], [90, "2m"], [3580, "1h 0m"], [3732, "1h 2m"], [7170, "2h 0m"]])("%i s reads as %s", (seconds, text) => {
    expect(formatMinutes(seconds)).toBe(text);
  });
});
