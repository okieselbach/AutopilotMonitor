/**
 * Whether the document load was watched by anyone. A tab opened in the background, restored at
 * browser start or prerendered loads while hidden; the browser deprioritises it, so its `load`
 * event can come minutes late although nobody waited. The page-load timing row (`browserTimings`)
 * therefore carries `hiddenBeforeLoad`, and the page-load alert counts only loads without it.
 *
 * "Hidden" means hidden at any moment between navigation start and the end of the load event —
 * the span `browserTimings.totalDuration` measures (the SDK takes the navigation entry's
 * `duration`, which ends at `loadEventEnd`).
 *
 * Sources, in order:
 * - the `visibility-state` performance entries (Chromium): the initial state at time 0 and every
 *   change since, so the answer is exact either way;
 * - elsewhere a watcher started with the SDK: hidden when it started counts as hidden since
 *   navigation start (as web-vitals assumes), and a change to hidden it sees before the load ended
 *   counts too. A tab visible when the watcher started may still have been hidden earlier, so the
 *   watcher reports only `true` and leaves the property off otherwise.
 *
 * Pure decision plus thin browser adapters, so the decision is unit tested without a DOM
 * (loadVisibility.test.ts).
 */

/** Custom dimension on the page-load timing item: "true" or "false"; absent when unknown. */
export const HIDDEN_BEFORE_LOAD_PROPERTY = "hiddenBeforeLoad";

/** SDK `baseType` of the page-load timing item (`browserTimings`). */
const PAGE_VIEW_PERFORMANCE_BASE_TYPE = "PageviewPerformanceData";

export interface VisibilityStateEntryLike {
  /** "visible" or "hidden". */
  name: string;
  startTime: number;
}

export interface LoadVisibilityInput {
  /** `loadEventEnd` of the navigation entry, in ms since the time origin; 0 while the load has not ended. */
  loadEventEnd: number;
  /** The document's `visibility-state` entries; null where the browser does not record them. */
  visibilityEntries: readonly VisibilityStateEntryLike[] | null;
  /** When the watcher first saw the tab hidden: 0 when hidden at its start, Infinity when never. */
  watcherFirstHiddenTime: number;
}

/** true or false where it is known; null when the load has not ended or the browser cannot tell. */
export function wasHiddenBeforeLoad(input: LoadVisibilityInput): boolean | null {
  if (!(input.loadEventEnd > 0)) return null;
  if (input.visibilityEntries) {
    return input.visibilityEntries.some((entry) => entry.name === "hidden" && entry.startTime < input.loadEventEnd);
  }
  return input.watcherFirstHiddenTime < input.loadEventEnd ? true : null;
}

export interface VisibilityWatcherEnv {
  isHidden: () => boolean;
  /** Registers a listener for every visibility change; it receives the event's timestamp (ms since the time origin). */
  onVisibilityChange: (listener: (timeStamp: number) => void) => void;
}

/** Records the first moment the tab is seen hidden, from now on. */
export function watchFirstHidden(env: VisibilityWatcherEnv): () => number {
  let firstHiddenTime = env.isHidden() ? 0 : Infinity;
  env.onVisibilityChange((timeStamp) => {
    if (firstHiddenTime === Infinity && env.isHidden()) firstHiddenTime = timeStamp;
  });
  return () => firstHiddenTime;
}

/** The fields of an ITelemetryItem the stamp reads and writes; `data` becomes `customDimensions`. */
export interface TelemetryEnvelopeLike {
  baseType?: string;
  data?: Record<string, unknown>;
}

/**
 * For `addTelemetryInitializer`: puts `hiddenBeforeLoad` on the page-load timing item when the
 * answer is known. Other item kinds are left alone. Returns true when it stamped, for the tests.
 */
export function stampLoadVisibility(envelope: TelemetryEnvelopeLike, hiddenBeforeLoad: () => boolean | null): boolean {
  if (envelope.baseType !== PAGE_VIEW_PERFORMANCE_BASE_TYPE) return false;
  const hidden = hiddenBeforeLoad();
  if (hidden === null) return false;
  envelope.data = Object.assign(envelope.data ?? {}, { [HIDDEN_BEFORE_LOAD_PROPERTY]: String(hidden) });
  return true;
}

/**
 * Starts the watcher and returns the reader the initializer calls when the SDK sends the timing
 * item. Call it before the SDK is loaded, so the watcher covers as much of the load as it can.
 */
export function browserLoadVisibility(): () => boolean | null {
  const watcherFirstHiddenTime = watchFirstHidden({
    isHidden: () => document.visibilityState === "hidden",
    onVisibilityChange: (listener) =>
      document.addEventListener("visibilitychange", (event) => listener(event.timeStamp), true),
  });
  const recordsVisibilityState =
    typeof PerformanceObserver !== "undefined" &&
    (PerformanceObserver.supportedEntryTypes ?? []).includes("visibility-state");

  return () => {
    const navigation = performance.getEntriesByType("navigation")[0] as PerformanceNavigationTiming | undefined;
    return wasHiddenBeforeLoad({
      loadEventEnd: navigation?.loadEventEnd ?? 0,
      visibilityEntries: recordsVisibilityState ? performance.getEntriesByType("visibility-state") : null,
      watcherFirstHiddenTime: watcherFirstHiddenTime(),
    });
  };
}
