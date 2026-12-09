"use client";

import { Suspense, useCallback, useEffect, useState } from "react";
import { useSearchParams } from "next/navigation";
import { useAuth } from "../../../../contexts/AuthContext";
import { useTenant } from "../../../../contexts/TenantContext";
import { api } from "@/lib/api";
import { DOCS_URL } from "@/lib/config";
import { DOCS_PATHS } from "@/lib/docsPaths";
import { apiErrorText, fetchJson, fetchOk } from "@/lib/apiClient";
import { ADD_ON_GRANT_SCRIPT_URL, addOnFeaturesSelector, buildAddOnGrantCommand, initialAddOnFeatures } from "@/lib/appHoming";
import { trackEvent } from "@/lib/appInsights";
import { ADD_ON_VALIDATIONS } from "@/lib/addOnPermission";
import { useTenantConfig } from "../../TenantConfigContext";

interface FeatureStatus {
  name: string;
  /**
   * Absent (the wire omits nulls) or null when the backend couldn't determine the permission
   * state (transient/budget exhausted).
   */
  granted?: boolean | null;
  requiredPermissions: string[];
}

// The router's search params change with a client-side navigation, which a read of
// window.location during render misses; under output: "export" they need a Suspense boundary.
export function SectionOptionalGraphCapabilities() {
  return (
    <Suspense fallback={null}>
      <OptionalGraphCapabilities />
    </Suspense>
  );
}

interface StatusResponse {
  clientId: string;
  /** True when the underlying token acquire timed out or hit a retryable failure. */
  isTransient?: boolean;
  grantedRoles: string[];
  features: FeatureStatus[];
}

function OptionalGraphCapabilities() {
  const { getAccessToken, user } = useAuth();
  const { tenantId } = useTenant();
  const { validateCloudPcDevice, validateIntuneDeviceBinding } = useTenantConfig();
  const searchParams = useSearchParams();

  const [status, setStatus] = useState<StatusResponse | null>(null);
  const [loading, setLoading] = useState(true);
  const [refreshing, setRefreshing] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [copied, setCopied] = useState<"command" | "permissions" | null>(null);
  // Features ticked in the table drive the command's -Features value. Null until the admin ticks
  // or unticks one: until then the link's choice stands.
  const [pickedFeatures, setPickedFeatures] = useState<string[] | null>(null);
  const selectedFeatures = pickedFeatures ?? initialAddOnFeatures(searchParams.get("features"));

  // A switched-on validation that needs this feature: the row says so while it is not granted.
  const neededBy: Record<string, string | undefined> = {
    [ADD_ON_VALIDATIONS.cloudPc.feature]: validateCloudPcDevice ? ADD_ON_VALIDATIONS.cloudPc.label : undefined,
    [ADD_ON_VALIDATIONS.intuneEnrollment.feature]: validateIntuneDeviceBinding ? ADD_ON_VALIDATIONS.intuneEnrollment.label : undefined,
  };

  const toggleFeature = (name: string) => {
    setPickedFeatures(selectedFeatures.includes(name)
      ? selectedFeatures.filter(f => f !== name)
      : [...selectedFeatures, name]);
  };

  const fetchStatus = useCallback(async () => {
    if (!tenantId) return;
    setLoading(true);
    setError(null);
    try {
      const body = await fetchJson<StatusResponse>(api.graphPermissions.status(tenantId), getAccessToken);
      setStatus(body);
      // Tracks distinct admins/tenants looking at the capability page. The
      // backend's GraphAddOnStatusChecked event covers the same signal server-side
      // (more authoritative), but the client-side flavour also captures admins who
      // bounce off the page before the round-trip lands.
      trackEvent("GraphAddOnStatusViewed", {
        isTransient: !!body.isTransient,
        scriptDisplayNamesGranted: !!body.features.find(f => f.name === "ScriptDisplayNames")?.granted,
        grantedRoleCount: body.grantedRoles?.length ?? 0,
      });
    } catch (err) {
      setError(apiErrorText(err, "Failed to load status."));
      setStatus(null);
    } finally {
      setLoading(false);
    }
  }, [tenantId, getAccessToken]);

  useEffect(() => {
    const run = async () => {
      await fetchStatus();
    };
    void run();
  }, [fetchStatus]);

  const onRefresh = useCallback(async () => {
    if (!tenantId) return;
    setRefreshing(true);
    setError(null);
    try {
      // Inspect the response — without the !res.ok guard a 403 or 500 would silently
      // fall through to fetchStatus() and pretend the cache invalidation worked.
      await fetchOk(
        api.graphPermissions.refresh(tenantId),
        getAccessToken,
        { method: "POST" },
      );
      await fetchStatus();
    } catch (err) {
      setError(apiErrorText(err, "Refresh failed."));
    } finally {
      setRefreshing(false);
    }
  }, [tenantId, getAccessToken, fetchStatus]);

  const copy = useCallback(async (text: string, label: "command" | "permissions") => {
    try {
      await navigator.clipboard.writeText(text);
      setCopied(label);
      window.setTimeout(() => setCopied(null), 2000);
      // High-intent signal: admin is about to run (or share) the grant command.
      trackEvent("GraphAddOnGrantCommandCopied", { kind: label });
    } catch {
      // Older browsers / iframes — best effort only.
    }
  }, []);

  if (!user?.isTenantAdmin && !user?.isGlobalAdmin) {
    return (
      <div className="bg-amber-50 border border-amber-200 rounded-lg p-4 text-sm text-amber-800">
        This page is available to tenant administrators only.
      </div>
    );
  }

  const featureRows = status?.features ?? [];
  const featureNames = featureRows.map(f => f.name);
  const featuresValue = addOnFeaturesSelector(selectedFeatures, featureNames);
  // "Copy permissions" follows the same selection, so both copy buttons grant the same set.
  const selectedPermissions = Array.from(new Set(
    featureRows.filter(f => selectedFeatures.includes(f.name)).flatMap(f => f.requiredPermissions),
  ));
  const selectedPermissionsLine = selectedPermissions.map(p => `"${p}"`).join(",");

  const scriptDownloadUrl = ADD_ON_GRANT_SCRIPT_URL;
  const docsUrl = `${DOCS_URL}${DOCS_PATHS.optionalGraphPermissions}`;
  const psCommand = status?.clientId && featuresValue.length > 0
    ? buildAddOnGrantCommand(status.clientId, tenantId, { features: featuresValue })
    : "";

  return (
    <div className="space-y-6">
      <div className="bg-white shadow rounded-lg p-6">
        <header className="mb-4">
          <h2 className="text-lg font-semibold text-gray-900">Optional Graph capabilities</h2>
          <p className="mt-1 text-sm text-gray-600">
            Autopilot Monitor&apos;s default Microsoft Graph permissions are intentionally minimal. Optional features
            (like resolving Intune Platform Script and Remediation display names in session timelines) require
            additional permissions on the Autopilot Monitor service principal in your tenant. Grant them at any
            time by running the small <span className="font-mono">Grant-AutopilotMonitorAddOn.ps1</span>{" "}script
            with a Global Administrator (or Privileged Role Administrator) sign-in — the script does not change
            the published app manifest, only your tenant&apos;s local grant. See the{" "}
            <a
              href={docsUrl}
              target="_blank"
              rel="noopener noreferrer"
              className="text-green-700 underline hover:text-green-800"
            >
              Optional Graph Permissions documentation
            </a>{" "}
            for the full walkthrough.
          </p>
        </header>

        {error && (
          <div className="mb-3 bg-red-50 border border-red-200 rounded-lg p-3 text-sm text-red-800">
            {error}
          </div>
        )}

        {loading ? (
          <div className="text-sm text-gray-500">Loading capability status …</div>
        ) : !status ? (
          <div className="text-sm text-gray-500">No status available.</div>
        ) : (
          <>
            {status.isTransient && (
              <div className="mb-3 bg-amber-50 border border-amber-200 rounded-lg p-3 text-sm text-amber-800">
                Could not determine the permission state right now (transient error or
                token-acquire timeout). Try the refresh button again in a moment.
              </div>
            )}
            <div className="border border-gray-200 rounded-lg overflow-hidden">
              <table className="min-w-full divide-y divide-gray-200 text-sm">
                <thead className="bg-gray-50">
                  <tr>
                    <th scope="col" className="px-4 py-2 text-left font-medium text-gray-700">Feature</th>
                    <th scope="col" className="px-4 py-2 text-left font-medium text-gray-700">Required Graph permissions</th>
                    <th scope="col" className="px-4 py-2 text-left font-medium text-gray-700">Status</th>
                  </tr>
                </thead>
                <tbody className="divide-y divide-gray-100">
                  {featureRows.map((f) => (
                    <tr key={f.name}>
                      <td className="px-4 py-2 font-medium text-gray-900">
                        <label className="inline-flex items-center gap-2 cursor-pointer">
                          <input
                            type="checkbox"
                            checked={selectedFeatures.includes(f.name)}
                            onChange={() => toggleFeature(f.name)}
                            className="h-4 w-4 rounded border-gray-300 text-green-600 accent-green-600 focus:ring-green-500"
                            aria-label={`Include ${f.name} in the grant command`}
                          />
                          {f.name}
                        </label>
                        {f.granted !== true && neededBy[f.name] && (
                          <p className="mt-0.5 ml-6 text-xs font-normal text-amber-700">
                            Needed by {neededBy[f.name]} (on)
                          </p>
                        )}
                      </td>
                      <td className="px-4 py-2 font-mono text-xs text-gray-700">
                        {f.requiredPermissions.join(", ")}
                      </td>
                      <td className="px-4 py-2">
                        {f.granted == null ? (
                          <span className="inline-flex items-center px-2 py-0.5 rounded-full bg-amber-100 text-amber-800 text-xs font-medium">
                            unknown
                          </span>
                        ) : f.granted ? (
                          <span className="inline-flex items-center px-2 py-0.5 rounded-full bg-green-100 text-green-700 text-xs font-medium">
                            granted
                          </span>
                        ) : (
                          <span className="inline-flex items-center px-2 py-0.5 rounded-full bg-gray-100 text-gray-700 text-xs font-medium">
                            not granted
                          </span>
                        )}
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>

            <div className="mt-4 flex flex-wrap items-center gap-3">
              <button
                onClick={onRefresh}
                disabled={refreshing}
                className="px-3 py-1.5 text-sm rounded-md bg-green-600 text-white font-medium hover:bg-green-700 disabled:opacity-50"
              >
                {refreshing ? "Refreshing …" : "Refresh permission status"}
              </button>
              <span className="text-xs text-gray-500">
                Backends cache the Graph token for up to ~1 h. Hit refresh right after running the grant script.
              </span>
            </div>
          </>
        )}
      </div>

      {status && status.clientId && (
        <div className="bg-white shadow rounded-lg p-6">
          <h3 className="text-md font-semibold text-gray-900 mb-2">PowerShell grant command</h3>
          <p className="text-sm text-gray-600 mb-3">
            Run the commands below signed in as a Global Administrator or Privileged Role Administrator
            (only these Entra roles can grant Microsoft Graph application permissions) in{" "}
            <a
              href="https://shell.azure.com"
              target="_blank"
              rel="noopener noreferrer"
              className="text-green-700 underline hover:text-green-800"
            >
              Azure Cloud Shell
            </a>{" "}
            (PowerShell) or in a local Windows PowerShell or PowerShell 7 prompt. In Cloud Shell the script uses
            the account you are already signed in with, so there is no extra sign-in prompt. The first line
            downloads the script (
            <a
              href={scriptDownloadUrl}
              className="text-green-700 underline hover:text-green-800"
              download
            >
              direct download
            </a>
            ), the second runs it. It is idempotent — re-running it skips permissions that are already granted.
            To see what it would change first, add <span className="font-mono">-WhatIf</span>{" "}at the end:
            the script then lists each change and makes none.
          </p>

          <pre className="bg-gray-900 text-gray-100 text-xs font-mono p-3 rounded overflow-x-auto">
{psCommand || "# Tick at least one feature in the table above to build the command."}
          </pre>

          <div className="mt-3 flex flex-wrap gap-2">
            <button
              onClick={() => copy(psCommand, "command")}
              disabled={!psCommand}
              className="px-3 py-1.5 text-sm rounded-md bg-gray-100 text-gray-800 font-medium hover:bg-gray-200 disabled:opacity-50"
            >
              {copied === "command" ? "Copied!" : "Copy command"}
            </button>
            {selectedPermissionsLine.length > 0 && (
              <button
                onClick={() => copy(selectedPermissionsLine, "permissions")}
                className="px-3 py-1.5 text-sm rounded-md bg-gray-100 text-gray-800 font-medium hover:bg-gray-200"
                title="Copy just the -Permissions value (handy if you keep your own runbook)"
              >
                {copied === "permissions" ? "Copied!" : "Copy permissions"}
              </button>
            )}
          </div>

          <p className="mt-3 text-xs text-gray-500">
            Tick features in the table above to choose what the command grants. Ticking all of them switches
            the <span className="font-mono">-Features</span>{" "}value to{" "}
            <span className="font-mono">All</span>, which grants every optional capability in one go;{" "}
            <span className="font-mono">-Features All -Revoke</span>{" "}removes them all again. If you prefer raw
            permission strings, pass <span className="font-mono">-Permissions</span>{" "}with the list from{" "}
            <span className="font-mono">Copy permissions</span>, which follows the same selection.
          </p>

          <details className="mt-4 text-sm text-gray-600">
            <summary className="cursor-pointer text-gray-700 font-medium">What this script does (no surprises)</summary>
            <ul className="mt-2 list-disc list-inside space-y-1">
              <li>Signs in to Microsoft Graph — in Azure Cloud Shell via the ambient identity of the signed-in admin (no device-code prompt), elsewhere interactively with delegated permissions <span className="font-mono">AppRoleAssignment.ReadWrite.All</span> + <span className="font-mono">Application.Read.All</span>.</li>
              <li>Finds the Autopilot Monitor service principal in your tenant (by ClientId above).</li>
              <li>Adds an <span className="font-mono">appRoleAssignment</span> for each listed Graph permission, only if missing.</li>
              <li>Never touches the published app manifest. Revoke at any time via <span className="font-mono">-Revoke</span>.</li>
            </ul>
          </details>
        </div>
      )}
    </div>
  );
}
