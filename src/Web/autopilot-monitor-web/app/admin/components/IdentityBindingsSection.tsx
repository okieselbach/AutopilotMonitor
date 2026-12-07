"use client";

import { useCallback, useState } from "react";
import { api } from "@/lib/api";
import { apiErrorText, fetchJson, fetchOk, jsonBody } from "@/lib/apiClient";
import { useCanMutatePlatform } from "@/hooks/useCanMutatePlatform";
import { isGuid, rebindObjectId, type IdentityBinding } from "@/lib/identityBinding";
import type { IdentityBindingListResponse, IdentityBindingRequest } from "@/lib/generated/wire-types.generated";

interface IdentityBindingsSectionProps {
  tenantId: string;
  getAccessToken: () => Promise<string | null>;
  setError: (error: string | null) => void;
  setSuccessMessage: (message: string | null) => void;
}

const FIELD_CLASS =
  "w-full px-3 py-1.5 border border-gray-300 rounded-lg text-sm font-mono text-gray-900 focus:outline-none focus:ring-2 focus:ring-sky-500";

/**
 * The edit form of one binding. The object-id field follows the tenant field until the operator types in it:
 * with another tenant it is empty, because the stored object id names the account in the stored tenant
 * (rebindObjectId). Mounted per edit, so every edit starts from the stored values.
 */
function RebindForm({
  binding,
  saving,
  onSave,
  onCancel,
}: {
  binding: IdentityBinding;
  saving: boolean;
  onSave: (homeTenantId: string, objectId: string) => void;
  onCancel: () => void;
}) {
  const [tenantId, setTenantId] = useState(binding.tenantId);
  // null while the object-id field is untouched.
  const [typedObjectId, setTypedObjectId] = useState<string | null>(null);
  const objectId = rebindObjectId(binding, tenantId, typedObjectId);
  const storedLeftOut = typedObjectId === null && binding.objectId !== "" && objectId === "";
  const valid = isGuid(tenantId) && (objectId.trim() === "" || isGuid(objectId));

  return (
    <div className="space-y-2">
      <div className="font-medium text-gray-900 break-all">{binding.upn}</div>
      <input
        type="text"
        value={tenantId}
        onChange={(e) => setTenantId(e.target.value)}
        placeholder="Home tenant ID (GUID)"
        aria-label="Home tenant ID"
        spellCheck={false}
        className={FIELD_CLASS}
      />
      <input
        type="text"
        value={objectId}
        onChange={(e) => setTypedObjectId(e.target.value)}
        placeholder="Object ID (GUID) — leave empty to re-pin on the next sign-in"
        aria-label="Object ID"
        spellCheck={false}
        className={FIELD_CLASS}
      />
      {storedLeftOut && (
        <p className="text-xs text-amber-700">
          The object id was taken out: it names the account in the tenant this name is bound to now. Leave the field
          empty to pin the account at its next sign-in, or enter the object id of the account in the other tenant.
        </p>
      )}
      <div className="flex gap-2">
        <button
          onClick={() => onSave(tenantId.trim(), objectId.trim())}
          disabled={!valid || saving}
          className="px-3 py-1 text-sm bg-sky-600 text-white rounded-lg hover:bg-sky-700 disabled:opacity-50 transition-colors"
        >
          {saving ? "Saving…" : "Save"}
        </button>
        <button
          onClick={onCancel}
          className="px-3 py-1 text-sm border border-gray-300 rounded-lg hover:bg-gray-100 transition-colors"
        >
          Cancel
        </button>
      </div>
    </div>
  );
}

/**
 * Collapsed-by-default view of the identity bindings HOMED in this tenant: every UPN that holds a
 * cross-tenant role (platform GlobalAdmin/GlobalReader, delegated MSP grants) and signs in from here,
 * with the Entra tenant + object id the role is bound to. Maintained automatically: a grant creates the
 * binding (object id pinned on the first sign-in), the removal of the last role deletes it. This is the
 * inspection / correction surface so a re-created account or a re-homed UPN never needs a table edit;
 * there is no remove, because a binding without its roles would only be a leftover.
 */
export function IdentityBindingsSection({
  tenantId,
  getAccessToken,
  setError,
  setSuccessMessage,
}: IdentityBindingsSectionProps) {
  const canMutate = useCanMutatePlatform();
  const [open, setOpen] = useState(false);
  const [loaded, setLoaded] = useState(false);
  const [bindings, setBindings] = useState<IdentityBinding[]>([]);
  const [editing, setEditing] = useState<string | null>(null);
  const [busy, setBusy] = useState<string | null>(null);

  const fail = useCallback(
    (err: unknown, fallback: string) => {
      setError(apiErrorText(err, fallback));
    },
    [setError],
  );

  const load = useCallback(async () => {
    try {
      const data = await fetchJson<IdentityBindingListResponse>(api.identityBindings.list(), getAccessToken);
      const all: IdentityBinding[] = data.bindings ?? [];
      setBindings(
        all
          .filter((b) => b.tenantId.toLowerCase() === tenantId.toLowerCase())
          .sort((a, b) => a.upn.localeCompare(b.upn)),
      );
      setLoaded(true);
    } catch (err) {
      fail(err, "Failed to load identity bindings");
    }
  }, [tenantId, getAccessToken, fail]);

  // Lazy: the list is fetched the first time the panel is opened (event-driven, no effect).
  const toggle = () => {
    const next = !open;
    setOpen(next);
    if (next && !loaded) void load();
  };

  const save = async (upn: string, homeTenantId: string, objectId: string) => {
    try {
      setBusy(upn);
      setError(null);
      await fetchOk(api.identityBindings.put(upn), getAccessToken, {
        method: "PUT",
        body: jsonBody<IdentityBindingRequest>({ homeTenantId, objectId: objectId || undefined }),
      });
      setSuccessMessage(`Identity binding for ${upn} updated.`);
      setEditing(null);
      await load();
    } catch (err) {
      fail(err, "Failed to update binding");
    } finally {
      setBusy(null);
    }
  };

  return (
    <div className="bg-gray-50 border border-gray-200 rounded-lg">
      <button
        type="button"
        onClick={toggle}
        className="w-full flex items-center justify-between px-4 py-3 text-left"
        aria-expanded={open}
      >
        <span className="font-semibold text-gray-900">
          Identity bindings
          {loaded && <span className="ml-2 text-xs font-normal text-gray-500">{bindings.length}</span>}
        </span>
        <svg
          className={`w-4 h-4 text-gray-500 transition-transform ${open ? "rotate-180" : ""}`}
          fill="none" stroke="currentColor" viewBox="0 0 24 24"
        >
          <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M19 9l-7 7-7-7" />
        </svg>
      </button>
      {open && (
        <div className="px-4 pb-4 space-y-2">
          <p className="text-xs text-gray-500">
            Cross-tenant roles (platform admins, delegated MSP admins) are bound to the Entra tenant and account they
            were granted for. Bindings are maintained automatically; correct one here only if an account was re-created.
            A name moves to another tenant only if Microsoft Entra names that tenant for its domain, or together with
            the object id of the account there.
          </p>
          {!loaded ? (
            <p className="text-sm text-gray-400">Loading…</p>
          ) : bindings.length === 0 ? (
            <p className="text-sm text-gray-400">No cross-tenant role holders are homed in this tenant.</p>
          ) : (
            <ul className="divide-y divide-gray-200 border border-gray-200 rounded-lg bg-white">
              {bindings.map((b) => (
                <li key={b.upn} className="px-3 py-2 text-sm">
                  {editing === b.upn ? (
                    <RebindForm
                      binding={b}
                      saving={busy === b.upn}
                      onSave={(homeTenantId, objectId) => void save(b.upn, homeTenantId, objectId)}
                      onCancel={() => setEditing(null)}
                    />
                  ) : (
                    <div className="flex flex-wrap items-center gap-x-3 gap-y-1">
                      <span className="font-medium text-gray-900 break-all">{b.upn}</span>
                      <span className="text-xs font-mono text-gray-500">
                        {b.isObjectIdPinned ? `oid ${b.objectId}` : "object id pinned on next sign-in"}
                      </span>
                      {canMutate && (
                        <span className="ml-auto flex gap-2 shrink-0">
                          <button
                            onClick={() => setEditing(b.upn)}
                            disabled={busy === b.upn}
                            className="text-xs text-sky-700 hover:text-sky-900 disabled:opacity-50"
                          >
                            Edit
                          </button>
                        </span>
                      )}
                    </div>
                  )}
                </li>
              ))}
            </ul>
          )}
        </div>
      )}
    </div>
  );
}
