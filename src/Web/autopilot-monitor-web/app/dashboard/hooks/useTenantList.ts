"use client";

import { useEffect, useState } from "react";
import { api } from "@/lib/api";
import { cachedAuthFetchJson, TENANT_LIST_TTL_MS } from "@/lib/cachedAuthFetch";

export interface TenantListItem {
  tenantId: string;
  domainName: string;
  /** Withdrew detection-improvement analysis: platform scope leaves the tenant's sessions out. */
  detectionImprovementOptOut?: boolean;
}

/**
 * Fetches the tenant list used for fuzzy-search autocomplete when Global Admin mode is active.
 * Returns an empty array when not in global admin mode.
 * Swallows errors (non-critical — autocomplete just won't work).
 */
export function useTenantList(
  globalAdminMode: boolean,
  getAccessToken: (forceRefresh?: boolean) => Promise<string | null>,
): TenantListItem[] {
  const [tenantList, setTenantList] = useState<TenantListItem[]>([]);

  useEffect(() => {
    let cancelled = false;
    const run = async () => {
      if (!globalAdminMode) {
        setTenantList([]);
        return;
      }
      try {
        // config/all is a bare array of tenant configurations (deliberately untyped, D-043).
        type ConfigRow = { tenantId?: string; domainName?: string; detectionImprovementOptOut?: boolean };
        const configs = await cachedAuthFetchJson<ConfigRow[]>(api.config.all(), getAccessToken, { ttlMs: TENANT_LIST_TTL_MS });
        if (cancelled) return;
        setTenantList(
          configs
            .filter((c): c is ConfigRow & { tenantId: string; domainName: string } => !!c.tenantId && !!c.domainName)
            .map((c) => ({
              tenantId: c.tenantId,
              domainName: c.domainName,
              detectionImprovementOptOut: c.detectionImprovementOptOut === true,
            }))
        );
      } catch {
        // Non-critical — tenant autocomplete just won't work
      }
    };
    void run();
    return () => { cancelled = true; };
  }, [globalAdminMode, getAccessToken]);

  return tenantList;
}
