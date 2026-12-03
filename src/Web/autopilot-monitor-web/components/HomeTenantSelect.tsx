"use client";

import { useTenantList } from "@/hooks/useTenantList";

/**
 * The home-tenant pick of a grant form. A person's form shows it only after the backend answered
 * 422 HomeTenantUnresolved: the UPN never signed in and its domain belongs to no onboarded tenant, the
 * one case the identity binding cannot resolve by itself. A service principal has neither a sign-in
 * history nor a UPN domain, so its form always shows it.
 *
 * Mount it only while the pick is needed: the tenant list loads on mount, from the cache the tenant
 * selectors share.
 */
export function HomeTenantSelect({
  value,
  onChange,
  servicePrincipal = false,
  className,
}: {
  value: string;
  onChange: (tenantId: string) => void;
  servicePrincipal?: boolean;
  /** Size and focus-ring colour of the host form; the amber border marking the extra question is fixed. */
  className: string;
}) {
  const tenants = useTenantList(true);
  const label = servicePrincipal ? "Tenant the service principal lives in" : "Home tenant of the person";

  return (
    <select
      value={value}
      onChange={(e) => onChange(e.target.value)}
      aria-label={label}
      className={`border border-amber-300 rounded-lg text-sm text-gray-900 bg-white focus:outline-none focus:ring-2 transition-colors ${className}`}
    >
      <option value="">{servicePrincipal ? `${label}…` : "Home tenant they sign in from…"}</option>
      {tenants.map((t) => (
        <option key={t.tenantId} value={t.tenantId}>
          {t.domainName || t.tenantId}
        </option>
      ))}
    </select>
  );
}
