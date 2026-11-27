import { describe, expect, it } from "vitest";
import { startedLabel } from "../startedLabel";

// Local-time constructors on both sides, so the result does not depend on the machine's time zone.
const at = (y: number, m: number, d: number, h = 12, min = 0) => new Date(y, m - 1, d, h, min);

describe("startedLabel", () => {
  const now = at(2026, 11, 26, 10, 0);

  it("names the current calendar day Today, also just after midnight", () => {
    expect(startedLabel(at(2026, 11, 26, 9, 42).toISOString(), now).day).toBe("Today");
    expect(startedLabel(at(2026, 11, 26, 0, 1).toISOString(), now).day).toBe("Today");
  });

  it("names the previous calendar day Yesterday, however few hours ago it was", () => {
    expect(startedLabel(at(2026, 11, 25, 23, 59).toISOString(), now).day).toBe("Yesterday");
    expect(startedLabel(at(2026, 11, 25, 0, 0).toISOString(), now).day).toBe("Yesterday");
  });

  it("prints the locale date for anything older, and for a start that lies ahead", () => {
    const older = at(2026, 11, 24, 16, 0);
    expect(startedLabel(older.toISOString(), now).day).toBe(older.toLocaleDateString());
    const ahead = at(2026, 11, 27, 8, 0);
    expect(startedLabel(ahead.toISOString(), now).day).toBe(ahead.toLocaleDateString());
  });

  it("prints the time without seconds", () => {
    const started = at(2026, 11, 26, 9, 42);
    expect(startedLabel(started.toISOString(), now).time).toBe(
      started.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" }),
    );
  });
});
