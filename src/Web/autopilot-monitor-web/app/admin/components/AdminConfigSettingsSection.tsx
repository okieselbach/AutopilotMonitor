"use client";

import type { AdminConfiguration } from "@/types/adminConfig";
import { SectionCardHeader } from "@/components/SectionCardHeader";
import { AGENT_API_URL_PROD, DEVICE_API_URL_PROD } from "@/lib/config";

const DEVICE_HOST = new URL(DEVICE_API_URL_PROD).host;

interface AdminConfigSettingsSectionProps {
  loadingConfig: boolean;
  savingConfig: boolean;
  adminConfig: AdminConfiguration | null;
  globalRateLimit: number;
  setGlobalRateLimit: (value: number) => void;
  userRateLimit: number;
  setUserRateLimit: (value: number) => void;
  portalUserRateLimit: number;
  setPortalUserRateLimit: (value: number) => void;
  globalAdminRateLimit: number;
  setGlobalAdminRateLimit: (value: number) => void;
  platformStatsBlobSasUrl: string;
  setPlatformStatsBlobSasUrl: (value: string) => void;
  agentMigrateApiBaseUrl: string;
  setAgentMigrateApiBaseUrl: (value: string) => void;
  agentMigrateTenantOverridesJson: string;
  setAgentMigrateTenantOverridesJson: (value: string) => void;
  collectorIdleTimeoutMinutes: number;
  setCollectorIdleTimeoutMinutes: (value: number) => void;
  desktopDetectorNoCandidateTimeoutMinutes: number;
  setDesktopDetectorNoCandidateTimeoutMinutes: (value: number) => void;
  slaNotificationCooldownHours: number;
  setSlaNotificationCooldownHours: (value: number) => void;
  allowAgentDowngrade: boolean;
  setAllowAgentDowngrade: (value: boolean) => void;
  enforceClientAppBinding: boolean;
  setEnforceClientAppBinding: (value: boolean) => void;
  mcpClientRegistrationEnabled: boolean;
  setMcpClientRegistrationEnabled: (value: boolean) => void;
  modernDeploymentHarmlessEventIds: string;
  setModernDeploymentHarmlessEventIds: (value: string) => void;
  sessionDeletionKillSwitch: boolean;
  setSessionDeletionKillSwitch: (value: boolean) => void;
  autoApproveNewTenants: boolean;
  setAutoApproveNewTenants: (value: boolean) => void;
  selfServiceAppHomingEnabled: boolean;
  setSelfServiceAppHomingEnabled: (value: boolean) => void;
  peerBenchmarkVisibleToTenants: boolean;
  setPeerBenchmarkVisibleToTenants: (value: boolean) => void;
  imeMsiArchivingEnabled: boolean;
  setImeMsiArchivingEnabled: (value: boolean) => void;
  maxImeMsiDownloadSizeMB: number;
  setMaxImeMsiDownloadSizeMB: (value: number) => void;
  onSave: () => Promise<void>;
}

export function AdminConfigSettingsSection({
  loadingConfig,
  savingConfig,
  adminConfig,
  globalRateLimit,
  setGlobalRateLimit,
  userRateLimit,
  setUserRateLimit,
  portalUserRateLimit,
  setPortalUserRateLimit,
  globalAdminRateLimit,
  setGlobalAdminRateLimit,
  platformStatsBlobSasUrl,
  setPlatformStatsBlobSasUrl,
  agentMigrateApiBaseUrl,
  setAgentMigrateApiBaseUrl,
  agentMigrateTenantOverridesJson,
  setAgentMigrateTenantOverridesJson,
  collectorIdleTimeoutMinutes,
  setCollectorIdleTimeoutMinutes,
  desktopDetectorNoCandidateTimeoutMinutes,
  setDesktopDetectorNoCandidateTimeoutMinutes,
  slaNotificationCooldownHours,
  setSlaNotificationCooldownHours,
  allowAgentDowngrade,
  setAllowAgentDowngrade,
  enforceClientAppBinding,
  setEnforceClientAppBinding,
  mcpClientRegistrationEnabled,
  setMcpClientRegistrationEnabled,
  modernDeploymentHarmlessEventIds,
  setModernDeploymentHarmlessEventIds,
  sessionDeletionKillSwitch,
  setSessionDeletionKillSwitch,
  autoApproveNewTenants,
  setAutoApproveNewTenants,
  selfServiceAppHomingEnabled,
  setSelfServiceAppHomingEnabled,
  peerBenchmarkVisibleToTenants,
  setPeerBenchmarkVisibleToTenants,
  imeMsiArchivingEnabled,
  setImeMsiArchivingEnabled,
  maxImeMsiDownloadSizeMB,
  setMaxImeMsiDownloadSizeMB,
  onSave,
}: AdminConfigSettingsSectionProps) {
  return (
    <div className="bg-gradient-to-br from-indigo-50 to-blue-50 dark:from-gray-800 dark:to-gray-800 border-2 border-indigo-300 dark:border-indigo-700 rounded-lg shadow-lg">
      <SectionCardHeader
        tone="adminIndigo"
        iconPath="M12 15v2m-6 4h12a2 2 0 002-2v-6a2 2 0 00-2-2H6a2 2 0 00-2 2v6a2 2 0 002 2zm10-10V7a4 4 0 00-8 0v4h8z"
        title="Global Settings"
        subtitle="Configure global settings for all tenants"
      />
      <div className="p-6">
        {loadingConfig ? (
          <div className="text-center py-8">
            <div className="animate-spin rounded-full h-8 w-8 border-b-2 border-indigo-600 dark:border-indigo-400 mx-auto"></div>
            <p className="mt-3 text-indigo-800 dark:text-indigo-200 text-sm">Loading configuration...</p>
          </div>
        ) : (
          <div className="space-y-4">
            <div>
              <label className="block">
                <span className="text-indigo-900 dark:text-indigo-100 font-medium">Global Device API Rate Limit (Requests per Minute per Device)</span>
                <p className="text-sm text-indigo-800 dark:text-gray-300 mb-2">
                  Default DoS protection limit for agent/device traffic (keyed per device certificate). Normal enrollment generates ~10-30 requests/min.
                  <br />
                  <strong className="text-indigo-900 dark:text-indigo-100">Note:</strong> Tenants cannot change this value. Global Admins can override it per tenant in the tenant management section (leave the tenant field blank to inherit this global default).
                </p>
                <input
                  type="number"
                  min="1"
                  max="1000"
                  value={globalRateLimit}
                  onChange={(e) => setGlobalRateLimit(parseInt(e.target.value) || 100)}
                  className="mt-1 block w-full px-4 py-2 border border-indigo-300 dark:border-indigo-600 rounded-lg bg-white dark:bg-gray-700 text-gray-900 dark:text-gray-100 placeholder-gray-400 dark:placeholder-gray-500 focus:outline-none focus:ring-2 focus:ring-green-500 focus:border-green-500 transition-colors"
                />
              </label>
            </div>

            <div>
              <label className="block">
                <span className="text-indigo-900 dark:text-indigo-100 font-medium">Portal User API Rate Limit (Requests per Minute per User)</span>
                <p className="text-sm text-indigo-800 dark:text-gray-300 mb-2">
                  Budget for interactive portal sessions, keyed per account (all of a user&apos;s tabs share it). The surface is derived from how the
                  client authenticated (a signed token claim: public client = portal), never from a request header. A cost cap per account, not a
                  security boundary. Applies platform-wide (no per-tenant override, no plan floor). Global Admins use their own budget below.
                </p>
                <input
                  type="number"
                  min="1"
                  max="10000"
                  value={portalUserRateLimit}
                  onChange={(e) => setPortalUserRateLimit(parseInt(e.target.value) || 600)}
                  className="mt-1 block w-full px-4 py-2 border border-indigo-300 dark:border-indigo-600 rounded-lg bg-white dark:bg-gray-700 text-gray-900 dark:text-gray-100 placeholder-gray-400 dark:placeholder-gray-500 focus:outline-none focus:ring-2 focus:ring-green-500 focus:border-green-500 transition-colors"
                />
              </label>
            </div>

            <div>
              <label className="block">
                <span className="text-indigo-900 dark:text-indigo-100 font-medium">MCP &amp; Integrations API Rate Limit (Requests per Minute per User)</span>
                <p className="text-sm text-indigo-800 dark:text-gray-300 mb-2">
                  Budget for requests the MCP server or a server-side integration makes on a user&apos;s behalf (confidential client) and for app-only
                  principals, keyed per account and counted separately from the portal. The per-tenant override and the Pro plan floor apply to this
                  budget; the MCP server additionally enforces its own per-minute tool-call limit and the plan quotas. Global Admins can override it per
                  tenant (blank = inherit this global default).
                </p>
                <input
                  type="number"
                  min="1"
                  max="10000"
                  value={userRateLimit}
                  onChange={(e) => setUserRateLimit(parseInt(e.target.value) || 120)}
                  className="mt-1 block w-full px-4 py-2 border border-indigo-300 dark:border-indigo-600 rounded-lg bg-white dark:bg-gray-700 text-gray-900 dark:text-gray-100 placeholder-gray-400 dark:placeholder-gray-500 focus:outline-none focus:ring-2 focus:ring-green-500 focus:border-green-500 transition-colors"
                />
              </label>
            </div>

            <div>
              <label className="block">
                <span className="text-indigo-900 dark:text-indigo-100 font-medium">Global Admin API Rate Limit (Requests per Minute per Global Admin)</span>
                <p className="text-sm text-indigo-800 dark:text-gray-300 mb-2">
                  Rate limit for Global Admins on every surface (portal and MCP, counted separately), keyed per account. Higher budget for cross-tenant work; not exempt. Applies platform-wide (no per-tenant override).
                </p>
                <input
                  type="number"
                  min="1"
                  max="10000"
                  value={globalAdminRateLimit}
                  onChange={(e) => setGlobalAdminRateLimit(parseInt(e.target.value) || 600)}
                  className="mt-1 block w-full px-4 py-2 border border-indigo-300 dark:border-indigo-600 rounded-lg bg-white dark:bg-gray-700 text-gray-900 dark:text-gray-100 placeholder-gray-400 dark:placeholder-gray-500 focus:outline-none focus:ring-2 focus:ring-green-500 focus:border-green-500 transition-colors"
                />
              </label>
            </div>

            <div>
              <label className="block">
                <span className="text-indigo-900 dark:text-indigo-100 font-medium">Platform Stats Blob Container SAS URL</span>
                <p className="text-sm text-indigo-800 dark:text-gray-300 mb-2">
                  Maintenance publishes two files into this container:
                  <code className="ml-1 mr-1 text-xs bg-indigo-100 dark:bg-indigo-900 dark:text-indigo-200 px-1 rounded">platform-stats.json</code>
                  and
                  <code className="ml-1 text-xs bg-indigo-100 dark:bg-indigo-900 dark:text-indigo-200 px-1 rounded">platform-stats.YYYY-MM-DD.json</code>.
                  The upload is best-effort and does not fail the maintenance run.
                </p>
                <input
                  type="url"
                  value={platformStatsBlobSasUrl}
                  onChange={(e) => setPlatformStatsBlobSasUrl(e.target.value)}
                  placeholder="https://storageaccount.blob.core.windows.net/publicstats?sv=...&sig=..."
                  className="mt-1 block w-full px-4 py-2 border border-indigo-300 dark:border-indigo-600 rounded-lg bg-white dark:bg-gray-700 text-gray-900 dark:text-gray-100 placeholder-gray-400 dark:placeholder-gray-500 focus:outline-none focus:ring-2 focus:ring-green-500 focus:border-green-500 transition-colors font-mono text-sm"
                />
              </label>
            </div>

            <div>
              <label className="block">
                <span className="text-indigo-900 dark:text-indigo-100 font-medium">Agent Endpoint Migration Target (Global)</span>
                <p className="text-sm text-indigo-800 dark:text-gray-300 mb-2">
                  When set, the backend names this URL to devices as <code className="text-xs bg-indigo-100 dark:bg-indigo-900 dark:text-indigo-200 px-1 rounded">MigrateToApiBaseUrl</code> on
                  the agent config channel. The app the URL points to never names it, so no device is sent to where it already is.
                  Agents newer than 2.0.1513 ask the named address first and move only when this backend answers there; agents up to
                  2.0.1513 move at their next start without asking.
                  Only <code className="text-xs bg-indigo-100 dark:bg-indigo-900 dark:text-indigo-200 px-1 rounded">https://*.azurewebsites.net</code> base
                  URLs are accepted (validated server- AND agent-side). Way back from{" "}
                  <code className="text-xs bg-indigo-100 dark:bg-indigo-900 dark:text-indigo-200 px-1 rounded">{DEVICE_HOST}</code> without a release: enter the
                  previous device address, <code className="text-xs bg-indigo-100 dark:bg-indigo-900 dark:text-indigo-200 px-1 rounded">{AGENT_API_URL_PROD}</code>.
                </p>
                <input
                  type="url"
                  value={agentMigrateApiBaseUrl}
                  onChange={(e) => setAgentMigrateApiBaseUrl(e.target.value)}
                  placeholder="https://autopilotmonitor-api-us.azurewebsites.net"
                  className="mt-1 block w-full px-4 py-2 border border-indigo-300 dark:border-indigo-600 rounded-lg bg-white dark:bg-gray-700 text-gray-900 dark:text-gray-100 placeholder-gray-400 dark:placeholder-gray-500 focus:outline-none focus:ring-2 focus:ring-green-500 focus:border-green-500 transition-colors font-mono text-sm"
                />
              </label>
            </div>

            <div>
              <label className="block">
                <span className="text-indigo-900 dark:text-indigo-100 font-medium">Agent Endpoint Migration &mdash; Per-Tenant Overrides (JSON)</span>
                <p className="text-sm text-indigo-800 dark:text-gray-300 mb-2">
                  JSON object mapping tenantId to a target URL: one tenant back to the previous device address, or a per-tenant region move.
                  An entry with an <strong>empty string</strong> value exempts that tenant from the global target above.
                  Overrides win over the global target.
                </p>
                <textarea
                  value={agentMigrateTenantOverridesJson}
                  onChange={(e) => setAgentMigrateTenantOverridesJson(e.target.value)}
                  placeholder='{"11111111-2222-3333-4444-555555555555": "https://autopilotmonitor-api-us.azurewebsites.net", "66666666-7777-8888-9999-000000000000": ""}'
                  rows={3}
                  className="mt-1 block w-full px-4 py-2 border border-indigo-300 dark:border-indigo-600 rounded-lg bg-white dark:bg-gray-700 text-gray-900 dark:text-gray-100 placeholder-gray-400 dark:placeholder-gray-500 focus:outline-none focus:ring-2 focus:ring-green-500 focus:border-green-500 transition-colors font-mono text-sm"
                />
              </label>
            </div>

            <div>
              <label className="block">
                <span className="text-indigo-900 dark:text-indigo-100 font-medium">Collector Idle Timeout (Minutes)</span>
                <p className="text-sm text-indigo-800 dark:text-gray-300 mb-2">
                  Periodic collectors (Performance, Agent Metrics) stop automatically after this many minutes without real enrollment activity
                  (app installs, ESP phase changes, etc.). They restart automatically when new activity is detected.
                  Set to <strong>0</strong> to disable (collectors run indefinitely).
                </p>
                <input
                  type="number"
                  min="0"
                  max="120"
                  value={collectorIdleTimeoutMinutes}
                  onChange={(e) => setCollectorIdleTimeoutMinutes(parseInt(e.target.value) || 0)}
                  className="mt-1 block w-full px-4 py-2 border border-indigo-300 dark:border-indigo-600 rounded-lg bg-white dark:bg-gray-700 text-gray-900 dark:text-gray-100 placeholder-gray-400 dark:placeholder-gray-500 focus:outline-none focus:ring-2 focus:ring-green-500 focus:border-green-500 transition-colors"
                />
              </label>
            </div>

            <div>
              <label className="block">
                <span className="text-indigo-900 dark:text-indigo-100 font-medium">Desktop Detector No-Candidate Timeout (Minutes)</span>
                <p className="text-sm text-indigo-800 dark:text-gray-300 mb-2">
                  The V2 agent&apos;s Desktop Arrival Detector emits a single <code className="text-xs bg-indigo-100 dark:bg-indigo-900 dark:text-indigo-200 px-1 rounded">desktop_detector_no_candidate</code> observability event after this many minutes of polling without detecting either an excluded-user explorer.exe or a real user desktop.
                  State-change-only (NOT a periodic heartbeat) &mdash; fires at most once per agent run. Used to distinguish &quot;user never logged in&quot; from &quot;detector wiring dead post-reboot&quot; in sessions missing <code className="text-xs bg-indigo-100 dark:bg-indigo-900 dark:text-indigo-200 px-1 rounded">desktop_arrived</code>.
                  Set to <strong>0</strong> to disable. Default: <strong>10</strong>. Range: 0&ndash;60.
                </p>
                <input
                  type="number"
                  min="0"
                  max="60"
                  value={desktopDetectorNoCandidateTimeoutMinutes}
                  onChange={(e) => setDesktopDetectorNoCandidateTimeoutMinutes(parseInt(e.target.value) || 0)}
                  className="mt-1 block w-full px-4 py-2 border border-indigo-300 dark:border-indigo-600 rounded-lg bg-white dark:bg-gray-700 text-gray-900 dark:text-gray-100 placeholder-gray-400 dark:placeholder-gray-500 focus:outline-none focus:ring-2 focus:ring-green-500 focus:border-green-500 transition-colors"
                />
              </label>
            </div>

            <div>
              <label className="block">
                <span className="text-indigo-900 dark:text-indigo-100 font-medium">SLA Notification Cooldown (Hours)</span>
                <p className="text-sm text-indigo-800 dark:text-gray-300 mb-2">
                  Minimum interval between repeat SLA breach notifications for the same tenant and breach type
                  (success rate, p95 duration, app install success, consecutive failures). Persisted across host recycles
                  via the <code className="text-xs bg-indigo-100 dark:bg-indigo-900 dark:text-indigo-200 px-1 rounded">SlaTenantStatus</code> table.
                  Default: <strong>24</strong> (one notification per breach type per day). Range: 1&ndash;168.
                </p>
                <input
                  type="number"
                  min="1"
                  max="168"
                  value={slaNotificationCooldownHours}
                  onChange={(e) => setSlaNotificationCooldownHours(parseInt(e.target.value) || 24)}
                  className="mt-1 block w-full px-4 py-2 border border-indigo-300 dark:border-indigo-600 rounded-lg bg-white dark:bg-gray-700 text-gray-900 dark:text-gray-100 placeholder-gray-400 dark:placeholder-gray-500 focus:outline-none focus:ring-2 focus:ring-green-500 focus:border-green-500 transition-colors"
                />
              </label>
            </div>

            <div>
              <label className="flex items-start space-x-3 cursor-pointer">
                <input
                  type="checkbox"
                  checked={allowAgentDowngrade}
                  onChange={(e) => setAllowAgentDowngrade(e.target.checked)}
                  className="mt-1 h-5 w-5 rounded border-indigo-300 dark:border-indigo-600 text-green-600 focus:ring-green-500"
                />
                <span>
                  <span className="text-indigo-900 dark:text-indigo-100 font-medium">Allow agent downgrade</span>
                  <p className="text-sm text-indigo-800 dark:text-gray-300 mt-1">
                    When <strong>off</strong> (default), the agent&apos;s self-updater refuses to install a version strictly lower than the one it is currently running — including via the runtime hash-mismatch force path. Protects dev/pre-release builds from being replaced by the production <code className="text-xs bg-indigo-100 dark:bg-indigo-900 dark:text-indigo-200 px-1 rounded">version.json</code>. Turn on only for controlled rollback scenarios, then turn off again.
                  </p>
                </span>
              </label>
            </div>

            <div>
              <label className="flex items-start space-x-3 cursor-pointer">
                <input
                  type="checkbox"
                  checked={enforceClientAppBinding}
                  onChange={(e) => setEnforceClientAppBinding(e.target.checked)}
                  className="mt-1 h-5 w-5 rounded border-indigo-300 dark:border-indigo-600 text-green-600 focus:ring-green-500"
                />
                <span>
                  <span className="text-indigo-900 dark:text-indigo-100 font-medium">Enforce client-app binding</span>
                  <p className="text-sm text-indigo-800 dark:text-gray-300 mt-1">
                    Applies to user tokens that an application other than Autopilot Monitor obtained, for example a self-hosted AI client using on-behalf-of. Portal and MCP sign-ins are never affected. When{" "}<strong>off</strong>{" "}(default), such requests are only measured (request dimensions{" "}<code className="text-xs bg-indigo-100 dark:bg-indigo-900 dark:text-indigo-200 px-1 rounded">ClientAppBinding</code>{" "}and{" "}<code className="text-xs bg-indigo-100 dark:bg-indigo-900 dark:text-indigo-200 px-1 rounded">ClientAppId</code>). When{" "}<strong>on</strong>, they are accepted only if the tenant added that application as a service principal member, and the user then has read-only access. Switching takes effect within five minutes.
                  </p>
                </span>
              </label>
            </div>

            <div>
              <label className="flex items-start space-x-3 cursor-pointer">
                <input
                  type="checkbox"
                  checked={mcpClientRegistrationEnabled}
                  onChange={(e) => setMcpClientRegistrationEnabled(e.target.checked)}
                  className="mt-1 h-5 w-5 rounded border-indigo-300 dark:border-indigo-600 text-green-600 focus:ring-green-500"
                />
                <span>
                  <span className="text-indigo-900 dark:text-indigo-100 font-medium">AI client registration</span>
                  <p className="text-sm text-indigo-800 dark:text-gray-300 mt-1">
                    When{" "}<strong>on</strong>, Tenant Admins see Registered AI clients under Settings → Tenant → AI Integration and can register an OAuth callback for their tenant: the one Microsoft uses for Microsoft 365 Copilot, or the exact one of an AI client their organization hosts itself. Such a client then signs in through the MCP server, bound to that tenant. When{" "}<strong>off</strong>{" "}(default), that part is hidden and existing registrations stop working within a few minutes (kill switch).
                  </p>
                </span>
              </label>
            </div>

            <div>
              <label className="block">
                <span className="text-indigo-900 dark:text-indigo-100 font-medium">ModernDeployment Harmless EventIDs</span>
                <p className="text-sm text-indigo-800 dark:text-gray-300 mb-2">
                  Comma-separated list of Windows ModernDeployment EventIDs that should be treated as noise.
                  Matching Error/Warning events get downgraded to <strong>Debug</strong> in the session timeline
                  and are ignored by the stall-probe anomaly scan. Critical (Level 1) is never downgraded.
                  Defaults: <code className="text-xs bg-indigo-100 dark:bg-indigo-900 dark:text-indigo-200 px-1 rounded">100, 1005, 1010</code>.
                </p>
                <input
                  type="text"
                  value={modernDeploymentHarmlessEventIds}
                  onChange={(e) => setModernDeploymentHarmlessEventIds(e.target.value)}
                  placeholder="100, 1005, 1010"
                  className="mt-1 block w-full px-4 py-2 border border-indigo-300 dark:border-indigo-600 rounded-lg bg-white dark:bg-gray-700 text-gray-900 dark:text-gray-100 placeholder-gray-400 dark:placeholder-gray-500 focus:outline-none focus:ring-2 focus:ring-green-500 focus:border-green-500 transition-colors font-mono text-sm"
                />
              </label>
            </div>

            <div>
              <label className="flex items-start space-x-3 cursor-pointer">
                <input
                  type="checkbox"
                  checked={autoApproveNewTenants}
                  onChange={(e) => setAutoApproveNewTenants(e.target.checked)}
                  className="mt-1 h-5 w-5 rounded border-indigo-300 dark:border-indigo-600 text-indigo-600 accent-indigo-600 focus:ring-indigo-500"
                />
                <span>
                  <span className="text-indigo-900 dark:text-indigo-100 font-medium">Auto-approve new tenant signups</span>
                  <p className="text-sm text-indigo-800 dark:text-gray-300 mt-1">
                    When <strong>on</strong>, a new tenant is activated automatically ~1 minute after its first
                    sign-in (signup notifications still fire, and each auto-activation is recorded as a
                    <code className="text-xs bg-indigo-100 dark:bg-indigo-900 dark:text-indigo-200 px-1 rounded">TenantAutoApproved</code> ops
                    event). When <strong>off</strong>, every signup waits for a manual approval in Tenant
                    Management — flip it off any time to return to manual vetting, e.g. on abuse.
                    Default <strong>off</strong>.
                  </p>
                </span>
              </label>
            </div>

            <div>
              <label className="flex items-start space-x-3 cursor-pointer">
                <input
                  type="checkbox"
                  checked={selfServiceAppHomingEnabled}
                  onChange={(e) => setSelfServiceAppHomingEnabled(e.target.checked)}
                  className="mt-1 h-5 w-5 rounded border-indigo-300 dark:border-indigo-600 text-indigo-600 accent-indigo-600 focus:ring-indigo-500"
                />
                <span>
                  <span className="text-indigo-900 dark:text-indigo-100 font-medium">Self-service app homing (legacy → new app)</span>
                  <p className="text-sm text-indigo-800 dark:text-gray-300 mt-1">
                    When <strong>on</strong>, the Graph consent flow funnels legacy-homed tenants to the
                    <strong> new</strong> app registration and automatically switches their homing once
                    admin consent is verified (recorded as an
                    <code className="text-xs bg-indigo-100 dark:bg-indigo-900 dark:text-indigo-200 px-1 rounded">AppHomingFlipped</code> ops
                    event); tenant admins may also switch manually from their settings. When
                    <strong> off</strong> (kill switch), consent URLs target the homed app again and only
                    Global Admins can switch tenants. Default <strong>off</strong>.
                  </p>
                </span>
              </label>
            </div>

            <div>
              <label className="flex items-start space-x-3 cursor-pointer">
                <input
                  type="checkbox"
                  checked={peerBenchmarkVisibleToTenants}
                  onChange={(e) => setPeerBenchmarkVisibleToTenants(e.target.checked)}
                  className="mt-1 h-5 w-5 rounded border-indigo-300 dark:border-indigo-600 text-indigo-600 accent-indigo-600 focus:ring-indigo-500"
                />
                <span>
                  <span className="text-indigo-900 dark:text-indigo-100 font-medium">Show peer benchmark to tenants</span>
                  <p className="text-sm text-indigo-800 dark:text-gray-300 mt-1">
                    When <strong>on</strong>, every tenant member sees &ldquo;How you compare&rdquo; on Fleet
                    Health and the comparison hints in Time attribution and on the session page. When
                    <strong> off</strong>, only Global Admins see it. A tenant excluded in Tenant Management
                    sees it in neither case. Default <strong>off</strong>.
                  </p>
                </span>
              </label>
            </div>

            <div>
              <label className="flex items-start space-x-3 cursor-pointer">
                <input
                  type="checkbox"
                  checked={imeMsiArchivingEnabled}
                  onChange={(e) => setImeMsiArchivingEnabled(e.target.checked)}
                  className="mt-1 h-5 w-5 rounded border-indigo-300 dark:border-indigo-600 text-indigo-600 accent-indigo-600 focus:ring-indigo-500"
                />
                <span>
                  <span className="text-indigo-900 dark:text-indigo-100 font-medium">IME installer archiving</span>
                  <p className="text-sm text-indigo-800 dark:text-gray-300 mt-1">
                    When <strong>on</strong>, the first fleet-wide sighting of a new IME version downloads
                    the installer (from the CSP-reported, allowlisted URL) into the permanent
                    <code className="ml-1 text-xs bg-indigo-100 dark:bg-indigo-900 dark:text-indigo-200 px-1 rounded">ime-archive</code> blob
                    container — roughly one small download per Microsoft IME release. The outcome is
                    visible per version in the IME version history. When <strong>off</strong>, queued
                    archive jobs wait (they are not dropped). Default <strong>on</strong>.
                  </p>
                </span>
              </label>
            </div>

            <div>
              <label className="block">
                <span className="text-indigo-900 dark:text-indigo-100 font-medium">IME installer download size cap (MB)</span>
                <p className="text-sm text-indigo-800 dark:text-gray-300 mb-2">
                  Safety cap for the IME installer download (the MSI is ~12 MB today). Generous on
                  purpose so a legitimately grown installer is never missed, while a wrong URL can
                  still not stream gigabytes into the archive. 0 = unlimited. Default 250.
                </p>
                <input
                  type="number"
                  min="0"
                  max="10000"
                  value={maxImeMsiDownloadSizeMB}
                  onChange={(e) => setMaxImeMsiDownloadSizeMB(parseInt(e.target.value) || 0)}
                  className="mt-1 block w-full px-4 py-2 border border-indigo-300 dark:border-indigo-600 rounded-lg bg-white dark:bg-gray-700 text-gray-900 dark:text-gray-100 placeholder-gray-400 dark:placeholder-gray-500 focus:outline-none focus:ring-2 focus:ring-green-500 focus:border-green-500 transition-colors"
                />
              </label>
            </div>

            <div>
              <label className="flex items-start space-x-3 cursor-pointer">
                <input
                  type="checkbox"
                  checked={sessionDeletionKillSwitch}
                  onChange={(e) => setSessionDeletionKillSwitch(e.target.checked)}
                  className="mt-1 h-5 w-5 rounded border-red-300 dark:border-red-600 text-red-600 accent-red-600 focus:ring-red-500"
                />
                <span>
                  <span className="text-red-900 dark:text-red-100 font-medium">Cascade-Delete Kill-Switch (emergency)</span>
                  <p className="text-sm text-red-800 dark:text-gray-300 mt-1">
                    Global emergency stop for the cascade-deletion subsystem. When <strong>on</strong>: the cascade producer
                    returns <code className="text-xs bg-red-100 dark:bg-red-900 dark:text-red-200 px-1 rounded">503 Service Unavailable</code>{" "}
                    and the cascade worker pauses on entry. Flip on if a runaway cascade or storage incident requires
                    halting all session-delete activity across all tenants. Default <strong>off</strong>.
                  </p>
                </span>
              </label>
            </div>

            {adminConfig && (
              <div className="bg-blue-50 dark:bg-gray-700 border border-blue-200 dark:border-indigo-600 rounded-lg p-3">
                <div className="flex items-start space-x-2">
                  <svg className="w-5 h-5 text-blue-600 dark:text-indigo-400 mt-0.5 flex-shrink-0" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                    <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M13 16h-1v-4h-1m1-4h.01M21 12a9 9 0 11-18 0 9 9 0 0118 0z" />
                  </svg>
                  <div className="text-sm text-blue-800 dark:text-gray-200">
                    <p className="font-medium">Configuration Info</p>
                    <p className="mt-1">Last updated: {new Date(adminConfig.lastUpdated).toLocaleString()}</p>
                    <p>Updated by: {adminConfig.updatedBy}</p>
                  </div>
                </div>
              </div>
            )}

            <div className="flex items-center justify-end space-x-3 pt-2">
              <button
                onClick={onSave}
                disabled={savingConfig}
                className="px-5 py-2 bg-gradient-to-r from-indigo-600 to-blue-600 text-white rounded-md hover:from-indigo-700 hover:to-blue-700 disabled:opacity-50 disabled:cursor-not-allowed transition-all shadow-md hover:shadow-lg flex items-center space-x-2"
              >
                {savingConfig ? (
                  <>
                    <div className="animate-spin rounded-full h-4 w-4 border-b-2 border-white"></div>
                    <span>Saving...</span>
                  </>
                ) : (
                  <span>Save Configuration</span>
                )}
              </button>
            </div>
          </div>
        )}
      </div>
    </div>
  );
}
