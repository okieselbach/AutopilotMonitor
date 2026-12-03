"use client";

import { useEffect, useState } from "react";
import { useAuth } from "@/contexts/AuthContext";
import { useAuthenticatedFetch } from "@/hooks/useAuthenticatedFetch";
import { useCanMutatePlatform } from "@/hooks/useCanMutatePlatform";
import { ApiError, apiErrorText, fetchOk, jsonBody } from "@/lib/apiClient";
import { api } from "@/lib/api";
import { HOME_TENANT_UNRESOLVED } from "@/lib/identityBinding";
import { HomeTenantSelect } from "@/components/HomeTenantSelect";
import { SectionCardHeader } from "@/components/SectionCardHeader";
import type {
  AddGlobalAdminRequest,
  GetGlobalAdminsResponse,
  GlobalAdminRow,
  UpdateGlobalAdminRoleRequest,
} from "@/lib/generated/wire-types.generated";
import { GlobalUserList } from "./GlobalUserList";
import {
  DEFAULT_GLOBAL_ROLE,
  GLOBAL_ROLES,
  GLOBAL_ROLE_LABELS,
  isGlobalRole,
  removeQuestion,
  roleChangeQuestion,
  type GlobalRole,
} from "./globalUsersLogic";

/**
 * Global-Admin management of the platform roles (D-461): grant a person Global Admin or Global Reader,
 * change the role, remove it. Writes go through /api/auth/global-admins (GlobalAdminOnly); the backend
 * binds the person's identity before it writes the role (D-458) and records every change as a
 * PlatformRoleChanged ops event.
 */
export function SectionGlobalUsers() {
  const { getAccessToken, user } = useAuth();
  const canMutate = useCanMutatePlatform();
  const list = useAuthenticatedFetch<GetGlobalAdminsResponse>();
  const { execute: load } = list;

  const [error, setError] = useState<string | null>(null);
  const [successMessage, setSuccessMessage] = useState<string | null>(null);
  const [newUpn, setNewUpn] = useState("");
  const [newRole, setNewRole] = useState<GlobalRole>(DEFAULT_GLOBAL_ROLE);
  // Only shown after the backend answered 422 HomeTenantUnresolved (UPN never signed in AND its domain
  // belongs to no onboarded tenant) — the one case the identity binding cannot be resolved automatically.
  const [needHomeTenant, setNeedHomeTenant] = useState(false);
  const [homeTenantPick, setHomeTenantPick] = useState("");
  const [adding, setAdding] = useState(false);
  const [busyUpn, setBusyUpn] = useState<string | null>(null);

  useEffect(() => {
    void load(api.globalAdmins.list());
  }, [load]);

  const reload = () => load(api.globalAdmins.list(), undefined, { silent: true });

  const flash = (msg: string) => {
    setSuccessMessage(msg);
    setTimeout(() => setSuccessMessage(null), 3000);
  };

  const handleAdd = async () => {
    const upn = newUpn.trim();
    if (!upn || (needHomeTenant && !homeTenantPick)) return;
    setAdding(true);
    setError(null);
    try {
      try {
        await fetchOk(api.globalAdmins.add(), getAccessToken, {
          method: "POST",
          body: jsonBody<AddGlobalAdminRequest>({
            upn,
            role: newRole,
            homeTenantId: needHomeTenant ? homeTenantPick : undefined,
          }),
        });
      } catch (err) {
        if (err instanceof ApiError && err.status === 422 && err.code === HOME_TENANT_UNRESOLVED) setNeedHomeTenant(true);
        throw err;
      }
      flash(`${upn} is now ${GLOBAL_ROLE_LABELS[newRole]}.`);
      setNewUpn("");
      setNewRole(DEFAULT_GLOBAL_ROLE);
      setNeedHomeTenant(false);
      setHomeTenantPick("");
      await reload();
    } catch (err) {
      setError(apiErrorText(err, "Failed to add the role"));
    } finally {
      setAdding(false);
    }
  };

  // Saves on change, after a confirmation naming what the new role can do.
  const handleRoleChange = async (row: GlobalAdminRow, role: GlobalRole) => {
    if (role === row.role || !confirm(roleChangeQuestion(row.upn, role))) return;
    setBusyUpn(row.upn);
    setError(null);
    try {
      await fetchOk(api.globalAdmins.update(row.upn), getAccessToken, {
        method: "PATCH",
        body: jsonBody<UpdateGlobalAdminRoleRequest>({ role }),
      });
      flash(`${row.upn} is now ${GLOBAL_ROLE_LABELS[role]}.`);
      await reload();
    } catch (err) {
      setError(apiErrorText(err, "Failed to change the role"));
    } finally {
      setBusyUpn(null);
    }
  };

  const handleRemove = async (row: GlobalAdminRow) => {
    if (!confirm(removeQuestion(row))) return;
    setBusyUpn(row.upn);
    setError(null);
    try {
      await fetchOk(api.globalAdmins.remove(row.upn), getAccessToken, { method: "DELETE" });
      flash(`Removed ${row.upn}.`);
      await reload();
    } catch (err) {
      setError(apiErrorText(err, "Failed to remove the role"));
    } finally {
      setBusyUpn(null);
    }
  };

  const users = list.data?.admins ?? [];
  const shownError = error ?? list.error;

  return (
    <div className="bg-white rounded-lg shadow">
      <SectionCardHeader
        tone="skyIndigo"
        iconPath="M9 12l2 2 4-4m5.618-4.016A11.955 11.955 0 0112 2.944a11.955 11.955 0 01-8.618 3.04A12.02 12.02 0 003 9c0 5.591 3.824 10.29 9 11.622 5.176-1.332 9-6.03 9-11.622 0-1.042-.133-2.052-.382-3.016z"
        title="Global Users"
        subtitle="Who holds a platform role: Global Admins manage every tenant and the platform, Global Readers see every tenant read-only. Every change is recorded as an ops event."
      />

      <div className="p-6 space-y-4">
        {successMessage && (
          <div className="bg-green-50 border border-green-200 rounded-lg p-4 flex items-center space-x-3">
            <svg className="w-5 h-5 text-green-600" fill="none" stroke="currentColor" viewBox="0 0 24 24">
              <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M5 13l4 4L19 7" />
            </svg>
            <span className="text-green-800 font-medium">{successMessage}</span>
          </div>
        )}
        {shownError && (
          <div className="bg-red-50 border border-red-200 rounded-lg p-4 flex items-center space-x-3">
            <svg className="w-5 h-5 text-red-600" fill="none" stroke="currentColor" viewBox="0 0 24 24">
              <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M6 18L18 6M6 6l12 12" />
            </svg>
            <span className="text-red-800">{shownError}</span>
          </div>
        )}

        {canMutate && (
          <div className="bg-sky-50 border border-sky-200 rounded-lg p-4 space-y-3">
            <p className="text-sm font-medium text-sky-800">Add a person</p>
            <div className="flex flex-col gap-2 sm:flex-row sm:flex-wrap">
              <input
                type="email"
                value={newUpn}
                onChange={(e) => setNewUpn(e.target.value)}
                onKeyDown={(e) => {
                  if (e.key === "Enter") {
                    e.preventDefault();
                    void handleAdd();
                  }
                }}
                placeholder="user@domain.com"
                aria-label="UPN of the person"
                autoComplete="off"
                className="flex-1 min-w-0 px-4 py-2 border border-gray-300 rounded-lg text-sm text-gray-900 placeholder-gray-500 focus:outline-none focus:ring-2 focus:ring-sky-500 focus:border-sky-500 transition-colors"
              />
              <select
                value={newRole}
                onChange={(e) => {
                  if (isGlobalRole(e.target.value)) setNewRole(e.target.value);
                }}
                aria-label="Platform role"
                className="px-3 py-2 border border-gray-300 rounded-lg text-sm text-gray-900 bg-white focus:outline-none focus:ring-2 focus:ring-sky-500 transition-colors"
              >
                {GLOBAL_ROLES.map((r) => (
                  <option key={r} value={r}>
                    {GLOBAL_ROLE_LABELS[r]}
                  </option>
                ))}
              </select>
              {needHomeTenant && (
                <HomeTenantSelect
                  value={homeTenantPick}
                  onChange={setHomeTenantPick}
                  className="flex-1 min-w-0 px-3 py-2 focus:ring-sky-500"
                />
              )}
              <button
                onClick={() => void handleAdd()}
                disabled={adding || !newUpn.trim() || (needHomeTenant && !homeTenantPick)}
                className="px-6 py-2 bg-sky-600 text-white rounded-lg hover:bg-sky-700 disabled:opacity-50 disabled:cursor-not-allowed transition-colors flex items-center justify-center space-x-2"
              >
                {adding ? (
                  <>
                    <div className="animate-spin rounded-full h-4 w-4 border-b-2 border-white" />
                    <span>Adding…</span>
                  </>
                ) : (
                  <span>Add</span>
                )}
              </button>
            </div>
            <p className="text-xs text-sky-700">
              The role is bound to the person&rsquo;s own tenant and account automatically. Nobody can change their own
              entry.
            </p>
          </div>
        )}

        {list.data === null && !list.error ? (
          <div className="flex items-center justify-center py-8">
            <div className="animate-spin rounded-full h-6 w-6 border-b-2 border-sky-600" />
            <span className="ml-3 text-sm text-gray-500">Loading platform roles…</span>
          </div>
        ) : users.length > 0 ? (
          <GlobalUserList
            users={users}
            currentUserUpn={user?.upn}
            canMutate={canMutate}
            busyUpn={busyUpn}
            onRoleChange={(row, role) => void handleRoleChange(row, role)}
            onRemove={(row) => void handleRemove(row)}
          />
        ) : (
          list.data !== null && <p className="text-sm text-gray-500 py-4 text-center">Nobody holds a platform role.</p>
        )}
      </div>
    </div>
  );
}
