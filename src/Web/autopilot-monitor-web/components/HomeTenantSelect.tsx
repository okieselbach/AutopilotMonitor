"use client";

import type { TenantInfo } from "@/hooks/useTenantList";

const LABEL = "Tenant the service principal lives in";

/**
 * The home-tenant pick of a service principal. An application has no sign-in name, so there is no domain
 * Microsoft Entra could name a tenant for: the operator states the tenant. A person's form has no such pick,
 * the backend binds a person in the tenant Entra names for the domain of the name.
 */
export function HomeTenantSelect({
  tenants,
  value,
  onChange,
  className,
}: {
  tenants: readonly TenantInfo[];
  value: string;
  onChange: (tenantId: string) => void;
  /** Size and focus-ring colour of the host form; the amber border marking the extra question is fixed. */
  className: string;
}) {
  return (
    <select
      value={value}
      onChange={(e) => onChange(e.target.value)}
      aria-label={LABEL}
      className={`border border-amber-300 rounded-lg text-sm text-gray-900 bg-white focus:outline-none focus:ring-2 transition-colors ${className}`}
    >
      <option value="">{LABEL}…</option>
      {tenants.map((t) => (
        <option key={t.tenantId} value={t.tenantId}>
          {t.domainName || t.tenantId}
        </option>
      ))}
    </select>
  );
}
