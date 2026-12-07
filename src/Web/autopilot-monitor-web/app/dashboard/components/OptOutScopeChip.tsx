"use client";

import { useId, useRef, useState } from "react";
import { useDismissOnOutside } from "@/hooks/useDismissOnOutside";
import { SupportOnlyBadge } from "@/components/SupportOnlyBadge";

export interface OptedOutTenant {
  tenantId: string;
  domainName: string;
}

/**
 * Platform scope leaves out the sessions of tenants that withdrew detection-improvement analysis (DPA
 * purpose 4; the backend filters). Beside the session list's heading this shows a "hidden" chip whose
 * popover names those tenants and opens one for a support case, and once such a tenant is the applied
 * filter, the support-only badge. Renders nothing while no tenant has withdrawn.
 */
export function OptOutScopeChip({
  optedOutTenants,
  appliedTenantId,
  onShowTenant,
}: {
  /** The tenants that withdrew; empty for anyone without platform scope. */
  optedOutTenants: readonly OptedOutTenant[];
  /** The tenant filter in effect ("" = all tenants). */
  appliedTenantId: string;
  onShowTenant: (tenantId: string) => void;
}) {
  const applied = appliedTenantId.trim().toLowerCase();
  if (applied) {
    return optedOutTenants.some((t) => t.tenantId.toLowerCase() === applied) ? <SupportOnlyBadge /> : null;
  }
  if (optedOutTenants.length === 0) return null;
  return <HiddenTenantsChip tenants={optedOutTenants} onShowTenant={onShowTenant} />;
}

function HiddenTenantsChip({
  tenants,
  onShowTenant,
}: {
  tenants: readonly OptedOutTenant[];
  onShowTenant: (tenantId: string) => void;
}) {
  const [open, setOpen] = useState(false);
  const rootRef = useRef<HTMLDivElement>(null);
  const popoverId = useId();
  const one = tenants.length === 1;

  useDismissOnOutside(open, rootRef, () => setOpen(false));

  return (
    <div className="relative" ref={rootRef}>
      <button
        type="button"
        onClick={() => setOpen((v) => !v)}
        aria-expanded={open}
        aria-controls={popoverId}
        className={`inline-flex items-center gap-1.5 rounded-full border px-2.5 py-1 text-xs font-medium transition-colors ${
          open ? "border-gray-300 bg-gray-200 text-gray-800" : "border-gray-200 bg-gray-100 text-gray-600 hover:bg-gray-200"
        }`}
      >
        <svg className="h-3.5 w-3.5" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
          <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={1.8} d="M3.98 8.22A10.48 10.48 0 001.93 12C3.23 16.34 7.24 19.5 12 19.5c.99 0 1.95-.14 2.86-.4M6.23 6.23A10.45 10.45 0 0112 4.5c4.76 0 8.77 3.16 10.07 7.5a10.52 10.52 0 01-4.3 5.77M6.23 6.23L3 3m3.23 3.23l3.65 3.65m7.9 7.9L21 21m-3.23-3.23l-3.65-3.65m0 0a3 3 0 10-4.24-4.24m4.24 4.24L9.88 9.88" />
        </svg>
        {tenants.length} {one ? "tenant" : "tenants"} hidden
      </button>
      {open && (
        <div
          id={popoverId}
          role="dialog"
          aria-label="Hidden tenants"
          className="absolute left-0 top-full z-50 mt-2 w-[min(26rem,calc(100vw-2rem))] rounded-lg border border-gray-200 bg-white p-4 shadow-lg"
        >
          <p className="text-sm font-semibold text-gray-900">Hidden from the all-tenants view</p>
          <p className="mt-1 text-sm text-gray-600">
            {one ? "This tenant" : "These tenants"} withdrew detection-improvement analysis. Open {one ? "its" : "their"} sessions only for a support case.
          </p>
          <ul className="mt-3 max-h-64 divide-y divide-gray-100 overflow-y-auto border-t border-gray-100">
            {tenants.map((t) => (
              <li key={t.tenantId} className="flex items-center justify-between gap-3 py-2">
                <div className="min-w-0">
                  <p className="truncate text-sm font-medium text-gray-900">{t.domainName || t.tenantId}</p>
                  {t.domainName && <p className="truncate font-mono text-xs text-gray-500">{t.tenantId}</p>}
                </div>
                <button
                  type="button"
                  onClick={() => {
                    setOpen(false);
                    onShowTenant(t.tenantId);
                  }}
                  className="shrink-0 text-sm font-medium text-purple-700 hover:text-purple-900"
                >
                  Show sessions
                </button>
              </li>
            ))}
          </ul>
        </div>
      )}
    </div>
  );
}
