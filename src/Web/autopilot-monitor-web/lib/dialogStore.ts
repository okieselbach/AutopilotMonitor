"use client";

import { useSyncExternalStore } from "react";
import { trackEvent } from "@/lib/appInsights";

/** Open state of a dialog the root layout mounts once. */
export interface DialogOpenState {
  open: boolean;
  /** Which trigger opened it; travels with the telemetry. */
  source: string;
}

const CLOSED: DialogOpenState = { open: false, source: "" };

/**
 * A module store for one dialog that unrelated triggers open (help menu, banners, panels, deep links): the host in
 * the root layout renders the dialog while `open`, and every trigger calls `open(source)`, which records
 * `openedEvent` with that source.
 */
export function createDialogStore(openedEvent: string) {
  let state: DialogOpenState = CLOSED;
  const listeners = new Set<() => void>();

  const set = (next: DialogOpenState): void => {
    state = next;
    for (const listener of [...listeners]) listener();
  };
  const subscribe = (onStoreChange: () => void): (() => void) => {
    listeners.add(onStoreChange);
    return () => listeners.delete(onStoreChange);
  };

  return {
    useState: (): DialogOpenState => useSyncExternalStore(subscribe, () => state, () => CLOSED),
    open: (source: string): void => {
      trackEvent(openedEvent, { source });
      set({ open: true, source });
    },
    close: (): void => set({ ...state, open: false }),
  };
}
