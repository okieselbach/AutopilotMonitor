"use client";

import { useEffect, useRef } from "react";
import { useLatest } from "@/hooks/useLatest";

/**
 * Acts on a deep-link query parameter (`?whats-new=`, `?setup-guide=`, `?email-updates=`) once each time it
 * arrives, not only on the first mount: a portal link opened without a session goes through the sign-in, which
 * lands on the origin root and reaches the link again by a client-side navigation, where the root layout stays
 * mounted. `ready` holds it back until the page may act (a protected page waits for the session, so nothing opens
 * before the sign-in redirect or counts twice); the parameter leaving the URL re-arms it.
 */
export function useDeepLink<T>(requested: T | null, ready: boolean, onArrive: (value: T) => void): void {
  const handled = useRef(false);
  const latest = useLatest(onArrive);

  useEffect(() => {
    if (requested === null) {
      handled.current = false;
      return;
    }
    if (handled.current || !ready) return;
    handled.current = true;
    latest.current(requested);
  }, [requested, ready, latest]);
}
