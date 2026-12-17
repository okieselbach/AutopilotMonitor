"use client";

import { useEffect, useState } from "react";
import { useAuth } from "@/contexts/AuthContext";
import { api } from "@/lib/api";
import { fetchJson } from "@/lib/apiClient";
import { cachedAuthFetchJson, FEATURE_FLAGS_TTL_MS } from "@/lib/cachedAuthFetch";
import type { PeerBenchmarkResponse, TenantFeatureFlagsResponse } from "@/lib/generated/wire-types.generated";

/**
 * Whether the caller sees the peer benchmark for `tenantId`, from the tenant's feature flags (shared
 * feature-flags cache). Null while unknown or without a tenant; a failed read counts as not visible,
 * so nothing of the comparison appears and its route is never asked.
 */
export function usePeerBenchmarkVisible(tenantId: string | null): boolean | null {
  const { getAccessToken } = useAuth();
  const [result, setResult] = useState<{ tenantId: string; visible: boolean } | null>(null);

  useEffect(() => {
    if (!tenantId) return;
    let cancelled = false;
    const run = async () => {
      let visible = false;
      try {
        const flags = await cachedAuthFetchJson<TenantFeatureFlagsResponse>(
          api.config.featureFlags(tenantId), getAccessToken, { ttlMs: FEATURE_FLAGS_TTL_MS });
        visible = flags.peerBenchmarkVisible === true;
      } catch {
        // Fail closed: without flags there is no comparison.
      }
      if (!cancelled) setResult({ tenantId, visible });
    };
    void run();
    return () => { cancelled = true; };
  }, [tenantId, getAccessToken]);

  if (!tenantId) return null;
  return result?.tenantId === tenantId ? result.visible : null;
}

export type PeerBenchmarkState =
  /** No endpoint: the comparison is not visible here, or no single tenant is in view. */
  | { status: "off" }
  | { status: "loading" }
  | { status: "ready"; data: PeerBenchmarkResponse }
  /** Refused or failed: the places that show the comparison stay away. */
  | { status: "unavailable" };

/** The peer benchmark behind `endpoint` (lib/scopedApi or lib/api), read only while one is given. */
export function usePeerBenchmark(endpoint: string | null): PeerBenchmarkState {
  const { getAccessToken } = useAuth();
  const [result, setResult] = useState<{ endpoint: string; state: PeerBenchmarkState } | null>(null);

  useEffect(() => {
    if (!endpoint) return;
    let cancelled = false;
    const run = async () => {
      let state: PeerBenchmarkState;
      try {
        const data = await fetchJson<PeerBenchmarkResponse>(endpoint, getAccessToken);
        state = data?.success ? { status: "ready", data } : { status: "unavailable" };
      } catch {
        // Fail soft like the other Fleet Health sections: the comparison stays away.
        state = { status: "unavailable" };
      }
      if (!cancelled) setResult({ endpoint, state });
    };
    void run();
    return () => { cancelled = true; };
  }, [endpoint, getAccessToken]);

  if (!endpoint) return { status: "off" };
  return result?.endpoint === endpoint ? result.state : { status: "loading" };
}
