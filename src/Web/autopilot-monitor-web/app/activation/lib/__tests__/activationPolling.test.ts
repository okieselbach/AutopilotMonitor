import { describe, expect, it } from "vitest";
import { LONG_WAIT_MS, nextActivationCheckMs } from "../activationPolling";

/** The moments (ms after arrival) at which the page asks, when every answer is still "pending". */
function checksUntil(endMs: number): number[] {
  const at: number[] = [];
  for (let t = nextActivationCheckMs(0); t <= endMs; t += nextActivationCheckMs(t)) at.push(t);
  return at;
}

describe("nextActivationCheckMs", () => {
  it("asks every five seconds around the usual activation time", () => {
    expect(checksUntil(80_000)).toEqual([30_000, 55_000, 60_000, 65_000, 70_000, 75_000, 80_000]);
  });

  it("goes back to the relaxed pace once the wait is unusual", () => {
    const late = checksUntil(LONG_WAIT_MS + 90_000).filter((t) => t >= LONG_WAIT_MS);
    expect(late).toEqual([180_000, 210_000, 240_000, 270_000]);
  });

  it("never returns a delay that would make the page ask in a tight loop", () => {
    for (let waited = 0; waited <= LONG_WAIT_MS + 60_000; waited += 100) {
      expect(nextActivationCheckMs(waited)).toBeGreaterThan(0);
    }
    // One millisecond before the close phase the delay is that millisecond, then five seconds.
    expect(checksUntil(LONG_WAIT_MS).length).toBeLessThan(30);
  });
});
