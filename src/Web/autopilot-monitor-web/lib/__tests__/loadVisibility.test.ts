import { describe, it, expect } from "vitest";
import { PageView, PageViewPerformance } from "@microsoft/applicationinsights-web";
import {
  HIDDEN_BEFORE_LOAD_PROPERTY,
  stampLoadVisibility,
  wasHiddenBeforeLoad,
  watchFirstHidden,
  type VisibilityWatcherEnv,
} from "../loadVisibility";

/**
 * Pins how the page-load timing row learns whether its tab was hidden during the load
 * (lib/loadVisibility.ts): exact from the `visibility-state` entries, only a positive answer from
 * the watcher, nothing before the load has ended, and the stamp on the timing item alone.
 */

const visible = (startTime: number) => ({ name: "visible", startTime });
const hidden = (startTime: number) => ({ name: "hidden", startTime });

describe("wasHiddenBeforeLoad with visibility-state entries", () => {
  it("a tab visible from navigation start to the end of the load is not hidden", () => {
    expect(wasHiddenBeforeLoad({ loadEventEnd: 900, visibilityEntries: [visible(0)], watcherFirstHiddenTime: Infinity })).toBe(false);
  });

  it("a tab opened or restored in the background is hidden", () => {
    expect(
      wasHiddenBeforeLoad({ loadEventEnd: 92_827, visibilityEntries: [hidden(0), visible(91_000)], watcherFirstHiddenTime: Infinity })
    ).toBe(true);
  });

  it("a tab hidden in the middle of the load is hidden", () => {
    expect(
      wasHiddenBeforeLoad({ loadEventEnd: 5_000, visibilityEntries: [visible(0), hidden(1_200), visible(3_000)], watcherFirstHiddenTime: Infinity })
    ).toBe(true);
  });

  it("a tab hidden only after the load ended is not hidden", () => {
    expect(
      wasHiddenBeforeLoad({ loadEventEnd: 900, visibilityEntries: [visible(0), hidden(900), hidden(4_000)], watcherFirstHiddenTime: Infinity })
    ).toBe(false);
  });

  it("the entries win over the watcher, which cannot see before its own start", () => {
    expect(wasHiddenBeforeLoad({ loadEventEnd: 900, visibilityEntries: [visible(0)], watcherFirstHiddenTime: 0 })).toBe(false);
  });
});

describe("wasHiddenBeforeLoad without visibility-state entries", () => {
  it("hidden when the watcher started counts as hidden since navigation start", () => {
    expect(wasHiddenBeforeLoad({ loadEventEnd: 30_000, visibilityEntries: null, watcherFirstHiddenTime: 0 })).toBe(true);
  });

  it("a change to hidden the watcher saw before the load ended is hidden", () => {
    expect(wasHiddenBeforeLoad({ loadEventEnd: 30_000, visibilityEntries: null, watcherFirstHiddenTime: 2_000 })).toBe(true);
  });

  it("a tab the watcher only saw visible is unknown, not visible", () => {
    expect(wasHiddenBeforeLoad({ loadEventEnd: 30_000, visibilityEntries: null, watcherFirstHiddenTime: Infinity })).toBeNull();
  });

  it("a change to hidden after the load ended is unknown", () => {
    expect(wasHiddenBeforeLoad({ loadEventEnd: 900, visibilityEntries: null, watcherFirstHiddenTime: 2_000 })).toBeNull();
  });
});

describe("wasHiddenBeforeLoad before the load has ended", () => {
  it.each([0, Number.NaN])("loadEventEnd %s is unknown, whatever the entries say", (loadEventEnd) => {
    expect(wasHiddenBeforeLoad({ loadEventEnd, visibilityEntries: [hidden(0)], watcherFirstHiddenTime: 0 })).toBeNull();
  });
});

describe("watchFirstHidden", () => {
  function fakeDocument(initiallyHidden: boolean) {
    let isHidden = initiallyHidden;
    const listeners: Array<(timeStamp: number) => void> = [];
    const env: VisibilityWatcherEnv = {
      isHidden: () => isHidden,
      onVisibilityChange: (listener) => listeners.push(listener),
    };
    const change = (toHidden: boolean, timeStamp: number) => {
      isHidden = toHidden;
      for (const listener of listeners) listener(timeStamp);
    };
    return { env, change };
  }

  it("starts at 0 in a hidden tab", () => {
    const { env } = fakeDocument(true);
    expect(watchFirstHidden(env)()).toBe(0);
  });

  it("stays at Infinity while a visible tab is never hidden", () => {
    const { env, change } = fakeDocument(false);
    const firstHidden = watchFirstHidden(env);
    change(false, 500);
    expect(firstHidden()).toBe(Infinity);
  });

  it("keeps the first change to hidden and ignores later ones", () => {
    const { env, change } = fakeDocument(false);
    const firstHidden = watchFirstHidden(env);
    change(true, 1_200);
    change(false, 3_000);
    change(true, 7_000);
    expect(firstHidden()).toBe(1_200);
  });
});

describe("stampLoadVisibility", () => {
  it.each([
    [true, "true"],
    [false, "false"],
  ])("puts %s on the page-load timing item as the string %s, next to the existing properties", (hiddenBeforeLoad, expected) => {
    const envelope = { baseType: PageViewPerformance.dataType, data: { isAdmin: false } as Record<string, unknown> };
    expect(stampLoadVisibility(envelope, () => hiddenBeforeLoad)).toBe(true);
    expect(envelope.data).toEqual({ isAdmin: false, [HIDDEN_BEFORE_LOAD_PROPERTY]: expected });
  });

  it("creates the property bag when the item has none", () => {
    const envelope: { baseType: string; data?: Record<string, unknown> } = { baseType: PageViewPerformance.dataType };
    stampLoadVisibility(envelope, () => true);
    expect(envelope.data).toEqual({ [HIDDEN_BEFORE_LOAD_PROPERTY]: "true" });
  });

  it("leaves the property off when the answer is unknown", () => {
    const envelope = { baseType: PageViewPerformance.dataType, data: {} };
    expect(stampLoadVisibility(envelope, () => null)).toBe(false);
    expect(envelope.data).toEqual({});
  });

  it("leaves every other item kind alone and does not ask", () => {
    const envelope = { baseType: PageView.dataType, data: {} };
    let asked = false;
    expect(
      stampLoadVisibility(envelope, () => {
        asked = true;
        return true;
      })
    ).toBe(false);
    expect(asked).toBe(false);
    expect(envelope.data).toEqual({});
  });
});
