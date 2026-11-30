"use client";

/**
 * Platform scope leaves out the sessions of tenants that withdrew detection-improvement analysis (DPA
 * purpose 4; the backend filters). This line says so where the list is, and marks a selected such tenant
 * as support-only. Renders nothing while no tenant has withdrawn.
 */
export function OptOutScopeNote({
  optedOutTenantIds,
  appliedTenantId,
}: {
  /** Lower-case ids of the tenants that withdrew; empty for anyone without platform scope. */
  optedOutTenantIds: ReadonlySet<string>;
  /** The tenant filter in effect ("" = all tenants). */
  appliedTenantId: string;
}) {
  const applied = appliedTenantId.trim().toLowerCase();
  if (applied) {
    if (!optedOutTenantIds.has(applied)) return null;
    return (
      <p className="mt-4 text-sm text-gray-600">
        Support only: this tenant withdrew detection-improvement analysis.
      </p>
    );
  }
  if (optedOutTenantIds.size === 0) return null;
  const count = optedOutTenantIds.size;
  const text = `Sessions of ${count} ${count === 1 ? "tenant" : "tenants"} that withdrew detection-improvement analysis are left out. Select the tenant to see them for a support case.`;
  return <p className="mt-4 text-sm text-gray-500">{text}</p>;
}
