"use client";

import { useCallback, useEffect, useState } from "react";
import { useAuth } from "@/contexts/AuthContext";
import { useTenant } from "@/contexts/TenantContext";
import { useTenantConfig } from "../../TenantConfigContext";
import { apiErrorText, fetchJson, fetchOk, jsonBody } from "@/lib/apiClient";
import { api } from "@/lib/api";
import { SectionCardHeader } from "@/components/SectionCardHeader";
import { DOCS_PATHS } from "@/lib/docsPaths";
import { useCopy } from "@/hooks/useCopy";
import { AI_CLIENT_REQUEST_URL, COPILOT_CALLBACK_URL, M365_ADMIN_CENTER_URL, MCP_SERVER_URL, TEAMS_DEVELOPER_PORTAL_URL } from "@/lib/config";
import { openFeedbackDialog } from "@/lib/feedbackDialogStore";
import { aiClientEntries, copilotSetup, COPILOT_REGISTRATION_NAME, type CopilotSetupField } from "../../lib/registeredAiClients";
import type {
  CreateMcpClientRegistrationRequest,
  CreateMcpClientRegistrationResponse,
  McpClientRegistrationListResponse,
} from "@/lib/generated/wire-types.generated";

/** The small text action next to a value ("Copy"), in the green the other settings pages use for links. */
const copyActionClass = "text-xs text-green-700 hover:text-green-800";
/** A link or text action inside a sentence, as the other settings pages write it. */
const proseLinkClass = "text-green-700 underline hover:text-green-800";
const primaryButtonClass = "px-3 py-1.5 text-sm font-medium text-white bg-green-600 rounded-lg hover:bg-green-700 disabled:opacity-50";
/** One entry or guide below the list of registrations. */
const boxClass = "text-sm text-gray-700 bg-gray-50 border border-gray-200 rounded-lg px-4 py-3";
const valueClass = "text-xs bg-white border border-gray-200 rounded px-1.5 py-0.5";

function formatDay(iso: string | undefined | null): string {
  if (!iso) return "—";
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? "—" : d.toLocaleDateString();
}

/**
 * Settings → Tenant → AI Integration. Part 1 explains the normal connection (Claude, ChatGPT, VS Code and
 * other supported AI clients: add the server URL, sign in — nothing to register here). Part 2, for Tenant
 * Admins while the platform switch is on, registers an OAuth callback for this tenant: the one Microsoft
 * uses for Microsoft 365 Copilot, or the one of an AI client the organization hosts itself. Such a client
 * connects with client id amc_&lt;id&gt;, bound to this tenant.
 */
export function SectionAiIntegration() {
  const { user } = useAuth();
  const { canEditConfig } = useTenantConfig();
  const { copied, copy } = useCopy();
  const showRegisteredClients = canEditConfig && (user?.mcpClientRegistrationEnabled ?? false);

  return (
    <div className="space-y-6">
      <div className="bg-white rounded-lg shadow">
        <SectionCardHeader
          tone="skyIndigo"
          iconPath="M8 10h.01M12 10h.01M16 10h.01M9 16H5a2 2 0 01-2-2V6a2 2 0 012-2h14a2 2 0 012 2v8a2 2 0 01-2 2h-5l-5 5v-5z"
          title="AI Integration"
          subtitle="Ask Claude, ChatGPT, VS Code or another AI assistant about your enrollments. The assistant reads your data through the Autopilot Monitor MCP server."
          docsPath={DOCS_PATHS.mcpUsers}
        />
        <div className="p-6 space-y-3 text-sm text-gray-700">
          <p>
            <strong>Nothing to register here.</strong>{" "}
            Add this server URL as an MCP server (connector) in your AI client:
          </p>
          <div className="flex flex-wrap items-center gap-2">
            <code className="text-sm bg-gray-100 text-gray-800 rounded px-2 py-1">{MCP_SERVER_URL}</code>
            <button type="button" onClick={() => void copy(MCP_SERVER_URL, "server-main")} className={copyActionClass}>
              {copied === "server-main" ? "Copied" : "Copy"}
            </button>
          </div>
          <p>
            The client opens the Microsoft sign-in in your browser. Sign in with your Autopilot Monitor account; the assistant
            then sees exactly what your role allows in the portal. The setup guide covers each client step by step.
          </p>
          <p className="text-xs text-gray-500">
            Your AI assistant isn&apos;t supported yet?{" "}
            <a href={AI_CLIENT_REQUEST_URL} target="_blank" rel="noopener noreferrer" className={proseLinkClass}>
              Tell us on GitHub
            </a>{" "}
            or{" "}
            <button type="button" onClick={() => openFeedbackDialog("ai_integration")} className={proseLinkClass}>
              send feedback
            </button>
            .
          </p>
        </div>
      </div>

      {showRegisteredClients && <RegisteredClients />}
    </div>
  );
}

/** Part 2: the tenant's registrations — Microsoft 365 Copilot and AI clients the organization hosts itself. */
function RegisteredClients() {
  const { getAccessToken } = useAuth();
  const { tenantId } = useTenant();
  const { copied, copy } = useCopy();

  const [data, setData] = useState<McpClientRegistrationListResponse | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [flash, setFlash] = useState<string | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const [confirmDelete, setConfirmDelete] = useState<string | null>(null);
  const [name, setName] = useState("");
  const [redirectUri, setRedirectUri] = useState("");
  // The Copilot steps are open right after registering and closed on a later visit.
  const [copilotStepsOpen, setCopilotStepsOpen] = useState(false);

  const notify = (msg: string) => {
    setFlash(msg);
    setTimeout(() => setFlash(null), 4000);
  };

  const load = useCallback(async () => {
    if (!tenantId) return;
    setLoading(true);
    setError(null);
    try {
      setData(await fetchJson<McpClientRegistrationListResponse>(api.tenants.mcpClientRegistrations(tenantId), getAccessToken));
    } catch (err) {
      setError(apiErrorText(err, "Failed to load the registered AI clients"));
    } finally {
      setLoading(false);
    }
  }, [tenantId, getAccessToken]);

  useEffect(() => {
    const run = async () => {
      await load();
    };
    void run();
  }, [load]);

  const register = useCallback(async (entry: "copilot" | "other") => {
    if (!tenantId) return;
    setBusy(entry);
    setError(null);
    try {
      const created = await fetchJson<CreateMcpClientRegistrationResponse>(api.tenants.mcpClientRegistrations(tenantId), getAccessToken, {
        method: "POST",
        body: jsonBody<CreateMcpClientRegistrationRequest>(
          entry === "copilot"
            ? { name: COPILOT_REGISTRATION_NAME, redirectUri: COPILOT_CALLBACK_URL }
            : { name: name.trim(), redirectUri: redirectUri.trim() },
        ),
      });
      // The list first: the message points at what it shows.
      await load();
      if (entry === "copilot") {
        setCopilotStepsOpen(true);
        notify(`${created.registration.name} registered. Finish the setup at Microsoft with the steps below.`);
      } else {
        setName("");
        setRedirectUri("");
        notify(`${created.registration.name} registered. Configure the client with the client ID shown below.`);
      }
    } catch (err) {
      setError(apiErrorText(err, "Failed to register the client"));
    } finally {
      setBusy(null);
    }
  }, [tenantId, name, redirectUri, getAccessToken, load]);

  const remove = useCallback(async (registrationId: string, label: string) => {
    if (!tenantId) return;
    setBusy(registrationId);
    setError(null);
    try {
      await fetchOk(api.tenants.mcpClientRegistration(tenantId, registrationId), getAccessToken, { method: "DELETE" });
      setConfirmDelete(null);
      await load();
      notify(`${label} deleted. The client can no longer sign in.`);
    } catch (err) {
      setError(apiErrorText(err, "Failed to delete the registration"));
    } finally {
      setBusy(null);
    }
  }, [tenantId, getAccessToken, load]);

  const entries = data ? aiClientEntries(data) : null;
  const inputClass = "px-3 py-1.5 border border-gray-300 rounded-lg text-sm bg-white text-gray-900 placeholder-gray-400 focus:outline-none focus:ring-2 focus:ring-green-500";

  return (
    <div className="space-y-4">
      {flash && <div className="bg-green-50 border border-green-200 rounded-lg p-4 text-sm text-green-800">{flash}</div>}
      {error && <div className="bg-red-50 border border-red-200 rounded-lg p-4 text-sm text-red-800">{error}</div>}

      <div className="bg-white rounded-lg shadow">
        <SectionCardHeader
          tone="skyIndigo"
          iconPath="M5 12h14M5 12a2 2 0 01-2-2V6a2 2 0 012-2h14a2 2 0 012 2v4a2 2 0 01-2 2M5 12a2 2 0 00-2 2v4a2 2 0 002 2h14a2 2 0 002-2v-4a2 2 0 00-2-2m-2-4h.01M17 16h.01"
          title="Registered AI clients"
          subtitle="For Microsoft 365 Copilot and for an AI client your organization hosts itself. Claude, ChatGPT, VS Code and Cursor / Grok Build need nothing here."
          docsPath={DOCS_PATHS.registeredAiClients}
        />
        <div className="p-6 space-y-4">
          {loading && !data && <p className="text-sm text-gray-500">Loading…</p>}

          {data && entries && (
            <>
              {!data.enabled && (
                <p className="text-sm text-amber-800 bg-amber-50 border border-amber-200 rounded-lg px-3 py-2">
                  Client registration is currently switched off on this platform. Existing registrations do not work until it is switched on again.
                </p>
              )}

              {data.registrations.length === 0 ? (
                <p className="text-sm text-gray-500">No AI client is registered.</p>
              ) : (
                <ul className="divide-y divide-gray-100">
                  {data.registrations.map((r) => (
                    <li key={r.registrationId} className="py-2 flex flex-wrap items-center gap-x-3 gap-y-1 text-sm">
                      <span className="font-medium text-gray-900">{r.name}</span>
                      <span className="font-mono text-xs text-gray-600 truncate max-w-[28rem]" title={r.redirectUri}>{r.redirectUri}</span>
                      <span className="text-xs text-gray-500">
                        {r.createdBy} · {formatDay(r.createdUtc)}
                      </span>
                      <span className="sm:ml-auto flex flex-wrap items-center gap-x-2 gap-y-1">
                        <code className="text-xs bg-gray-100 text-gray-800 rounded px-1.5 py-0.5 break-all">{r.clientId}</code>
                        <button type="button" onClick={() => void copy(r.clientId, r.registrationId)} className={copyActionClass}>
                          {copied === r.registrationId ? "Copied" : "Copy client ID"}
                        </button>
                        {confirmDelete === r.registrationId ? (
                          <>
                            <span className="text-xs text-gray-600">Delete? The client stops working.</span>
                            <button
                              type="button"
                              disabled={busy !== null}
                              onClick={() => void remove(r.registrationId, r.name)}
                              className="text-xs font-medium text-white bg-red-600 rounded px-2 py-1 hover:bg-red-700 disabled:opacity-50"
                            >
                              {busy === r.registrationId ? "Deleting…" : "Confirm"}
                            </button>
                            <button type="button" onClick={() => setConfirmDelete(null)} className="text-xs text-gray-500 hover:text-gray-700">Cancel</button>
                          </>
                        ) : (
                          <button type="button" onClick={() => setConfirmDelete(r.registrationId)} className="text-xs text-red-600 hover:text-red-800">
                            Delete
                          </button>
                        )}
                      </span>
                    </li>
                  ))}
                </ul>
              )}

              <p className="text-xs text-gray-500">
                {data.registrations.length} of {data.maxRegistrations} registration{data.maxRegistrations === 1 ? "" : "s"} used; more are available on request.
              </p>

              {entries.offerCopilot && (
                <div className={`${boxClass} space-y-2`}>
                  <p className="font-medium text-gray-800">Microsoft 365 Copilot</p>
                  <div className="flex flex-wrap items-center gap-3">
                    <p className="flex-1 min-w-[18rem]">
                      Registers the callback Microsoft uses for Copilot. Only accounts of this tenant can sign in through it.
                    </p>
                    <button type="button" onClick={() => void register("copilot")} disabled={busy !== null} className={primaryButtonClass}>
                      {busy === "copilot" ? "Registering…" : "Register Microsoft 365 Copilot"}
                    </button>
                  </div>
                </div>
              )}

              {entries.copilot && (
                <details className={boxClass} open={copilotStepsOpen} onToggle={(e) => setCopilotStepsOpen(e.currentTarget.open)}>
                  <summary className="cursor-pointer font-medium text-gray-800">Microsoft 365 Copilot: finish the setup at Microsoft</summary>
                  <CopilotSetupSteps serverUrl={data.serverUrl} clientId={entries.copilot.clientId} copied={copied} copy={copy} />
                </details>
              )}

              {entries.offerOther && (
                <div className={`${boxClass} space-y-2`}>
                  <p className="font-medium text-gray-800">Other client</p>
                  <p>An AI client your organization hosts itself. Register the exact callback URL it uses for its OAuth sign-in.</p>
                  <div className="flex flex-wrap items-center gap-2">
                    <input
                      type="text"
                      value={name}
                      onChange={(e) => setName(e.target.value)}
                      placeholder="Name, e.g. Team AI"
                      maxLength={64}
                      className={`${inputClass} w-48`}
                      aria-label="Client name"
                    />
                    <input
                      type="url"
                      value={redirectUri}
                      onChange={(e) => setRedirectUri(e.target.value)}
                      placeholder="https://ai.example.com/oauth/callback"
                      className={`${inputClass} flex-1 min-w-[18rem] font-mono`}
                      aria-label="Callback URL"
                    />
                    <button
                      type="button"
                      onClick={() => void register("other")}
                      disabled={busy !== null || !name.trim() || !redirectUri.trim()}
                      className={primaryButtonClass}
                    >
                      {busy === "other" ? "Registering…" : "Register"}
                    </button>
                  </div>
                  <p className="text-xs text-gray-500">
                    The callback URL must match exactly what the client sends: https, or http only for localhost.
                  </p>
                </div>
              )}

              {entries.showOwnClientGuide && (
                <details className={boxClass}>
                  <summary className="cursor-pointer font-medium text-gray-800">How to configure the client</summary>
                  <ol className="mt-3 space-y-2 list-decimal list-inside">
                    <li>
                      Server URL:{" "}
                      <code className={valueClass}>{data.serverUrl}</code>{" "}
                      <button type="button" onClick={() => void copy(data.serverUrl, "server")} className={copyActionClass}>
                        {copied === "server" ? "Copied" : "Copy"}
                      </button>
                    </li>
                    <li>Authentication: OAuth. Enter the client ID from the list above and leave the client secret empty.</li>
                    <li>Leave the authorization and token URLs empty; the client discovers them from the server.</li>
                    <li>Register the exact callback URL your client uses for its OAuth sign-in. The client&apos;s MCP server settings or its documentation show it.</li>
                    <li>Connecting opens the Microsoft sign-in. Users sign in with their account of this tenant; their role applies as in the portal.</li>
                  </ol>
                </details>
              )}
            </>
          )}
        </div>
      </div>
    </div>
  );
}

/** The copy marker of the card, handed down so that one value at a time reads "Copied". */
type CardCopy = ReturnType<typeof useCopy>;

/** The fields of one Microsoft form: a value to paste comes with Copy, anything else says what to choose. */
function SetupFields({ form, fields, copied, copy }: { form: string; fields: CopilotSetupField[] } & CardCopy) {
  return (
    <ul className="mt-2 space-y-1">
      {fields.map((field) => {
        const key = `${form}:${field.label}`;
        return (
          <li key={field.label} className="flex flex-wrap items-center gap-x-2 gap-y-1">
            <span className="w-full sm:w-48 text-gray-500">{field.label}</span>
            {field.paste ? (
              <>
                <code className={`${valueClass} break-all`}>{field.value}</code>
                <button type="button" onClick={() => void copy(field.value, key)} className={copyActionClass}>
                  {copied === key ? "Copied" : "Copy"}
                </button>
              </>
            ) : (
              <span className="text-gray-900">{field.value}</span>
            )}
          </li>
        );
      })}
    </ul>
  );
}

/** What a Tenant Admin does at Microsoft after registering Microsoft 365 Copilot here, with every value to enter. */
function CopilotSetupSteps({ serverUrl, clientId, copied, copy }: { serverUrl: string; clientId: string } & CardCopy) {
  const setup = copilotSetup(serverUrl, clientId);
  return (
    <ol className="mt-3 space-y-4 list-decimal list-inside">
      <li>
        <a href={TEAMS_DEVELOPER_PORTAL_URL} target="_blank" rel="noopener noreferrer" className={`font-medium ${proseLinkClass}`}>
          Teams Developer Portal
        </a>{" "}
        → Tools → OAuth client registration → Register client. Enter:
        <SetupFields form="oauth-client" fields={setup.oauthClient} copied={copied} copy={copy} />
        <p className="mt-2">
          Save, then copy the{" "}
          <span className="font-medium text-gray-800">OAuth client registration ID</span>.
        </p>
      </li>
      <li>
        <a href={M365_ADMIN_CENTER_URL} target="_blank" rel="noopener noreferrer" className={`font-medium ${proseLinkClass}`}>
          Microsoft 365 admin center
        </a>{" "}
        → Copilot → Connectors. Add the MCP server with:
        <SetupFields form="connector" fields={setup.connector} copied={copied} copy={copy} />
        <p className="mt-2">Then choose Authorize.</p>
      </li>
      <li>
        <span className="font-medium text-gray-800">Each user</span>{" "}
        connects in Copilot under Settings → Sources → Connect and signs in with their account of this tenant. Their role
        applies as in the portal.
      </li>
    </ol>
  );
}
