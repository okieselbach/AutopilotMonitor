import type { AdminIdentityBinding } from "@/lib/generated/wire-types.generated";

/**
 * The Entra identity (home tenant + object id) a cross-tenant-role UPN is bound to, as returned by
 * /api/global/identity-bindings (camelCase JSON). A grant is only usable from this identity: the backend
 * refuses tokens whose tid/oid do not match. Maintained automatically: a grant binds the name in the tenant
 * Microsoft Entra names for its domain, and the first sign-in from there pins the object id.
 */
export type IdentityBinding = AdminIdentityBinding;

const GUID_RE = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** True for a canonical GUID string (what Entra tenant and object ids look like). */
export function isGuid(value: string): boolean {
  return GUID_RE.test(value.trim());
}

const sameId = (a: string, b: string) => a.trim().toLowerCase() === b.trim().toLowerCase();

/** The success line of a grant: its text, and null as `timeout` when it has to stay on screen. */
export interface GrantNote {
  text: string;
  timeout: null | undefined;
}

/**
 * What a grant form shows once the backend bound the name: what was done, then the tenant it was bound in.
 * Always with the tenant id. The label is the domain of the tenant's first sign-in, so for a tenant that merely
 * sounds alike it would repeat what the operator typed. A tenant missing from a loaded tenant list is not
 * onboarded; that line stays until the operator goes on, because it is how a mistyped domain shows.
 */
export function grantNote(
  done: string,
  homeTenantId: string,
  tenants: readonly { tenantId: string; domainName: string }[],
): GrantNote {
  // Without a tenant in the answer the line says only what was done.
  if (!homeTenantId) return { text: done, timeout: undefined };
  const tenant = tenants.find((t) => sameId(t.tenantId, homeTenantId));
  if (tenant) {
    const named = tenant.domainName ? `${tenant.domainName} (${homeTenantId})` : `tenant ${homeTenantId}`;
    return { text: `${done} Bound to ${named}.`, timeout: undefined };
  }
  // An empty list has not loaded: it says nothing about any tenant.
  const notOnboarded = tenants.length > 0 ? " (not onboarded)" : "";
  return { text: `${done} Bound to tenant ${homeTenantId}${notOnboarded}.`, timeout: null };
}

/**
 * The object id a rebind form holds: what the operator typed there (`typed`, null while the field is
 * untouched), else the stored one, but only while the tenant in the form is the binding's own. The stored
 * object id names the account in the stored tenant; sent with another tenant it would state an account that
 * tenant does not have, and the backend refuses it.
 */
export function rebindObjectId(
  binding: Pick<IdentityBinding, "tenantId" | "objectId">,
  tenantId: string,
  typed: string | null,
): string {
  if (typed !== null) return typed;
  return sameId(tenantId, binding.tenantId) ? binding.objectId : "";
}
