"use client";

import { useCallback, useEffect, useState } from "react";
import { api } from "@/lib/api";
import { TokenExpiredError } from "@/lib/authenticatedFetch";
import { fetchJson } from "@/lib/apiClient";
import type { OpsEventListResponse } from "@/lib/generated/wire-types.generated";
import { deriveOpsRunStatus, type OpsRunLifecycle, type OpsRunStatus } from "./opsRunStatus";

/**
 * Status of a background run that reports through ops events (deriveOpsRunStatus decides it). `lifecycle` must be a
 * stable reference (module constant). The status loads once and on `refresh`.
 */
export function useOpsRunStatus(
  getAccessToken: (forceRefresh?: boolean) => Promise<string | null>,
  setError: (error: string | null) => void,
  lifecycle: OpsRunLifecycle,
): { status: OpsRunStatus; refresh: () => void } {
  const [status, setStatus] = useState<OpsRunStatus>({ kind: "loading" });
  const [refreshKey, setRefreshKey] = useState(0);

  const fetchStatus = useCallback(async () => {
    try {
      const data = await fetchJson<OpsEventListResponse>(
        api.opsEvents.list(lifecycle.category, { pageSize: 100 }),
        getAccessToken,
      );
      setStatus(deriveOpsRunStatus(data.events ?? [], lifecycle, Date.now()));
    } catch (err) {
      if (err instanceof TokenExpiredError) {
        setError("Session expired; reload the page and try again.");
      }
      // Non-auth failures degrade silently — the run status is auxiliary to the page.
      setStatus({ kind: "none" });
    }
  }, [getAccessToken, setError, lifecycle]);

  useEffect(() => {
    const run = async () => {
      await fetchStatus();
    };
    void run();
  }, [fetchStatus, refreshKey]);

  const refresh = useCallback(() => setRefreshKey((k) => k + 1), []);
  return { status, refresh };
}
