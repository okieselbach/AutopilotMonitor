"use client";

import type { GlobalAdminRow } from "@/lib/generated/wire-types.generated";
import {
  GLOBAL_ROLES,
  GLOBAL_ROLE_LABELS,
  addedText,
  globalRoleLabel,
  isGlobalRole,
  sortGlobalUsers,
  type GlobalRole,
} from "./globalUsersLogic";

interface GlobalUserListProps {
  users: readonly GlobalAdminRow[];
  /** The signed-in user's UPN: that row shows "You" and no controls, because the backend refuses changes to one's own entry. */
  currentUserUpn?: string | null;
  /** False where the backend refuses every write (a view-as tab): all rows are read-only. */
  canMutate: boolean;
  /** The entry whose role change or removal is in flight. */
  busyUpn: string | null;
  onRoleChange: (row: GlobalAdminRow, role: GlobalRole) => void;
  onRemove: (row: GlobalAdminRow) => void;
}

const PILL = "inline-flex flex-shrink-0 items-center px-2 py-0.5 rounded text-xs font-medium";
const CONTEXT_PILL = `${PILL} bg-gray-100 border border-gray-300 text-gray-600`;
const ROLE_BADGE: Record<GlobalRole, string> = {
  GlobalAdmin: "bg-green-100 text-green-800",
  GlobalReader: "bg-gray-100 text-gray-800",
};

/**
 * The platform roles, one line each: UPN, pills, who added it, then the role as a select that saves on
 * change and a remove button. Below `sm` the UPN takes the first line in full and the rest wraps
 * beneath it, since a phone cannot hover the tooltip of a truncated UPN.
 */
export function GlobalUserList({ users, currentUserUpn, canMutate, busyUpn, onRoleChange, onRemove }: GlobalUserListProps) {
  const ownUpn = currentUserUpn?.toLowerCase();

  return (
    <ul className="border border-gray-200 rounded-lg divide-y divide-gray-100 bg-white">
      {sortGlobalUsers(users).map((row) => {
        const own = ownUpn !== undefined && row.upn.toLowerCase() === ownUpn;
        const editable = canMutate && !own;
        const busy = busyUpn === row.upn;
        const added = addedText(row);
        return (
          <li key={row.upn} className="flex min-w-0 flex-wrap items-center gap-x-2 gap-y-1 px-3 py-2 text-sm sm:flex-nowrap">
            <span
              className={`min-w-0 basis-full break-all font-medium sm:flex-1 sm:basis-auto sm:truncate sm:break-normal ${row.isEnabled ? "text-gray-900" : "text-gray-500"}`}
              title={row.upn}
            >
              {row.upn}
            </span>
            {own && <span className={CONTEXT_PILL}>You</span>}
            {!row.isEnabled && (
              <span className={`${PILL} bg-gray-200 text-gray-700`} title="A disabled entry grants nothing">
                Disabled
              </span>
            )}
            {added && (
              <span className="hidden min-w-0 max-w-[40%] truncate text-xs text-gray-400 sm:inline" title={added}>
                {added}
              </span>
            )}
            {editable && isGlobalRole(row.role) ? (
              <select
                value={row.role}
                onChange={(e) => {
                  if (isGlobalRole(e.target.value)) onRoleChange(row, e.target.value);
                }}
                disabled={busy}
                aria-label={`Platform role of ${row.upn}`}
                className="flex-shrink-0 px-2 py-1 text-sm border border-gray-300 rounded-lg bg-white text-gray-700 focus:outline-none focus:ring-2 focus:ring-sky-500 disabled:opacity-50 transition-colors"
              >
                {GLOBAL_ROLES.map((r) => (
                  <option key={r} value={r}>
                    {GLOBAL_ROLE_LABELS[r]}
                  </option>
                ))}
              </select>
            ) : (
              <span className={`${PILL} ${isGlobalRole(row.role) ? ROLE_BADGE[row.role] : "bg-gray-100 text-gray-600"}`}>
                {globalRoleLabel(row.role)}
              </span>
            )}
            {editable && (
              <button
                type="button"
                onClick={() => onRemove(row)}
                disabled={busy}
                className="flex-shrink-0 text-gray-400 transition-colors hover:text-red-600 disabled:opacity-50"
                title="Remove"
                aria-label={`Remove ${row.upn}`}
              >
                <svg className="h-4 w-4" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
                  <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M6 18L18 6M6 6l12 12" />
                </svg>
              </button>
            )}
          </li>
        );
      })}
    </ul>
  );
}
