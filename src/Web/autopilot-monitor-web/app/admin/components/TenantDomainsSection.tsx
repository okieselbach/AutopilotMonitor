"use client";

import { useState } from "react";
import { api } from "@/lib/api";
import { apiErrorText, fetchJson } from "@/lib/apiClient";
import type { SHARED_MANIFEST } from "@/lib/generated/shared-manifests.generated";
import type { TenantDomainsResponse } from "@/lib/generated/wire-types.generated";
import { CopyButton } from "./CopyButton";

type TenantDomainSource = (typeof SHARED_MANIFEST.tenantDomainSources)[number];
type TenantDomainEntraAnswer = (typeof SHARED_MANIFEST.tenantDomainEntraAnswers)[number];

const SOURCE_LABELS: Record<TenantDomainSource, { label: string; title: string }> = {
  sign_up: { label: "Sign-up", title: "The domain stored when the tenant signed up" },
  portal_user: { label: "Sign-in", title: "The domain of a portal user's sign-in name (sign-ins of the last 90 days and member rows)" },
  autopilot_profile: { label: "Autopilot", title: "The tenant domain in the Autopilot profile a device of this tenant reported" },
};

const ENTRA_LABELS: Record<TenantDomainEntraAnswer, { label: string; title: string; className: string }> = {
  this_tenant: {
    label: "Entra: this tenant",
    title: "Microsoft Entra names this tenant for the domain",
    className: "bg-green-100 text-green-800",
  },
  other_tenant: {
    label: "Entra: other tenant",
    title: "Microsoft Entra names another tenant for the domain: it moved, or it never was this tenant's",
    className: "bg-red-100 text-red-800",
  },
  no_tenant: {
    label: "Entra: unknown",
    title: "Microsoft Entra knows no tenant for the domain: it was removed",
    className: "bg-red-100 text-red-800",
  },
  no_answer: {
    label: "Entra: no answer",
    title: "Microsoft Entra did not answer in time; show the list again to retry",
    className: "bg-amber-100 text-amber-800",
  },
};

const CHIP = "inline-flex items-center px-2 py-0.5 rounded-full text-xs font-medium";

/**
 * On-demand list of the domains the platform has seen for a tenant (sign-up, portal sign-ins, Autopilot profiles),
 * each checked against Microsoft Entra, the onmicrosoft.com ones first. Loaded only on the button: the backend reads
 * three tables and asks Entra once per domain.
 */
export function TenantDomainsSection({
  tenantId,
  getAccessToken,
}: {
  tenantId: string;
  getAccessToken: () => Promise<string | null>;
}) {
  const [result, setResult] = useState<TenantDomainsResponse | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const load = async () => {
    setLoading(true);
    setError(null);
    try {
      setResult(await fetchJson<TenantDomainsResponse>(api.tenants.domains(tenantId), getAccessToken));
    } catch (err) {
      setError(apiErrorText(err, "Failed to load the domain names"));
    } finally {
      setLoading(false);
    }
  };

  return (
    <div className="bg-gray-50 border border-gray-200 rounded-lg p-4">
      <div className="flex items-start justify-between gap-3">
        <div>
          <h3 className="font-semibold text-gray-900">Domain Names</h3>
          <p className="text-xs text-gray-600 mt-1">
            Domains this platform has seen for the tenant: sign-up, portal sign-ins and Autopilot profiles, each checked
            against Microsoft Entra. Not the tenant&apos;s complete list.
          </p>
        </div>
        <button
          type="button"
          onClick={() => void load()}
          disabled={loading}
          className="shrink-0 px-3 py-1.5 text-sm bg-green-600 text-white rounded-lg hover:bg-green-700 transition-colors disabled:opacity-50 disabled:cursor-not-allowed focus:outline-none focus:ring-2 focus:ring-green-500"
        >
          {loading ? "Checking…" : result ? "Refresh" : "Show domain names"}
        </button>
      </div>

      {error && <p className="mt-3 text-sm text-red-700">{error}</p>}

      {result && (
        <div className="mt-3 space-y-2">
          {result.domains.length === 0 ? (
            <p className="text-sm text-gray-500">No domain seen yet: nobody signed in recently and no device reported a profile.</p>
          ) : (
            <ul className="divide-y divide-gray-200 border border-gray-200 rounded-lg bg-white">
              {result.domains.map((d) => {
                const entra = ENTRA_LABELS[d.entra as TenantDomainEntraAnswer];
                return (
                  <li key={d.domain} className="flex flex-wrap items-center gap-x-3 gap-y-1 px-3 py-2 text-sm">
                    <span className="flex items-center min-w-0">
                      <span className="font-mono text-gray-900 break-all">{d.domain}</span>
                      <CopyButton value={d.domain} title="Copy domain" />
                    </span>
                    <span className="ml-auto flex flex-wrap items-center gap-1">
                      {d.sources.map((s) => {
                        const source = SOURCE_LABELS[s as TenantDomainSource];
                        return (
                          <span key={s} className={`${CHIP} bg-gray-100 text-gray-700`} title={source?.title}>
                            {source?.label ?? s}
                          </span>
                        );
                      })}
                      <span className={`${CHIP} ${entra?.className ?? "bg-gray-100 text-gray-700"}`} title={entra?.title}>
                        {entra?.label ?? d.entra}
                      </span>
                    </span>
                  </li>
                );
              })}
            </ul>
          )}
          <p className="text-xs text-gray-500">
            {result.deviceRecordsCapped
              ? `Autopilot profiles read from the first ${result.deviceRecordsRead.toLocaleString()} device records only; older devices can show more.`
              : `Autopilot profiles read from ${result.deviceRecordsRead.toLocaleString()} device record${result.deviceRecordsRead === 1 ? "" : "s"}.`}
          </p>
        </div>
      )}
    </div>
  );
}
