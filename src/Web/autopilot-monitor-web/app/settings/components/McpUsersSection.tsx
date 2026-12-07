"use client";

import { useCallback, useEffect, useState } from "react";
import { useAuth } from "../../../contexts/AuthContext";
import { useNotificationMessages } from "@/hooks/useNotificationMessages";
import { useTenantList } from "@/hooks/useTenantList";
import { apiErrorText, fetchJson, fetchOk, jsonBody } from "@/lib/apiClient";
import { api } from "@/lib/api";
import { patchAdminConfigFields } from "@/lib/adminConfigSave";
import { grantNote } from "@/lib/identityBinding";
import { isApplicationKey, looksLikeGuid, principalLabel } from "@/lib/principalKeys";
import { SectionCardHeader } from "@/components/SectionCardHeader";
import { HomeTenantSelect } from "@/components/HomeTenantSelect";
import { DOCS_PATHS } from "@/lib/docsPaths";
import type {
  AddMcpUserRequest,
  AddMcpUserResponse,
  GetMcpUsersResponse,
  McpUserEntry,
  PlanTierDefinition as PlanTierDefinitionWire,
  PlanTierDefinitionsResponse,
  SetUsagePlanRequest,
} from "@/lib/generated/wire-types.generated";

/** One MCP user row and one plan tier — the wire shapes. */
type McpUser = McpUserEntry;
type PlanTierDefinition = PlanTierDefinitionWire;

type McpPolicy = "Disabled" | "WhitelistOnly" | "AllMembers";
const isMcpPolicy = (v: string | undefined): v is McpPolicy => v === "Disabled" || v === "WhitelistOnly" || v === "AllMembers";

const POLICY_LABELS: Record<McpPolicy, string> = {
  Disabled: "Disabled",
  WhitelistOnly: "Whitelist Only",
  AllMembers: "All Members",
};

const POLICY_DESCRIPTIONS: Record<McpPolicy, string> = {
  Disabled: "MCP access is completely disabled. No one can connect.",
  WhitelistOnly: "Only Global Admins, delegated admins and explicitly added MCP users can connect.",
  AllMembers:
    "Every member of an onboarded tenant (Admin, Operator or Viewer) can connect. Signed-in users without a role cannot.",
};

// What the list below means under each policy that shows it.
const LIST_PURPOSE: Record<Exclude<McpPolicy, "Disabled">, string> = {
  WhitelistOnly: "Global Admins always have access, no separate entry needed.",
  AllMembers:
    "The list below holds per-user overrides: assign an individual usage plan, or disable an entry to block that account.",
};

export default function McpUsersSection() {
  const { getAccessToken } = useAuth();
  // The pick of a service principal's tenant, and the name of the tenant an entry was bound in.
  const tenants = useTenantList(true);

  const [users, setUsers] = useState<McpUser[]>([]);
  const [policy, setPolicy] = useState<McpPolicy>("WhitelistOnly");
  const [loading, setLoading] = useState(true);
  const [newEmail, setNewEmail] = useState("");
  // A person is bound in the tenant Microsoft Entra names for the domain of the UPN. A service principal
  // (an application calling with an app-only token) has no such name, so its tenant is picked here; the
  // entry is stored under app:<client-id>.
  const [addingApplication, setAddingApplication] = useState(false);
  const [homeTenantPick, setHomeTenantPick] = useState("");
  const newEntryValid = addingApplication
    ? looksLikeGuid(newEmail) && homeTenantPick !== ""
    : newEmail.trim().length > 0;
  const [adding, setAdding] = useState(false);
  const [removingUpn, setRemovingUpn] = useState<string | null>(null);
  const [togglingUpn, setTogglingUpn] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const { successMessage, showSuccess, clearSuccess } = useNotificationMessages();
  const [searchQuery, setSearchQuery] = useState("");
  const [currentPage, setCurrentPage] = useState(0);
  const [savingPolicy, setSavingPolicy] = useState(false);
  const [planTiers, setPlanTiers] = useState<PlanTierDefinition[]>([]);
  const [changingPlanUpn, setChangingPlanUpn] = useState<string | null>(null);

  const ITEMS_PER_PAGE = 5;

  const fetchMcpUsers = useCallback(async () => {
    try {
      setLoading(true);
      const data = await fetchJson<GetMcpUsersResponse>(api.mcpUsers.list(), getAccessToken);
      setUsers(data.users ?? []);
      setPolicy(isMcpPolicy(data.policy) ? data.policy : "WhitelistOnly");
    } catch (err) {
      setError(apiErrorText(err, "Failed to load MCP users"));
    } finally {
      setLoading(false);
    }
  }, [getAccessToken]);

  const fetchPlanTiers = useCallback(async () => {
    try {
      const data = await fetchJson<PlanTierDefinitionsResponse>(api.mcpUsage.planTiers(), getAccessToken);
      setPlanTiers(data.tiers || []);
    } catch {
      // Plan tiers are optional — if we can't fetch them, just skip
    }
  }, [getAccessToken]);

  useEffect(() => {
    const run = async () => {
      await Promise.all([fetchMcpUsers(), fetchPlanTiers()]);
    };
    void run();
  }, [fetchMcpUsers, fetchPlanTiers]);

  const handlePolicyChange = useCallback(async (newPolicy: McpPolicy) => {
    try {
      setSavingPolicy(true);
      setError(null);
      clearSuccess();

      // Only this one field is sent; the backend writes nothing else (D-285).
      await patchAdminConfigFields({ mcpAccessPolicy: newPolicy }, getAccessToken);

      setPolicy(newPolicy);
      showSuccess(`MCP access policy changed to "${POLICY_LABELS[newPolicy]}".`);
    } catch (err) {
      setError(apiErrorText(err, "Failed to save policy"));
    } finally {
      setSavingPolicy(false);
    }
  }, [getAccessToken, showSuccess, clearSuccess]);

  const handleAddUser = useCallback(async () => {
    if (!newEntryValid) return;
    try {
      setAdding(true);
      setError(null);
      clearSuccess();

      const entry = newEmail.trim();
      const added = await fetchJson<AddMcpUserResponse>(api.mcpUsers.add(), getAccessToken, {
        method: "POST",
        body: jsonBody<AddMcpUserRequest>(
          addingApplication ? { applicationId: entry, homeTenantId: homeTenantPick } : { upn: entry },
        ),
      });

      const note = grantNote(`MCP user ${entry} added.`, added.homeTenantId, tenants);
      showSuccess(note.text, note.timeout);
      setNewEmail("");
      setHomeTenantPick("");
      await fetchMcpUsers();
    } catch (err) {
      setError(apiErrorText(err, "Failed to add user"));
    } finally {
      setAdding(false);
    }
  }, [newEmail, newEntryValid, addingApplication, homeTenantPick, getAccessToken, fetchMcpUsers, tenants, showSuccess, clearSuccess]);

  const handleRemoveUser = useCallback(async (upn: string) => {
    if (!confirm(`Remove ${upn} from MCP users?`)) return;
    try {
      setRemovingUpn(upn);
      setError(null);
      clearSuccess();

      await fetchOk(api.mcpUsers.remove(upn), getAccessToken, {
        method: "DELETE",
      });

      showSuccess(`MCP user ${upn} removed.`);
      await fetchMcpUsers();
    } catch (err) {
      setError(apiErrorText(err, "Failed to remove user"));
    } finally {
      setRemovingUpn(null);
    }
  }, [getAccessToken, fetchMcpUsers, showSuccess, clearSuccess]);

  const handleToggleUser = useCallback(async (upn: string, currentlyEnabled: boolean) => {
    try {
      setTogglingUpn(upn);
      setError(null);
      clearSuccess();

      const url = currentlyEnabled ? api.mcpUsers.disable(upn) : api.mcpUsers.enable(upn);
      await fetchOk(url, getAccessToken, { method: "PATCH" });

      showSuccess(`MCP user ${upn} ${currentlyEnabled ? "disabled" : "enabled"}.`);
      await fetchMcpUsers();
    } catch (err) {
      setError(apiErrorText(err, "Failed to update user"));
    } finally {
      setTogglingUpn(null);
    }
  }, [getAccessToken, fetchMcpUsers, showSuccess, clearSuccess]);

  const handleSetUsagePlan = useCallback(async (upn: string, usagePlan: string) => {
    try {
      setChangingPlanUpn(upn);
      setError(null);
      clearSuccess();

      await fetchOk(api.mcpUsers.setUsagePlan(upn), getAccessToken, {
        method: "PATCH",
        body: jsonBody<SetUsagePlanRequest>({ usagePlan: usagePlan || null }),
      });

      showSuccess(`Usage plan for ${upn} updated.`);
      await fetchMcpUsers();
    } catch (err) {
      setError(apiErrorText(err, "Failed to set usage plan"));
    } finally {
      setChangingPlanUpn(null);
    }
  }, [getAccessToken, fetchMcpUsers, showSuccess, clearSuccess]);

  // Filter & paginate
  const filteredUsers = users.filter((u) =>
    principalLabel(u.upn).toLowerCase().includes(searchQuery.toLowerCase()),
  );
  const totalPages = Math.ceil(filteredUsers.length / ITEMS_PER_PAGE);
  const paginatedUsers = filteredUsers.slice(
    currentPage * ITEMS_PER_PAGE,
    (currentPage + 1) * ITEMS_PER_PAGE,
  );

  return (
    <div className="bg-white rounded-lg shadow">
      {/* Header */}
      <SectionCardHeader
        tone="purple"
        iconPath="M9.75 17L9 20l-1 1h8l-1-1-.75-3M3 13h18M5 17h14a2 2 0 002-2V5a2 2 0 00-2-2H5a2 2 0 00-2 2v10a2 2 0 002 2z"
        title="MCP User Management"
        subtitle="Control who can access the AI agent interface (Model Context Protocol) and assign individual usage plans."
        docsPath={DOCS_PATHS.mcpUsers}
      />

      <div className="p-6 space-y-4">
        {/* Notifications */}
        {successMessage && (
          <div className="bg-green-50 border border-green-200 rounded-lg p-4 flex items-center space-x-3">
            <svg className="w-5 h-5 text-green-600" fill="none" stroke="currentColor" viewBox="0 0 24 24">
              <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M5 13l4 4L19 7" />
            </svg>
            <span className="text-green-800 font-medium">{successMessage}</span>
          </div>
        )}
        {error && (
          <div className="bg-red-50 border border-red-200 rounded-lg p-4 flex items-center space-x-3">
            <svg className="w-5 h-5 text-red-600" fill="none" stroke="currentColor" viewBox="0 0 24 24">
              <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M6 18L18 6M6 6l12 12" />
            </svg>
            <span className="text-red-800">{error}</span>
          </div>
        )}

        {/* Policy Selector */}
        <div className="bg-blue-50 border border-blue-200 rounded-lg p-4">
          <div className="flex flex-col sm:flex-row sm:items-center sm:justify-between gap-3">
            <div className="text-sm text-blue-800">
              <p className="font-medium">Access Policy</p>
              <p className="mt-1">{POLICY_DESCRIPTIONS[policy]}</p>
              {policy !== "Disabled" && <p className="mt-1">{LIST_PURPOSE[policy]}</p>}
            </div>
            <select
              value={policy}
              onChange={(e) => handlePolicyChange(e.target.value as McpPolicy)}
              disabled={savingPolicy}
              className="px-3 py-2 border border-blue-300 rounded-lg text-sm text-blue-900 bg-white focus:outline-none focus:ring-2 focus:ring-purple-500 disabled:opacity-50 transition-colors"
            >
              <option value="Disabled">{POLICY_LABELS.Disabled}</option>
              <option value="WhitelistOnly">{POLICY_LABELS.WhitelistOnly}</option>
              <option value="AllMembers">{POLICY_LABELS.AllMembers}</option>
            </select>
          </div>
        </div>

        {/* User list: the whitelist (WhitelistOnly) or the per-user override list (AllMembers) */}
        {policy !== "Disabled" && (
          <>
            {/* Add user form */}
            <div className="flex flex-wrap gap-2">
              <div className="inline-flex rounded-lg border border-gray-300 overflow-hidden text-sm" role="group" aria-label="Entry type">
                {([[false, "User"], [true, "Service principal"]] as const).map(([app, label]) => (
                  <button
                    key={label}
                    type="button"
                    onClick={() => { setAddingApplication(app); setNewEmail(""); setHomeTenantPick(""); }}
                    className={`px-3 py-2 ${addingApplication === app ? "bg-purple-600 text-white" : "bg-white text-gray-700 hover:bg-gray-50"}`}
                  >
                    {label}
                  </button>
                ))}
              </div>
              <input
                type={addingApplication ? "text" : "email"}
                value={newEmail}
                onChange={(e) => setNewEmail(e.target.value)}
                onKeyDown={(e) => {
                  if (e.key === "Enter") {
                    e.preventDefault();
                    handleAddUser();
                  }
                }}
                placeholder={addingApplication ? "Application (client) ID of the service principal" : "user@domain.com"}
                autoComplete="off"
                className="flex-1 min-w-0 px-4 py-2 border border-gray-300 rounded-lg text-sm text-gray-900 placeholder-gray-500 focus:outline-none focus:ring-2 focus:ring-purple-500 focus:border-purple-500 transition-colors"
              />
              {addingApplication && (
                <HomeTenantSelect
                  tenants={tenants}
                  value={homeTenantPick}
                  onChange={setHomeTenantPick}
                  className="flex-1 min-w-0 px-3 py-2 focus:ring-purple-500"
                />
              )}
              <button
                onClick={handleAddUser}
                disabled={adding || !newEntryValid}
                className="px-6 py-2 bg-purple-600 text-white rounded-lg hover:bg-purple-700 disabled:opacity-50 disabled:cursor-not-allowed transition-colors flex items-center space-x-2"
              >
                {adding ? (
                  <>
                    <div className="animate-spin rounded-full h-4 w-4 border-b-2 border-white" />
                    <span>Adding...</span>
                  </>
                ) : (
                  <>
                    <svg className="w-4 h-4" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                      <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M12 4v16m8-8H4" />
                    </svg>
                    <span>Add</span>
                  </>
                )}
              </button>
            </div>

            {/* Search */}
            {users.length > 3 && (
              <div className="relative">
                <input
                  type="text"
                  value={searchQuery}
                  onChange={(e) => {
                    setSearchQuery(e.target.value);
                    setCurrentPage(0);
                  }}
                  placeholder="Search by email..."
                  autoComplete="off"
                  className="w-full px-4 py-2 pl-10 border border-gray-300 rounded-lg text-sm text-gray-900 placeholder-gray-500 focus:outline-none focus:ring-2 focus:ring-purple-500 focus:border-purple-500 transition-colors"
                />
                <svg className="absolute left-3 top-2.5 w-4 h-4 text-gray-400" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                  <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M21 21l-6-6m2-5a7 7 0 11-14 0 7 7 0 0114 0z" />
                </svg>
              </div>
            )}

            {/* Loading */}
            {loading && (
              <div className="flex items-center justify-center py-8">
                <div className="animate-spin rounded-full h-6 w-6 border-b-2 border-purple-600" />
                <span className="ml-3 text-sm text-gray-500">Loading MCP users...</span>
              </div>
            )}

            {/* User list */}
            {!loading && paginatedUsers.length === 0 && (
              <p className="text-sm text-gray-500 py-4 text-center">
                {searchQuery
                  ? "No users match your search."
                  : policy === "AllMembers"
                    ? "No per-user overrides yet. Add a user above to assign an individual usage plan or block their MCP access."
                    : "No MCP users added yet. Add a user above to grant MCP access."}
              </p>
            )}

            {!loading && (
              <div className="space-y-2">
                {paginatedUsers.map((mcpUser) => (
                  <div
                    key={mcpUser.upn}
                    className={`p-3 border rounded-lg ${
                      mcpUser.isEnabled ? "bg-gray-50 border-gray-200" : "bg-gray-100 border-gray-300"
                    }`}
                  >
                    <div className="flex flex-col sm:flex-row sm:items-center sm:justify-between gap-2">
                      <div className="flex-1 min-w-0">
                        <div className="flex flex-wrap items-center gap-1.5">
                          <span className="font-medium text-gray-900 truncate">{principalLabel(mcpUser.upn)}</span>
                          {isApplicationKey(mcpUser.upn) && (
                            <span className="inline-flex items-center px-2 py-0.5 rounded text-xs font-medium bg-gray-100 text-gray-700" title="Service principal — calls the API with an app-only token">
                              App
                            </span>
                          )}
                          {mcpUser.isEnabled ? (
                            <span className="inline-flex items-center px-2 py-0.5 rounded text-xs font-medium bg-green-100 text-green-800">
                              Active
                            </span>
                          ) : (
                            <span className="inline-flex items-center px-2 py-0.5 rounded text-xs font-medium bg-gray-200 text-gray-700">
                              Disabled
                            </span>
                          )}
                        </div>
                        <div className="text-xs text-gray-500 mt-1">
                          Added {new Date(mcpUser.addedAt).toLocaleDateString()} by {mcpUser.addedBy}
                        </div>
                      </div>

                      <div className="flex flex-wrap items-center gap-2">
                        {/* Usage Plan Dropdown */}
                        {planTiers.length > 0 && (
                          <select
                            value={mcpUser.usagePlan || ""}
                            onChange={(e) => handleSetUsagePlan(mcpUser.upn, e.target.value)}
                            disabled={changingPlanUpn === mcpUser.upn}
                            className="px-2 py-1 text-sm border border-gray-300 rounded-lg bg-white focus:outline-none focus:ring-2 focus:ring-purple-500 disabled:opacity-50 transition-colors"
                          >
                            <option value="">Inherit (tenant default)</option>
                            {planTiers.map((tier) => (
                              <option key={tier.name} value={tier.name}>
                                {tier.name}
                              </option>
                            ))}
                          </select>
                        )}
                        <button
                          onClick={() => handleToggleUser(mcpUser.upn, mcpUser.isEnabled)}
                          disabled={togglingUpn === mcpUser.upn}
                          className="px-3 py-1 text-sm border border-gray-300 rounded-lg hover:bg-gray-100 disabled:opacity-50 transition-colors"
                        >
                          {togglingUpn === mcpUser.upn ? "..." : mcpUser.isEnabled ? "Disable" : "Enable"}
                        </button>
                        <button
                          onClick={() => handleRemoveUser(mcpUser.upn)}
                          disabled={removingUpn === mcpUser.upn}
                          className="px-3 py-1 text-sm text-red-600 border border-red-200 rounded-lg hover:bg-red-50 disabled:opacity-50 transition-colors"
                        >
                          {removingUpn === mcpUser.upn ? "..." : "Remove"}
                        </button>
                      </div>
                    </div>
                  </div>
                ))}
              </div>
            )}

            {/* Pagination */}
            {totalPages > 1 && (
              <div className="flex items-center justify-between mt-4 pt-4 border-t border-gray-200">
                <button
                  onClick={() => setCurrentPage((prev) => Math.max(0, prev - 1))}
                  disabled={currentPage === 0}
                  className="px-4 py-2 text-sm font-medium text-gray-700 bg-white border border-gray-300 rounded-lg hover:bg-gray-50 disabled:opacity-50 disabled:cursor-not-allowed transition-colors"
                >
                  Previous
                </button>
                <span className="text-sm text-gray-600">
                  Page {currentPage + 1} of {totalPages} ({filteredUsers.length} user{filteredUsers.length !== 1 ? "s" : ""})
                </span>
                <button
                  onClick={() => setCurrentPage((prev) => Math.min(totalPages - 1, prev + 1))}
                  disabled={currentPage >= totalPages - 1}
                  className="px-4 py-2 text-sm font-medium text-gray-700 bg-white border border-gray-300 rounded-lg hover:bg-gray-50 disabled:opacity-50 disabled:cursor-not-allowed transition-colors"
                >
                  Next
                </button>
              </div>
            )}
          </>
        )}

        {policy === "Disabled" && (
          <div className="bg-yellow-50 border border-yellow-200 rounded-lg p-4 text-sm text-yellow-800">
            MCP access is currently disabled. Change the policy above to enable it.
          </div>
        )}
      </div>
    </div>
  );
}
