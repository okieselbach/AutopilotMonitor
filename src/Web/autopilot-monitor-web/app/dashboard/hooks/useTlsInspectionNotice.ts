"use client";

import { useEffect, useState } from "react";
import { api } from "@/lib/api";
import { fetchJson, type GetAccessToken } from "@/lib/apiClient";
import type { TlsInspectionResponse } from "@/lib/generated/wire-types.generated";

interface User {
  isTenantAdmin?: boolean;
  isGlobalAdmin?: boolean;
  role?: string | null;
}

/** What the dashboard's TLS-inspection notice shows. */
export interface TlsInspectionNotice {
  /** Devices that reported TLS inspection within the window; above zero. */
  devices: number;
  /** Length of that window in days. */
  windowDays: number;
}

/** Pure projection of the endpoint's body onto the notice (unit-tested); null hides it. */
export function summarizeTlsInspection(data: TlsInspectionResponse): TlsInspectionNotice | null {
  return data.recentDeviceCount > 0 ? { devices: data.recentDeviceCount, windowDays: data.recentWindowDays } : null;
}

/**
 * The dashboard's TLS-inspection notice for the signed-in tenant (GET audit/tls-inspection). Uncached
 * like the vulnerability counts: lib/cachedAuthFetch holds /api/config lookups only. Same role gate as
 * useTenantSecurityConfig. Any failure hides the notice; a token expiry reaches the user through that
 * hook's read of the same page.
 */
export function useTlsInspectionNotice(
  tenantId: string | null | undefined,
  user: User | null | undefined,
  getAccessToken: GetAccessToken,
): TlsInspectionNotice | null {
  const [notice, setNotice] = useState<TlsInspectionNotice | null>(null);
  // Primitives only: the user object's identity flips when AuthContext swaps the prefetched user.
  const canRead = !!user && (!!user.isTenantAdmin || !!user.isGlobalAdmin || user.role != null);

  useEffect(() => {
    if (!tenantId || !canRead) return;
    const load = async () => {
      try {
        const data = await fetchJson<TlsInspectionResponse>(api.distress.tlsInspection(), getAccessToken);
        setNotice(summarizeTlsInspection(data));
      } catch {
        setNotice(null);
      }
    };
    void load();
  }, [tenantId, canRead, getAccessToken]);

  return notice;
}
