import { SHARED_MANIFEST } from "@/lib/generated/shared-manifests.generated";
import type { GlobalAdminRow } from "@/lib/generated/wire-types.generated";

/** A platform role as the backend names it (Constants.GlobalRoles, carried by the shared manifest). */
export type GlobalRole = (typeof SHARED_MANIFEST.globalRoles)[number];

export const GLOBAL_ROLES: readonly GlobalRole[] = SHARED_MANIFEST.globalRoles;

/** What a new entry gets unless the form says otherwise: the backend's default, least privilege. */
export const DEFAULT_GLOBAL_ROLE: GlobalRole = "GlobalReader";

export const GLOBAL_ROLE_LABELS: Record<GlobalRole, string> = {
  GlobalAdmin: "Global Admin",
  GlobalReader: "Global Reader",
};

const ROLE_ORDER: Record<GlobalRole, number> = { GlobalAdmin: 0, GlobalReader: 1 };

// A role change takes effect at once, so the question names what the new role can do.
const ROLE_CHANGE_QUESTIONS: Record<GlobalRole, (upn: string) => string> = {
  GlobalAdmin: (upn) => `Make ${upn} a Global Admin? Global Admins can change every tenant and the platform settings.`,
  GlobalReader: (upn) => `Make ${upn} a Global Reader? They keep read access to every tenant but can no longer change anything.`,
};

export function isGlobalRole(value: string): value is GlobalRole {
  return (GLOBAL_ROLES as readonly string[]).includes(value);
}

/** The label of a stored role; a value outside the vocabulary shows as stored. */
export function globalRoleLabel(role: string): string {
  return isGlobalRole(role) ? GLOBAL_ROLE_LABELS[role] : role;
}

/** Global Admins first, then Global Readers, then anything unknown; alphabetical by UPN within each. */
export function sortGlobalUsers(rows: readonly GlobalAdminRow[]): GlobalAdminRow[] {
  const rank = (row: GlobalAdminRow) => (isGlobalRole(row.role) ? ROLE_ORDER[row.role] : GLOBAL_ROLES.length);
  return [...rows].sort((a, b) => rank(a) - rank(b) || a.upn.localeCompare(b.upn));
}

/**
 * "Added <date> by <upn>". A row written by hand into the table has no AddedDate (it reads as
 * DateTime.MinValue) and often no AddedBy: each missing part is left out, null when both are.
 */
export function addedText(row: GlobalAdminRow): string | null {
  const at = new Date(row.addedDate);
  const date = Number.isNaN(at.getTime()) || at.getUTCFullYear() <= 1 ? null : at.toLocaleDateString();
  const by = row.addedBy?.trim() || null;
  if (date && by) return `Added ${date} by ${by}`;
  if (date) return `Added ${date}`;
  return by ? `Added by ${by}` : null;
}

export function roleChangeQuestion(upn: string, role: GlobalRole): string {
  return ROLE_CHANGE_QUESTIONS[role](upn);
}

export function removeQuestion(row: GlobalAdminRow): string {
  return `Remove ${row.upn} as ${globalRoleLabel(row.role)}? Their tenant memberships and delegated access stay as they are.`;
}
