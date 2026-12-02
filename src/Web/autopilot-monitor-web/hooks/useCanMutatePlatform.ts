"use client";

import { useAuth } from "@/contexts/AuthContext";
import { canMutatePlatform } from "@/lib/tenantScope";

/**
 * True only for a real platform Global Admin — the single signal that gates every MUTATING control in
 * the cross-tenant /admin area. A read-only Global Reader reaches these pages (view scope via
 * hasGlobalScope) but must NOT be able to block/kill devices, trigger maintenance, edit tenants, etc.
 * The backend also enforces this (GlobalAdminOnly → 403); this hook is the UI read-only contract, and
 * {@link canMutatePlatform} the tested rule behind it.
 */
export function useCanMutatePlatform(): boolean {
  const { user } = useAuth();
  return canMutatePlatform(user);
}
