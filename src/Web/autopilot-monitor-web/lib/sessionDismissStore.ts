"use client";

import { useSyncExternalStore } from "react";

// Session-scoped dismissal for notices: sessionStorage is per tab, so a dismissed notice stays
// hidden across reloads in this tab but reappears in every new tab, never a permanent opt-out.
// Module-level listeners in the themeStore shape: a same-tab sessionStorage write fires no
// "storage" event, and useSyncExternalStore keeps statically prerendered markup hydration-safe
// (the server snapshot is "not dismissed").

interface SessionDismissStore {
  /** Whether the notice was dismissed in this tab. A hook: call it from a component. */
  useDismissed: () => boolean;
  dismiss: () => void;
}

export function createSessionDismissStore(key: string): SessionDismissStore {
  const listeners = new Set<() => void>();
  const getSnapshot = (): boolean => sessionStorage.getItem(key) === "1";
  const getServerSnapshot = (): boolean => false;
  const subscribe = (onStoreChange: () => void): (() => void) => {
    listeners.add(onStoreChange);
    return () => listeners.delete(onStoreChange);
  };
  return {
    useDismissed: () => useSyncExternalStore(subscribe, getSnapshot, getServerSnapshot),
    dismiss: () => {
      sessionStorage.setItem(key, "1");
      for (const listener of [...listeners]) listener();
    },
  };
}
