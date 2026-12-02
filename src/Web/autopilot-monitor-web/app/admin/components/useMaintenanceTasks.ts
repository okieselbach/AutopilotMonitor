"use client";

import { useCallback, useEffect, useState } from "react";
import { api } from "@/lib/api";
import { apiErrorText, fetchJson, type GetAccessToken } from "@/lib/apiClient";
import type { MaintenanceTasksResponse } from "@/lib/generated/wire-types.generated";
import { isQueuedPending, shouldPoll, type QueuedRun } from "./maintenanceTaskSelection";

/** A run takes seconds to minutes; while one is active or awaited the card follows it on its own. */
const POLL_MS = 15_000;

export interface MaintenanceTasksState {
  data: MaintenanceTasksResponse | null;
  /** When `data` was fetched; relative times read against it, so render stays pure. */
  fetchedAtMs: number;
  /** The last load failed; `data` keeps the list of the load before. */
  error: string | null;
  /** The run this page queued that GET has not shown yet. */
  queued: QueuedRun | null;
  /** The latest run this page queued. */
  ownRunId: string | null;
  refresh: () => void;
  /** After a 202: follow the queued run until GET shows it. */
  trackQueued: (runId: string) => void;
}

/**
 * GET maintenance/tasks for the maintenance card: loaded once, then every 15 s while a run holds the lease or a run
 * this page queued has not shown up yet; otherwise nothing changes on its own and the poll stops.
 */
export function useMaintenanceTasks(getAccessToken: GetAccessToken): MaintenanceTasksState {
  const [snapshot, setSnapshot] = useState<{ data: MaintenanceTasksResponse; fetchedAtMs: number } | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [queued, setQueued] = useState<QueuedRun | null>(null);
  const [ownRunId, setOwnRunId] = useState<string | null>(null);
  const [refreshKey, setRefreshKey] = useState(0);

  useEffect(() => {
    // A newer load supersedes this one (poll tick, refresh, unmount): its answer is dropped.
    let current = true;
    const load = async () => {
      try {
        const data = await fetchJson<MaintenanceTasksResponse>(api.maintenance.tasks(), getAccessToken);
        if (!current) return;
        const nowMs = Date.now();
        setSnapshot({ data, fetchedAtMs: nowMs });
        setError(null);
        setQueued((q) => (q && isQueuedPending(data, q, nowMs) ? q : null));
      } catch (err) {
        if (!current) return;
        const nowMs = Date.now();
        setError(apiErrorText(err, "Failed to load the maintenance tasks."));
        setQueued((q) => (q && isQueuedPending(null, q, nowMs) ? q : null));
      }
    };
    void load();
    return () => {
      current = false;
    };
  }, [getAccessToken, refreshKey]);

  const polling = shouldPoll(snapshot?.data ?? null, queued);
  useEffect(() => {
    if (!polling) return;
    const timer = setInterval(() => setRefreshKey((k) => k + 1), POLL_MS);
    return () => clearInterval(timer);
  }, [polling]);

  const refresh = useCallback(() => setRefreshKey((k) => k + 1), []);
  const trackQueued = useCallback((runId: string) => {
    setQueued({ runId, sinceMs: Date.now() });
    setOwnRunId(runId);
    setRefreshKey((k) => k + 1);
  }, []);

  return {
    data: snapshot?.data ?? null,
    fetchedAtMs: snapshot?.fetchedAtMs ?? 0,
    error,
    queued,
    ownRunId,
    refresh,
    trackQueued,
  };
}
