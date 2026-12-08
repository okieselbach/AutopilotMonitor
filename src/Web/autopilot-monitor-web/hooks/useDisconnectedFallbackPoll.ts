"use client";

import { useEffect } from "react";
import { useLatest } from "./useLatest";

/** How often a live view re-reads while it has no live connection. */
const FALLBACK_POLL_MS = 30_000;

/**
 * Re-reads every 30 s while the tab has no live connection, so a view still moves when pushes
 * cannot arrive: a network that blocks the live-update service (the tab gave up starting), or a
 * reconnect that takes longer. Ticks of a hidden tab are skipped; a parked tab re-reads through
 * useSignalRResync when it resumes. The interval exists only while `enabled` and disconnected, so
 * a connected tab never polls. `onPoll` is read at each tick and may decide to skip (a finished
 * session, no initial fetch yet).
 */
export function useDisconnectedFallbackPoll(isConnected: boolean, enabled: boolean, onPoll: () => void): void {
  const onPollRef = useLatest(onPoll);
  useEffect(() => {
    if (isConnected || !enabled) return;
    const interval = setInterval(() => {
      if (document.visibilityState !== "visible") return;
      onPollRef.current();
    }, FALLBACK_POLL_MS);
    return () => clearInterval(interval);
  }, [isConnected, enabled, onPollRef]);
}
