"use client";

import { useSyncExternalStore } from "react";

function subscribe(onStoreChange: () => void): () => void {
  window.addEventListener("hashchange", onStoreChange);
  return () => window.removeEventListener("hashchange", onStoreChange);
}

/**
 * The URL fragment, read as an external store: null in the statically exported HTML (the fragment is not known
 * yet, so a page does not flash a "no link" state before hydration), the real value after it, and again after
 * every hashchange. Pages whose links carry their target or a secret in the fragment read it here (the push
 * receiver's entry links, the e-mail updates links), because a fragment never reaches a server log or a Referer.
 */
export function useLocationHash(): string | null {
  return useSyncExternalStore(subscribe, () => window.location.hash, () => null);
}
