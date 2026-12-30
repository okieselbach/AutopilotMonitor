/**
 * Typed API URL builder
 * All backend endpoint URLs are defined here for type-safety and maintainability.
 */
import { API_BASE_URL } from "@/lib/config";
import type { BackupOutcome } from "@/lib/generated/wire-types.generated";
import { appInstallSourceParam } from "@/lib/appInstallSources";
import type { PushScope } from "@/lib/pushPortal";

function qs(params: Record<string, string | undefined>): string {
  const p = new URLSearchParams();
  for (const [key, value] of Object.entries(params)) {
    if (value !== undefined && value !== "") p.set(key, value);
  }
  const str = p.toString();
  return str ? `?${str}` : "";
}

/** Route prefix of the two Web Push families; anything but "platform" is the own-tenant family. */
function pushRoot(scope: PushScope): string {
  return scope === "platform" ? "global/push" : "push";
}

export const api = {
  // ── Auth ──────────────────────────────────────────────────────────────────
  auth: {
    /** signupConsent: this tab's sign-in came through the get-started Terms + DPA tick (lib/signupConsent.ts). */
    me: (opts?: { signupConsent?: boolean }) =>
      `${API_BASE_URL}/api/auth/me${qs({ signupConsent: opts?.signupConsent ? "1" : undefined })}`,
    whatsNewSeen: () => `${API_BASE_URL}/api/auth/me/whats-new-seen`,
    /** POST — accepts the Terms + DPA for the caller's own tenant (portal dialog); 204. */
    dpaAcceptance: () => `${API_BASE_URL}/api/auth/dpa-acceptance`,
  },

  // ── Sessions ──────────────────────────────────────────────────────────────
  sessions: {
    list: (
      tenantId?: string,
      days?: number,
      opts?: { pageSize?: number; continuation?: string },
    ) =>
      `${API_BASE_URL}/api/sessions${qs({
        tenantId,
        days: days?.toString(),
        pageSize: opts?.pageSize?.toString(),
        continuation: opts?.continuation,
      })}`,
    get: (sessionId: string, tenantId?: string) =>
      `${API_BASE_URL}/api/sessions/${encodeURIComponent(sessionId)}${qs({ tenantId })}`,
    events: (
      sessionId: string,
      tenantId?: string,
      opts?: { pageSize?: number; continuation?: string },
    ) =>
      `${API_BASE_URL}/api/sessions/${encodeURIComponent(sessionId)}/events${qs({
        tenantId,
        pageSize: opts?.pageSize?.toString(),
        continuation: opts?.continuation,
      })}`,
    delete: (sessionId: string, tenantId: string) =>
      `${API_BASE_URL}/api/sessions/${encodeURIComponent(sessionId)}${qs({ tenantId })}`,
    analysis: (sessionId: string, tenantId?: string, reanalyze?: boolean) =>
      `${API_BASE_URL}/api/sessions/${encodeURIComponent(sessionId)}/analysis${qs({ tenantId, ...(reanalyze ? { reanalyze: "true" } : {}) })}`,
    vulnerabilityReport: (sessionId: string, tenantId?: string, rescan?: boolean) =>
      `${API_BASE_URL}/api/sessions/${encodeURIComponent(sessionId)}/vulnerability-report${qs({ tenantId, ...(rescan ? { rescan: "true" } : {}) })}`,
    // F1 time attribution: pre-computed breakdown row (null for pre-feature / non-terminal /
    // Incomplete sessions — the lane is simply omitted, nothing is re-derived client-side).
    timeAttribution: (sessionId: string, tenantId?: string) =>
      `${API_BASE_URL}/api/sessions/${encodeURIComponent(sessionId)}/time-attribution${qs({ tenantId })}`,
    // The session's verdict (DiagnosisHeadline, D-357): outcome, cause, failed step, culprits.
    diagnosis: (sessionId: string, tenantId?: string) =>
      `${API_BASE_URL}/api/sessions/${encodeURIComponent(sessionId)}/diagnosis${qs({ tenantId })}`,
    markFailed: (sessionId: string, tenantId?: string) =>
      `${API_BASE_URL}/api/sessions/${encodeURIComponent(sessionId)}/mark-failed${qs({ tenantId })}`,
    markSucceeded: (sessionId: string, tenantId?: string) =>
      `${API_BASE_URL}/api/sessions/${encodeURIComponent(sessionId)}/mark-succeeded${qs({ tenantId })}`,
    // POST { type, reason } — queues a ServerAction delivered with the agent's next ingest
    // response (e.g. request_diagnostics for the "Collect Logs" button).
    queueAction: (sessionId: string, tenantId?: string) =>
      `${API_BASE_URL}/api/sessions/${encodeURIComponent(sessionId)}/actions${qs({ tenantId })}`,
    report: (sessionId: string, tenantId?: string) =>
      `${API_BASE_URL}/api/sessions/${encodeURIComponent(sessionId)}/report${qs({ tenantId })}`,
    // GET — all annotation lanes visible to the caller (backend hides the globaladmin
    // lane from callers without global scope).
    annotations: (sessionId: string, tenantId?: string) =>
      `${API_BASE_URL}/api/sessions/${encodeURIComponent(sessionId)}/annotations${qs({ tenantId })}`,
    // PUT { verdict, note } — upserts one lane; both fields null/empty clears it.
    annotation: (sessionId: string, lane: string, tenantId?: string) =>
      `${API_BASE_URL}/api/sessions/${encodeURIComponent(sessionId)}/annotations/${encodeURIComponent(lane)}${qs({ tenantId })}`,
    // GET/PUT/DELETE — "notify my paired devices when this session ends" (plan push-relay).
    // TenantAdminOrOperator with query-param tenant scoping like the annotations route, so the
    // session's tenant travels as ?tenantId= exactly as the page passes it there.
    watch: (sessionId: string, tenantId?: string) =>
      `${API_BASE_URL}/api/sessions/${encodeURIComponent(sessionId)}/watch${qs({ tenantId })}`,
    quickSearch: (q: string) =>
      `${API_BASE_URL}/api/search/quick${qs({ q })}`,
    // Server-side free-text search (dashboard search box) — substring across the same
    // fields the client-side filter uses; JWT-bound tenant. Paginated like list().
    search: (q: string, opts?: { pageSize?: number; continuation?: string }) =>
      `${API_BASE_URL}/api/search/sessions${qs({
        q,
        pageSize: opts?.pageSize?.toString(),
        continuation: opts?.continuation,
      })}`,
    // NOTE: lives under /api/stats/sessions (NOT /api/sessions/stats) — Azure
    // Functions' router lets a literal "sessions/stats" be eaten by the sibling
    // "sessions/{sessionId}" function, which then 404s on "stats" not parsing
    // as a GUID. Symmetric path used for the GA variant in globalSessions.stats.
    stats: (opts?: { days?: number }) =>
      `${API_BASE_URL}/api/stats/sessions${qs({ days: opts?.days?.toString() })}`,
  },

  // ── Global Sessions (global admin) ────────────────────────────────────────
  globalSessions: {
    list: (
      tenantId?: string,
      days?: number,
      opts?: { pageSize?: number; continuation?: string },
    ) =>
      `${API_BASE_URL}/api/global/sessions${qs({
        tenantId,
        days: days?.toString(),
        pageSize: opts?.pageSize?.toString(),
        continuation: opts?.continuation,
      })}`,
    stats: (opts?: { tenantId?: string; days?: number }) =>
      `${API_BASE_URL}/api/global/stats/sessions${qs({
        tenantId: opts?.tenantId,
        days: opts?.days?.toString(),
      })}`,
    // Cross-tenant variant of sessions.search; tenantId narrows to one tenant (filter,
    // not authorization — the route is GlobalReadOrAdmin).
    search: (q: string, tenantId?: string, opts?: { pageSize?: number; continuation?: string }) =>
      `${API_BASE_URL}/api/global/search/sessions${qs({
        q,
        tenantId,
        pageSize: opts?.pageSize?.toString(),
        continuation: opts?.continuation,
      })}`,
  },

  // ── Config ────────────────────────────────────────────────────────────────
  config: {
    all: () => `${API_BASE_URL}/api/config/all`,
    // GET only: writes go through `fields` (there is no full-model PUT, D-290).
    tenant: (tenantId: string) => `${API_BASE_URL}/api/config/${encodeURIComponent(tenantId)}`,
    /**
     * PATCH — transactional field-level config write (TenantAdminOrGA, own row):
     * { fields: { <wireFieldName>: value | null, ... }, reason?: string }. The backend
     * verifies exactly those fields changed and rolls back on drift; every write snapshots
     * to ConfigurationBackups first. The Settings sections save through this per section.
     */
    fields: (tenantId: string) => `${API_BASE_URL}/api/config/${encodeURIComponent(tenantId)}/fields`,
    // Same PATCH, labelled: the session-detail Collect Logs quick-config dialog. The backend
    // maps the intent to write source "portal-collect-logs" and emits the dedicated
    // CollectLogsQuickConfigEnabled ops event instead of the generic DiagnosticsUploadEnabled.
    fieldsCollectLogsQuickConfig: (tenantId: string) => `${API_BASE_URL}/api/config/${encodeURIComponent(tenantId)}/fields?intent=collect-logs`,
    featureFlags: (tenantId: string) => `${API_BASE_URL}/api/config/${encodeURIComponent(tenantId)}/feature-flags`,
    /**
     * GET — GA-only: the AgentConfigResponse an agent of the tenant receives right now (same
     * derivation as agent/config, minus the per-device kill verdict). Optional agentVersion
     * selects the hash-oracle line like X-Agent-Version would; absent = the current line.
     */
    effectiveAgentConfig: (tenantId: string, agentVersion?: string) =>
      `${API_BASE_URL}/api/config/${encodeURIComponent(tenantId)}/effective-agent-config${agentVersion ? `?agentVersion=${encodeURIComponent(agentVersion)}` : ''}`,
    /** PATCH — GA-only plan/trial mutation: { planTier?, trialExpiresUtc?: ISO | null }. */
    plan: (tenantId: string) => `${API_BASE_URL}/api/config/${encodeURIComponent(tenantId)}/plan`,
    /** POST — tenant-admin self-service 30-day Pro trial (once per tenant, 409 after). */
    trial: (tenantId: string) => `${API_BASE_URL}/api/config/${encodeURIComponent(tenantId)}/trial`,
    /** POST — setup guide marker: { step: "settings" | "hardware" | "dismiss" | "restore" }. */
    setupGuide: (tenantId: string) => `${API_BASE_URL}/api/config/${encodeURIComponent(tenantId)}/setup-guide`,
    autopilotConsentUrl: (tenantId: string, redirectUri: string) =>
      `${API_BASE_URL}/api/config/${encodeURIComponent(tenantId)}/autopilot-device-validation/consent-url${qs({ redirectUri })}`,
    autopilotConsentStatus: (tenantId: string) =>
      `${API_BASE_URL}/api/config/${encodeURIComponent(tenantId)}/autopilot-device-validation/consent-status`,
    autopilotConsentFailure: (tenantId: string) =>
      `${API_BASE_URL}/api/config/${encodeURIComponent(tenantId)}/autopilot-device-validation/consent-failure`,
    autopilotConsentSuccess: (tenantId: string) =>
      `${API_BASE_URL}/api/config/${encodeURIComponent(tenantId)}/autopilot-device-validation/consent-success`,
    /**
     * Probe whether the app's core validation permission is already effectively granted in
     * the tenant (pre-approved by someone with consent rights), so a rights-less admin can be
     * enabled without running the failing /adminconsent redirect. Returns
     * { accessPresent, isTransient, requiredPermission }.
     */
    autopilotAccessCheck: (tenantId: string) =>
      `${API_BASE_URL}/api/config/${encodeURIComponent(tenantId)}/autopilot-device-validation/access-check`,
    /**
     * POST — dual app-reg homing flip: { target: "primary" | "legacy", force?: boolean }.
     * Tenant admins: target "primary" only, no force, kill-switch flag on, consent probe must
     * pass. Global Admins: both directions, force skips the probe.
     */
    appHoming: (tenantId: string) =>
      `${API_BASE_URL}/api/config/${encodeURIComponent(tenantId)}/app-homing`,
    testNotification: (tenantId: string) =>
      `${API_BASE_URL}/api/config/${encodeURIComponent(tenantId)}/test-notification`,
    /** GET — delivery status of the tenant's saved notification channels (admin tier, like the test). */
    channelHealth: (tenantId: string) =>
      `${API_BASE_URL}/api/config/${encodeURIComponent(tenantId)}/notification-channel-health`,
    latestVersions: (opts?: { refresh?: boolean }) =>
      `${API_BASE_URL}/api/config/latest-versions${qs({ refresh: opts?.refresh ? "true" : undefined })}`,
  },

  // ── Graph add-on permissions (optional capabilities) ─────────────────────
  graphPermissions: {
    /** GET status of optional Graph add-on permissions for the tenant (admin-only). */
    status: (tenantId: string) =>
      `${API_BASE_URL}/api/tenants/${encodeURIComponent(tenantId)}/graph-permissions/status`,
    /** POST to invalidate the backend's cached roles after a grant script run. */
    refresh: (tenantId: string) =>
      `${API_BASE_URL}/api/tenants/${encodeURIComponent(tenantId)}/graph-permissions/refresh`,
    /** POST endpoint to resolve Intune script display names; body carries the refs array. */
    scriptDisplayNames: (tenantId: string) =>
      `${API_BASE_URL}/api/tenants/${encodeURIComponent(tenantId)}/scripts/display-names`,
  },

  // ── Global Config (global admin) ──────────────────────────────────────────
  globalConfig: {
    get: () => `${API_BASE_URL}/api/global/config`,
    /** PATCH with only the changed fields (D-285) — there is no full-model PUT. */
    update: () => `${API_BASE_URL}/api/global/config`,
    /** Sends a test notification to one saved platform (ops) channel. */
    testOpsChannel: () => `${API_BASE_URL}/api/global/config/test-ops-channel`,
    /** GET — delivery status of the saved platform (ops) channels. */
    opsChannelHealth: () => `${API_BASE_URL}/api/global/config/ops-channel-health`,
    // NOTE: there is deliberately no per-tenant variant — /api/global/config/{tenantId} does
    // not exist in the backend. A tenant's member-readable flags (incl. unrestrictedMode)
    // come from config.featureFlags, which a GA may call cross-tenant (MemberRead bypass).
  },

  // ── Tenants ───────────────────────────────────────────────────────────────
  tenants: {
    admins: (tenantId: string) =>
      `${API_BASE_URL}/api/tenants/${encodeURIComponent(tenantId)}/admins`,
    admin: (tenantId: string, adminUpn: string) =>
      `${API_BASE_URL}/api/tenants/${encodeURIComponent(tenantId)}/admins/${encodeURIComponent(adminUpn)}`,
    adminAction: (tenantId: string, adminUpn: string, action: string) =>
      `${API_BASE_URL}/api/tenants/${encodeURIComponent(tenantId)}/admins/${encodeURIComponent(adminUpn)}/${encodeURIComponent(action)}`,
    adminPermissions: (tenantId: string, adminUpn: string) =>
      `${API_BASE_URL}/api/tenants/${encodeURIComponent(tenantId)}/admins/${encodeURIComponent(adminUpn)}/permissions`,
    // MCP client registrations of a tenant (Tenant Admin).
    mcpClientRegistrations: (tenantId: string) =>
      `${API_BASE_URL}/api/tenants/${encodeURIComponent(tenantId)}/mcp-client-registrations`,
    mcpClientRegistration: (tenantId: string, registrationId: string) =>
      `${API_BASE_URL}/api/tenants/${encodeURIComponent(tenantId)}/mcp-client-registrations/${encodeURIComponent(registrationId)}`,
    offboard: (tenantId: string) =>
      `${API_BASE_URL}/api/tenants/${encodeURIComponent(tenantId)}/offboard`,
    offboardFeedback: (tenantId: string) =>
      `${API_BASE_URL}/api/tenants/${encodeURIComponent(tenantId)}/offboard/feedback`,
    // Offboarding record + operator retry of a Failed run (Global Admin tooling, /api/global/*).
    offboardingStatus: (tenantId: string) =>
      `${API_BASE_URL}/api/global/tenants/${encodeURIComponent(tenantId)}/offboarding`,
    offboardingRetry: (tenantId: string) =>
      `${API_BASE_URL}/api/global/tenants/${encodeURIComponent(tenantId)}/offboarding/retry`,
    // Domains the platform has seen for a tenant, each checked against Entra (tenant editor, /api/global/*).
    domains: (tenantId: string) =>
      `${API_BASE_URL}/api/global/tenants/${encodeURIComponent(tenantId)}/domains`,
  },

  // ── Devices ───────────────────────────────────────────────────────────────
  devices: {
    blocked: (tenantId: string) =>
      `${API_BASE_URL}/api/devices/blocked${qs({ tenantId })}`,
    block: () => `${API_BASE_URL}/api/devices/block`,
    // Serials may contain '/': a query value, never a path segment (the host decodes %2F before routing).
    unblock: (serialNumber: string, tenantId: string) =>
      `${API_BASE_URL}/api/devices/block${qs({ serialNumber, tenantId })}`,
    allBlocked: () => `${API_BASE_URL}/api/global/devices/blocked`,
  },

  // ── Versions ──────────────────────────────────────────────────────────────
  versions: {
    blocked: () => `${API_BASE_URL}/api/versions/blocked`,
    block: () => `${API_BASE_URL}/api/versions/block`,
    unblock: (pattern: string) =>
      `${API_BASE_URL}/api/versions/block/${encodeURIComponent(pattern)}`,
  },

  // ── Rules ─────────────────────────────────────────────────────────────────
  rules: {
    analyze: () => `${API_BASE_URL}/api/rules/analyze`,
    analyzeRule: (ruleId: string) =>
      `${API_BASE_URL}/api/rules/analyze/${encodeURIComponent(ruleId)}`,
    analyzeRuleFromTemplate: (ruleId: string) =>
      `${API_BASE_URL}/api/rules/analyze/${encodeURIComponent(ruleId)}/create-from-template`,
    // Side-effect-free dry-run of a draft against one session; a platform role may name any tenant's
    // session (the backend resolves its tenant), everyone else stays in the token's tenant.
    analyzeDryRun: () => `${API_BASE_URL}/api/rules/analyze/dryrun`,
    globalAnalyze: (tenantId?: string) =>
      `${API_BASE_URL}/api/global/rules/analyze${qs({ tenantId })}`,
    // Cross-tenant edit/toggle/delete of an existing analyze rule (Global Admin override). PUT/DELETE
    // to the JWT-scoped analyzeRule would misroute to the GA's OWN tenant; this carries the target tenant.
    globalAnalyzeRule: (ruleId: string, tenantId?: string) =>
      `${API_BASE_URL}/api/global/rules/analyze/${encodeURIComponent(ruleId)}${qs({ tenantId })}`,
    gather: (tenantId?: string) =>
      `${API_BASE_URL}/api/rules/gather${qs({ tenantId })}`,
    gatherRule: (ruleId: string, tenantId?: string) =>
      `${API_BASE_URL}/api/rules/gather/${encodeURIComponent(ruleId)}${qs({ tenantId })}`,
    globalGather: (tenantId?: string) =>
      `${API_BASE_URL}/api/global/rules/gather${qs({ tenantId })}`,
    // Cross-tenant edit/toggle/delete of an existing gather rule (Global Admin override) — see globalAnalyzeRule.
    globalGatherRule: (ruleId: string, tenantId?: string) =>
      `${API_BASE_URL}/api/global/rules/gather/${encodeURIComponent(ruleId)}${qs({ tenantId })}`,
    reseedFromGitHub: (type: "analyze" | "gather" | "ime" | "all") =>
      `${API_BASE_URL}/api/rules/reseed-from-github${qs({ type })}`,
    imeLogPatterns: () => `${API_BASE_URL}/api/rules/ime-log-patterns`,
    imeLogPattern: (patternId: string) =>
      `${API_BASE_URL}/api/rules/ime-log-patterns/${encodeURIComponent(patternId)}${qs({ global: "true" })}`,
  },

  // ── Metrics ───────────────────────────────────────────────────────────────
  metrics: {
    usage: (tenantId?: string, days?: number) =>
      `${API_BASE_URL}/api/metrics/usage${qs({ tenantId, days: days?.toString() })}`,
    globalUsage: (tenantId?: string, days?: number) =>
      `${API_BASE_URL}/api/global/metrics/usage${qs({ tenantId, days: days?.toString() })}`,
    // Cross-tenant live presence: web users active within the last windowMinutes (GA / Global Reader).
    activeUsers: (windowMinutes?: number) =>
      `${API_BASE_URL}/api/global/presence${qs({ windowMinutes: windowMinutes != null ? String(windowMinutes) : undefined })}`,
    app: (tenantId: string, days: number) =>
      `${API_BASE_URL}/api/metrics/app${qs({ tenantId, days: String(days) })}`,
    globalApp: (days: number, tenantId?: string) =>
      `${API_BASE_URL}/api/global/metrics/app${qs({ days: String(days), tenantId })}`,
    // Server-aggregated Fleet Health (replaces client-side raw-session aggregation).
    // excludeGroupTags: the group-tag view filter, comma-separated (empty = none).
    fleetHealth: (days: number, excludeGroupTags?: string, excludeUntagged?: boolean) =>
      `${API_BASE_URL}/api/metrics/fleet-health${qs({ days: String(days), excludeGroupTags, excludeUntagged: excludeUntagged ? "true" : undefined })}`,
    globalFleetHealth: (days: number, tenantId?: string, excludeGroupTags?: string, excludeUntagged?: boolean) =>
      `${API_BASE_URL}/api/global/metrics/fleet-health${qs({ days: String(days), tenantId, excludeGroupTags, excludeUntagged: excludeUntagged ? "true" : undefined })}`,
    // F1 time attribution fleet rollups (fixed rolling 30d window — sweep-maintained;
    // per-day medians cannot be merged into arbitrary ranges honestly).
    timeAttribution: () =>
      `${API_BASE_URL}/api/metrics/time-attribution`,
    globalTimeAttribution: (tenantId?: string) =>
      `${API_BASE_URL}/api/global/metrics/time-attribution${qs({ tenantId })}`,
    // Peer benchmark: each comparison group next to the other organizations (fixed windows per
    // group, computed daily). Answers 404 when the caller may not see it; the portal asks only
    // after the tenant's feature flags say peerBenchmarkVisible. One route for every caller:
    // tenantId enables the GA/delegated cross-tenant read (TenantScoping.QueryParam).
    peerBenchmark: (tenantId?: string) =>
      `${API_BASE_URL}/api/metrics/peer-benchmark${qs({ tenantId })}`,
    // F2 device history: one device's terminal-session chain by serial; with sessionId the
    // response carries that session's server-computed attempt number (no client re-derivation).
    // tenantId enables the GA/delegated cross-tenant read (TenantScoping.QueryParam).
    deviceHistory: (serialNumber: string, sessionId?: string, tenantId?: string) =>
      `${API_BASE_URL}/api/metrics/device-history${qs({ serialNumber, sessionId, tenantId })}`,
    // F2 First-Time-Right rollups: daily counts are additive, so unlike time attribution the
    // window follows the page's days selector honestly (window rate = sum of daily rows).
    deviceJourneys: (days: number) =>
      `${API_BASE_URL}/api/metrics/device-journeys${qs({ days: String(days) })}`,
    globalDeviceJourneys: (days: number, tenantId?: string) =>
      `${API_BASE_URL}/api/global/metrics/device-journeys${qs({ days: String(days), tenantId })}`,
    // IME pattern health (operator-only; GlobalReadOrAdmin): version × pattern hit-rate matrix
    // from the agents' session-end ime_pattern_hits histograms, fleet baseline, open drift alerts.
    globalImePatternHealth: () =>
      `${API_BASE_URL}/api/metrics/ime-pattern-health`,
    // Verdict calibration matrix (operator-only; GlobalReadOrAdmin). Omit tenantId for the
    // cross-tenant aggregate. Daily rows are additive, so the window follows days honestly.
    globalVerdictCalibration: (days: number, tenantId?: string) =>
      `${API_BASE_URL}/api/global/metrics/verdict-calibration${qs({ days: String(days), tenantId })}`,
    // Tenant activity (operator-only; GlobalReadOrAdmin): every signed-up tenant's enrollments, lifecycle stage and
    // portal users over the last `days` full UTC days, against the days before.
    globalTenantActivity: (days: number) =>
      `${API_BASE_URL}/api/global/metrics/tenant-activity${qs({ days: String(days) })}`,
    // Which backend address every tenant's devices report to (operator-only; GlobalReadOrAdmin).
    globalTenantDeviceEndpoints: () => `${API_BASE_URL}/api/global/metrics/tenant-device-endpoints`,
    // Every tenant that was offboarded, with the sessions it had stored by then (operator-only; GlobalReadOrAdmin).
    globalOffboardedTenants: () => `${API_BASE_URL}/api/global/metrics/offboarded-tenants`,
    geographic: (tenantId: string, days: number, groupBy: string) =>
      `${API_BASE_URL}/api/metrics/geographic${qs({ tenantId, days: String(days), groupBy })}`,
    globalGeographic: (days: number, groupBy: string, tenantId?: string) =>
      `${API_BASE_URL}/api/global/metrics/geographic${qs({ days: String(days), groupBy, tenantId })}`,
    // ?full=1 — UI needs the full LocationSessionRow shape for the page table; default
    // is now lean (~15 fields/row) so MCP-driven callers fit many sessions in a single
    // response.
    // cloudPc: "1" = only Windows 365 Cloud PCs, "0" = only physical devices, absent = both.
    geographicSessions: (tenantId: string, days: number, groupBy: string, locationKey: string, cloudPc?: "0" | "1") =>
      `${API_BASE_URL}/api/metrics/geographic/sessions${qs({ tenantId, days: String(days), groupBy, locationKey, cloudPc, full: '1' })}`,
    globalGeographicSessions: (days: number, groupBy: string, locationKey: string, tenantId?: string, cloudPc?: "0" | "1") =>
      `${API_BASE_URL}/api/global/metrics/geographic/sessions${qs({ tenantId, days: String(days), groupBy, locationKey, cloudPc, full: '1' })}`,
    platform: (opts?: { limit?: number; days?: number }) =>
      `${API_BASE_URL}/api/global/metrics/platform${qs({
        limit: opts?.limit?.toString(),
        days: opts?.days?.toString(),
      })}`,
    ruleStats: (startDate?: string, endDate?: string, ruleType?: string) =>
      `${API_BASE_URL}/api/metrics/rule-stats${qs({ startDate, endDate, ruleType })}`,
    ruleHitSessions: (ruleId: string, days?: number, tenantId?: string) =>
      `${API_BASE_URL}/api/metrics/rule-hit-sessions${qs({ ruleId, days: days?.toString(), tenantId })}`,
    globalRuleStats: (startDate?: string, endDate?: string, ruleType?: string, tenantId?: string) =>
      `${API_BASE_URL}/api/global/metrics/rule-stats${qs({ startDate, endDate, ruleType, tenantId })}`,
    // perBand: per severity/priority band, its top entries outside the lists (bandCves/bandSoftware),
    // so the panel's band filters never come up empty while the band has entries.
    // includeSelfUpdating: counts and lists self-updating software too; left out, the backend's
    // default applies and that software stays out of every number and list.
    vulnerability: (days?: number, topN?: number, perBand?: number, includeSelfUpdating?: boolean) =>
      `${API_BASE_URL}/api/metrics/vulnerability${qs({ days: days?.toString(), topN: topN?.toString(), perBand: perBand?.toString(), includeSelfUpdating: includeSelfUpdating ? "true" : undefined })}`,
    globalVulnerability: (days?: number, topN?: number, tenantId?: string, perBand?: number, includeSelfUpdating?: boolean) =>
      `${API_BASE_URL}/api/global/metrics/vulnerability${qs({ days: days?.toString(), topN: topN?.toString(), tenantId, perBand: perBand?.toString(), includeSelfUpdating: includeSelfUpdating ? "true" : undefined })}`,
    // Tenant-scoped installed-software inventory (JWT-scoped; MemberRead).
    softwareInventory: () =>
      `${API_BASE_URL}/api/metrics/software-inventory`,
    sla: (tenantId?: string, months?: number, fresh?: boolean) =>
      `${API_BASE_URL}/api/metrics/sla${qs({ tenantId, months: months?.toString(), fresh: fresh ? "1" : undefined })}`,
    globalSla: (tenantId: string, months?: number, fresh?: boolean) =>
      `${API_BASE_URL}/api/global/metrics/sla${qs({ tenantId, months: months?.toString(), fresh: fresh ? "1" : undefined })}`,
  },

  // ── Apps Dashboard ────────────────────────────────────────────────────────
  // App names may contain '/': the name is a query value, never a path segment (the host decodes
  // %2F before routing).
  apps: {
    list: (tenantId: string, days: number) =>
      `${API_BASE_URL}/api/apps/list${qs({ tenantId, days: String(days) })}`,
    // source = install channel ("realmjoin"); the Intune default is left out of the URL.
    analytics: (tenantId: string, appName: string, days: number, opts?: { source?: string }) =>
      `${API_BASE_URL}/api/apps/analytics${qs({ appName, tenantId, days: String(days), source: appInstallSourceParam(opts?.source) })}`,
    // model/version live in an options object: as trailing positional strings they sat
    // adjacent to other optional strings, so a forgotten argument silently shifted the
    // next one into its place (compiles fine, queries the wrong thing).
    sessions: (
      tenantId: string,
      appName: string,
      days: number,
      status: "all" | "failed" | "succeeded" = "all",
      offset = 0,
      limit = 50,
      opts?: { model?: string; version?: string; source?: string }
    ) =>
      `${API_BASE_URL}/api/apps/sessions${qs({
        appName,
        tenantId,
        days: String(days),
        status,
        offset: String(offset),
        limit: String(limit),
        model: opts?.model,
        version: opts?.version,
        source: appInstallSourceParam(opts?.source),
      })}`,
    // The diagnosis page's fleet line (GetAppFleetContextResponse): one app in the tenant's other
    // enrollments of the last week. tenantId enables the cross-tenant read (TenantScoping.QueryParam).
    fleetContext: (appName: string, opts?: { source?: string; appId?: string; excludeSessionId?: string; tenantId?: string }) =>
      `${API_BASE_URL}/api/apps/fleet-context${qs({
        appName,
        source: appInstallSourceParam(opts?.source),
        appId: opts?.appId,
        excludeSessionId: opts?.excludeSessionId,
        tenantId: opts?.tenantId,
      })}`,

    // Global Admin variants — tenantId is optional:
    //   - undefined → aggregates across ALL tenants
    //   - provided → returns per-tenant view for any tenant (GA override)
    globalList: (days: number, tenantId?: string) =>
      `${API_BASE_URL}/api/global/apps/list${qs({ days: String(days), tenantId })}`,
    globalAnalytics: (appName: string, days: number, tenantId?: string, opts?: { source?: string }) =>
      `${API_BASE_URL}/api/global/apps/analytics${qs({ appName, days: String(days), tenantId, source: appInstallSourceParam(opts?.source) })}`,
    globalSessions: (
      appName: string,
      days: number,
      status: "all" | "failed" | "succeeded" = "all",
      offset = 0,
      limit = 50,
      tenantId?: string,
      opts?: { model?: string; version?: string; source?: string }
    ) =>
      `${API_BASE_URL}/api/global/apps/sessions${qs({
        appName,
        days: String(days),
        status,
        offset: String(offset),
        limit: String(limit),
        tenantId,
        model: opts?.model,
        version: opts?.version,
        source: appInstallSourceParam(opts?.source),
      })}`,
  },

  // ── Diagnostics ───────────────────────────────────────────────────────────
  diagnostics: {
    downloadUrl: (tenantId: string, blobName: string) =>
      `${API_BASE_URL}/api/diagnostics/download-url${qs({ tenantId, blobName })}`,
    /** GET — built-in collection catalog + platform-wide global paths (MemberRead, JWT-scoped). */
    paths: () => `${API_BASE_URL}/api/diagnostics/paths`,
  },

  // ── Progress ──────────────────────────────────────────────────────────────
  // Serial-knowledge model: there is NO tenant-wide session list at this tier. The lookup
  // resolves at most one session server-side (roleless callers need the exact serial/device
  // name), and the events route re-presents the serial as proof on every read.
  progress: {
    lookup: (tenantId: string, search: string) =>
      `${API_BASE_URL}/api/progress/sessions/lookup${qs({ tenantId, search })}`,
    sessionEvents: (sessionId: string, tenantId: string, serial: string) =>
      `${API_BASE_URL}/api/progress/sessions/${encodeURIComponent(sessionId)}/events${qs({ tenantId, serial })}`,
    /** GET — whether the caller's own organization looks unused (JWT-scoped, no session data). */
    tenantStatus: () => `${API_BASE_URL}/api/progress/tenant-status`,
  },

  // ── Bootstrap ─────────────────────────────────────────────────────────────
  bootstrap: {
    sessions: (tenantId?: string) =>
      `${API_BASE_URL}/api/bootstrap/sessions${qs({ tenantId })}`,
    session: (code: string, tenantId: string) =>
      `${API_BASE_URL}/api/bootstrap/sessions/${encodeURIComponent(code)}${qs({ tenantId })}`,
  },

  // ── Annotations (tenant-scoped overview list) ─────────────────────────────
  annotations: {
    // GET — the tenant's annotation rows, newest-first per partition order; the
    // backend excludes the platform-internal globaladmin lane for tenant callers.
    // NOTE: lives under /api/sessions (client-cert exclusion prefix) as a THREE-segment
    // literal — "sessions/annotations" alone would be eaten by "sessions/{sessionId}"
    // (same router trap as /api/stats/sessions above).
    list: (opts?: {
      tenantId?: string;
      lane?: string;
      verdict?: string;
      /** Free-text search over note + verdict (case-insensitive substring, server-side). */
      q?: string;
      pageSize?: number;
      continuation?: string;
    }) =>
      `${API_BASE_URL}/api/sessions/annotations/list${qs({
        tenantId: opts?.tenantId,
        lane: opts?.lane,
        verdict: opts?.verdict,
        q: opts?.q,
        pageSize: opts?.pageSize?.toString(),
        continuation: opts?.continuation,
      })}`,
    // GET — cross-tenant variant (GlobalReadOrAdmin; delegated reaches it only with a
    // managed tenantId). No tenantId = the GA "All tenants" aggregate.
    globalList: (opts?: {
      tenantId?: string;
      lane?: string;
      verdict?: string;
      q?: string;
      pageSize?: number;
      continuation?: string;
    }) =>
      `${API_BASE_URL}/api/global/session-annotations${qs({
        tenantId: opts?.tenantId,
        lane: opts?.lane,
        verdict: opts?.verdict,
        q: opts?.q,
        pageSize: opts?.pageSize?.toString(),
        continuation: opts?.continuation,
      })}`,
  },

  // ── Reports ───────────────────────────────────────────────────────────────
  reports: {
    list: (opts?: { tenantId?: string; pageSize?: number; continuation?: string }) =>
      `${API_BASE_URL}/api/global/session-reports${qs({
        tenantId: opts?.tenantId,
        pageSize: opts?.pageSize?.toString(),
        continuation: opts?.continuation,
      })}`,
    downloadUrl: (blobName: string) =>
      `${API_BASE_URL}/api/global/session-reports/download-url${qs({ blobName })}`,
    note: (reportId: string) =>
      `${API_BASE_URL}/api/global/session-reports/${encodeURIComponent(reportId)}/note`,
  },

  // ── Community rule submissions ─────────────────────────────────────────────
  ruleSubmissions: {
    // Tenant side: submit references to own custom rules, list own submissions, withdraw a pending one.
    submit: () => `${API_BASE_URL}/api/rules/submissions`,
    mine: () => `${API_BASE_URL}/api/rules/submissions`,
    withdraw: (submissionId: string) =>
      `${API_BASE_URL}/api/rules/submissions/${encodeURIComponent(submissionId)}`,
    // Operator side (Global Admin / Global Reader): cross-tenant list, detail, decision.
    list: (opts?: { tenantId?: string; status?: string; pageSize?: number; continuation?: string }) =>
      `${API_BASE_URL}/api/global/rule-submissions${qs({
        tenantId: opts?.tenantId,
        status: opts?.status,
        pageSize: opts?.pageSize?.toString(),
        continuation: opts?.continuation,
      })}`,
    detail: (submissionId: string) =>
      `${API_BASE_URL}/api/global/rule-submissions/${encodeURIComponent(submissionId)}`,
    review: (submissionId: string) =>
      `${API_BASE_URL}/api/global/rule-submissions/${encodeURIComponent(submissionId)}`,
    remove: (submissionId: string) =>
      `${API_BASE_URL}/api/global/rule-submissions/${encodeURIComponent(submissionId)}`,
  },

  // ── Diag Files Reports (no session context) ───────────────────────────────
  diagFilesReports: {
    submit: () => `${API_BASE_URL}/api/diagnostics/files`,
  },

  // ── Distress Reports ──────────────────────────────────────────────────────
  distressReports: {
    list: () => `${API_BASE_URL}/api/global/distress-reports`,
  },

  // ── Session Cascade Deletion (Global-Admin Session Cleanup page) ──────────
  sessionDeletions: {
    list: (state: "Preparing" | "Queued" | "Running" | "Poisoned", strandedSinceMinutes?: number) =>
      `${API_BASE_URL}/api/global/session-deletions${qs({
        state,
        strandedSinceMinutes: strandedSinceMinutes?.toString(),
      })}`,
    // Cross-tenant GA-only routes live under /api/global/* — /api/admin/* collides with the
    // Azure Functions runtime's mTLS-gated admin paths.
    //
    // Reads the persisted manifest + progress blob for an in-flight / poisoned cascade.
    // This is what the Session Cleanup page uses — NOT the dry-run preview below.
    storedManifest: (
      sessionId: string,
      tenantId: string,
      manifestId: string,
      mode: "summary" | "full" | "download" = "summary",
    ) =>
      `${API_BASE_URL}/api/global/sessions/${encodeURIComponent(sessionId)}/deletion-manifest${qs({
        tenantId,
        manifestId,
        mode,
      })}`,
    // Dry-run builder that enumerates current data — only meaningful BEFORE a cascade starts.
    // The Session Cleanup page should use storedManifest instead.
    preview: (sessionId: string, tenantId: string, mode: "summary" | "full" | "download" = "summary") =>
      `${API_BASE_URL}/api/global/sessions/${encodeURIComponent(sessionId)}/delete/preview${qs({ tenantId, mode })}`,
    restore: (sessionId: string) =>
      `${API_BASE_URL}/api/global/sessions/${encodeURIComponent(sessionId)}/restore`,
    // File-browser endpoint: enumerates every persisted manifest blob for one tenant, grouped
    // by sessionId, sorted by recency. Powers the Restore Browser tab so an operator can pick
    // a (session, manifest) without knowing the manifestId in advance.
    tenantManifests: (tenantId: string, sessionFilter?: string) =>
      `${API_BASE_URL}/api/global/tenants/${encodeURIComponent(tenantId)}/deletion-manifests${qs({ sessionId: sessionFilter })}`,

    // Cheap hierarchy-listing endpoint: returns the set of tenant IDs that currently have at
    // least one persisted snapshot blob. Powers the Restore Browser "only tenants with restore
    // data" checkbox so the dropdown can hide tenants that have nothing to restore.
    tenantsWithManifests: () =>
      `${API_BASE_URL}/api/global/tenants-with-deletion-manifests`,

    // Manual maintenance-run trigger (POST, GA-only): queues a one-off GC + retention-fanout
    // run. 202 = queued, 409 = a run is already active. Progress surfaces as
    // SessionDeletionMaintenance* ops events (MaintenanceStatusBanner reads those).
    triggerMaintenance: () =>
      `${API_BASE_URL}/api/global/session-deletions/maintenance/trigger`,
  },

  // ── Hardware Rejection Insights (tenant-scoped, from distress data) ──────
  distress: {
    hardwareRejected: () => `${API_BASE_URL}/api/audit/hardware-rejected`,
    deviceNotRegistered: () => `${API_BASE_URL}/api/audit/device-not-registered`,
    tpmPssUnsupported: () => `${API_BASE_URL}/api/audit/tpm-pss-unsupported`,
    tlsInspection: () => `${API_BASE_URL}/api/audit/tls-inspection`,
  },

  // ── Ops Events ───────────────────────────────────────────────────────────
  opsEvents: {
    list: (
      category?: string,
      opts?: { dateFrom?: string; dateTo?: string; pageSize?: number; continuation?: string },
    ) =>
      `${API_BASE_URL}/api/global/ops-events${qs({
        category,
        dateFrom: opts?.dateFrom,
        dateTo: opts?.dateTo,
        pageSize: opts?.pageSize?.toString(),
        continuation: opts?.continuation,
      })}`,
    /** One event by its id (`{Category}_{RowKey}`); an empty list when it is gone. */
    get: (id: string) => `${API_BASE_URL}/api/global/ops-events${qs({ id })}`,
  },

  // ── Notifications ─────────────────────────────────────────────────────────
  notifications: {
    list: () => `${API_BASE_URL}/api/global/notifications`,
    dismiss: (id: string) => `${API_BASE_URL}/api/global/notifications/${encodeURIComponent(id)}/dismiss`,
    dismissAll: () => `${API_BASE_URL}/api/global/notifications/dismiss-all`,
    // Tenant-scoped persistent notifications (bell). TenantId resolved server-side from JWT.
    tenantList: () => `${API_BASE_URL}/api/notifications`,
    tenantDismiss: (id: string) => `${API_BASE_URL}/api/notifications/${encodeURIComponent(id)}/dismiss`,
    tenantDismissAll: () => `${API_BASE_URL}/api/notifications/dismiss-all`,
  },

  // ── E-mail updates ────────────────────────────────────────────────────────
  // The caller's own subscription (GET · PUT · DELETE, MemberRead) and the two anonymous routes behind the
  // links in the mails. The unsubscribe token rides in the query because mail clients' one-click POST
  // carries it there too; web telemetry redacts it (lib/webTelemetryExclusions.ts).
  emailUpdates: {
    mine: () => `${API_BASE_URL}/api/notifications/email-updates`,
    confirm: () => `${API_BASE_URL}/api/notifications/email-updates/confirm`,
    unsubscribe: (token: string) => `${API_BASE_URL}/api/notifications/email-updates/unsubscribe${qs({ t: token })}`,
  },

  // ── Audit ─────────────────────────────────────────────────────────────────
  audit: {
    logs: (opts?: { dateFrom?: string; dateTo?: string; pageSize?: number; continuation?: string; excludeDeletions?: boolean }) =>
      `${API_BASE_URL}/api/audit/logs${qs({
        dateFrom: opts?.dateFrom,
        dateTo: opts?.dateTo,
        pageSize: opts?.pageSize?.toString(),
        continuation: opts?.continuation,
        excludeDeletions: opts?.excludeDeletions ? 'true' : undefined,
      })}`,
    globalLogs: (opts?: { dateFrom?: string; dateTo?: string; pageSize?: number; continuation?: string; excludeDeletions?: boolean; tenantId?: string }) =>
      `${API_BASE_URL}/api/global/audit/logs${qs({
        tenantId: opts?.tenantId,
        dateFrom: opts?.dateFrom,
        dateTo: opts?.dateTo,
        pageSize: opts?.pageSize?.toString(),
        continuation: opts?.continuation,
        excludeDeletions: opts?.excludeDeletions ? 'true' : undefined,
      })}`,
  },

  // ── Customs Archive (PR3.B Tenant offboarding archive) ────────────────────
  // Response types defined below (CustomsArchive*).
  customsArchive: {
    listRuns: (opts?: { tenantId?: string }) =>
      `${API_BASE_URL}/api/global/customs-archive${qs({ tenantId: opts?.tenantId })}`,
    listEntries: (tenantId: string, historyRowKey: string) =>
      `${API_BASE_URL}/api/global/customs-archive/${encodeURIComponent(tenantId)}/${encodeURIComponent(historyRowKey)}`,
    getEntry: (tenantId: string, historyRowKey: string, archiveRowKey: string) =>
      `${API_BASE_URL}/api/global/customs-archive/${encodeURIComponent(tenantId)}/${encodeURIComponent(historyRowKey)}/${encodeURIComponent(archiveRowKey)}`,
    deleteEntry: (tenantId: string, historyRowKey: string, archiveRowKey: string) =>
      `${API_BASE_URL}/api/global/customs-archive/${encodeURIComponent(tenantId)}/${encodeURIComponent(historyRowKey)}/${encodeURIComponent(archiveRowKey)}`,
    deleteRun: (tenantId: string, historyRowKey: string) =>
      `${API_BASE_URL}/api/global/customs-archive/${encodeURIComponent(tenantId)}/${encodeURIComponent(historyRowKey)}`,
  },

  // ── Feedback ──────────────────────────────────────────────────────────────
  feedback: {
    status: () => `${API_BASE_URL}/api/feedback/status`,
    submit: () => `${API_BASE_URL}/api/feedback`,
    general: () => `${API_BASE_URL}/api/feedback/general`,
    all: () => `${API_BASE_URL}/api/feedback/all`,
    /** PATCH: the operator's triage of one entry (Done mark, internal note). */
    triage: (feedbackId: string) => `${API_BASE_URL}/api/global/feedback/${encodeURIComponent(feedbackId)}`,
  },

  // ── Preview ───────────────────────────────────────────────────────────────
  preview: {
    whitelist: () => `${API_BASE_URL}/api/preview/whitelist`,
    whitelistTenant: (tenantId: string) =>
      `${API_BASE_URL}/api/preview/whitelist/${encodeURIComponent(tenantId)}`,
    sendWelcomeEmail: (tenantId: string) =>
      `${API_BASE_URL}/api/preview/send-welcome-email/${encodeURIComponent(tenantId)}`,
    notificationEmail: () => `${API_BASE_URL}/api/preview/notification-email`,
    notificationEmailTenant: (tenantId: string) =>
      `${API_BASE_URL}/api/preview/notification-email/${encodeURIComponent(tenantId)}`,
    /** GA/Reader: every stored notification address, keyed by lowercased tenant id. */
    notificationEmails: () => `${API_BASE_URL}/api/preview/notification-emails`,
  },

  // ── Vulnerability ─────────────────────────────────────────────────────────
  vulnerability: {
    sync: () => `${API_BASE_URL}/api/vulnerability/sync`,
    syncMsrc: () => `${API_BASE_URL}/api/vulnerability/sync-msrc`,
    syncNvd: () => `${API_BASE_URL}/api/vulnerability/sync-nvd`,
    syncEpss: () => `${API_BASE_URL}/api/vulnerability/sync-epss`,
    syncDictionary: () => `${API_BASE_URL}/api/vulnerability/sync-dictionary`,
    syncStatus: () => `${API_BASE_URL}/api/vulnerability/sync-status`,
    syncReseed: (type: string) =>
      `${API_BASE_URL}/api/vulnerability/sync${qs({ reseed: type })}`,
    cpeMappings: () => `${API_BASE_URL}/api/vulnerability/cpe-mappings`,
    cpeMapping: () => `${API_BASE_URL}/api/vulnerability/cpe-mapping`,
    cpeAutoResolve: () => `${API_BASE_URL}/api/vulnerability/cpe-mapping/auto-resolve`,
    /** POST — per-product flags (self-updating), Global Admin only. */
    cpeProductFlags: () => `${API_BASE_URL}/api/vulnerability/cpe-product-flags`,
    unmatchedSoftware: (skip?: number, take?: number) =>
      `${API_BASE_URL}/api/vulnerability/unmatched-software${qs({
        skip: skip !== undefined ? String(skip) : undefined,
        take: take !== undefined ? String(take) : undefined,
      })}`,
    ignoredSoftware: () => `${API_BASE_URL}/api/vulnerability/ignored-software`,
    // Global-Admin per-tenant software inventory (cross-tenant; tenantId required).
    softwareInventory: (tenantId: string) =>
      `${API_BASE_URL}/api/vulnerability/software-inventory${qs({ tenantId })}`,
  },

  // ── Delegated Admins (MSP mode — GlobalAdmin-managed cross-tenant read grants) ──
  delegatedAdmins: {
    list: () => `${API_BASE_URL}/api/global/delegated-admins`,
    grant: () => `${API_BASE_URL}/api/global/delegated-admins`,
    revoke: (upn: string, tenantId: string) =>
      `${API_BASE_URL}/api/global/delegated-admins/${encodeURIComponent(upn)}/${encodeURIComponent(tenantId)}`,
    enable: (upn: string, tenantId: string) =>
      `${API_BASE_URL}/api/global/delegated-admins/${encodeURIComponent(upn)}/${encodeURIComponent(tenantId)}/enable`,
    disable: (upn: string, tenantId: string) =>
      `${API_BASE_URL}/api/global/delegated-admins/${encodeURIComponent(upn)}/${encodeURIComponent(tenantId)}/disable`,
  },

  // ── Admin identity bindings (the Entra tenant + object id behind every cross-tenant-role UPN) ──
  identityBindings: {
    list: () => `${API_BASE_URL}/api/global/identity-bindings`,
    put: (upn: string) => `${API_BASE_URL}/api/global/identity-bindings/${encodeURIComponent(upn)}`,
  },

  // ── Delegated (MSP) tenant slots — GA read of a managing tenant's slot usage + hold release ──
  delegatedSlots: {
    get: (tenantId: string) => `${API_BASE_URL}/api/global/delegated-slots/${encodeURIComponent(tenantId)}`,
    /** POST { invitationId } | { all: true } — ends a 24 h release hold early (GlobalAdminOnly). */
    releaseHold: (tenantId: string) => `${API_BASE_URL}/api/global/delegated-slots/${encodeURIComponent(tenantId)}/release-hold`,
  },

  // ── Self-service delegation (always the caller's own tenant — no tenantId in these routes) ──
  delegations: {
    slots: () => `${API_BASE_URL}/api/delegations/slots`,
    managed: () => `${API_BASE_URL}/api/delegations/managed`,
    /** POST { tenantId } — end a self-service delegation to a managed tenant (24 h slot hold). */
    removeManaged: () => `${API_BASE_URL}/api/delegations/managed/remove`,
    /** GET list / POST mint a single-use invitation link. */
    invitations: () => `${API_BASE_URL}/api/delegations/invitations`,
    cancelInvitation: (invitationId: string) => `${API_BASE_URL}/api/delegations/invitations/${encodeURIComponent(invitationId)}`,
    /** GET list / POST { upn } — the managing tenant's own users on its self-service group. */
    assignees: () => `${API_BASE_URL}/api/delegations/assignees`,
    unassign: (upn: string) => `${API_BASE_URL}/api/delegations/assignees/${encodeURIComponent(upn)}`,
    /** GET ?token= — what accepting would do (no mutation). */
    acceptPreview: (token: string) => `${API_BASE_URL}/api/delegations/accept${qs({ token })}`,
    /** POST { token } — the caller's tenant joins the inviting tenant's managed set. */
    accept: () => `${API_BASE_URL}/api/delegations/accept`,
    /** GET — who can read the caller's tenant through a delegation. */
    managers: () => `${API_BASE_URL}/api/delegations/managers`,
    /** POST { homeTenantId } — the customer ends a self-service delegation. */
    revokeManager: () => `${API_BASE_URL}/api/delegations/managers/revoke`,
  },

  // ── Tenant Groups (MSP mode — named bundles of tenants for delegated admins) ──
  tenantGroups: {
    list: () => `${API_BASE_URL}/api/global/tenant-groups`,
    create: () => `${API_BASE_URL}/api/global/tenant-groups`,
    /** PATCH — rename the group: { name }. */
    update: (groupId: string) =>
      `${API_BASE_URL}/api/global/tenant-groups/${encodeURIComponent(groupId)}`,
    remove: (groupId: string) =>
      `${API_BASE_URL}/api/global/tenant-groups/${encodeURIComponent(groupId)}`,
    addTenant: (groupId: string) =>
      `${API_BASE_URL}/api/global/tenant-groups/${encodeURIComponent(groupId)}/tenants`,
    removeTenant: (groupId: string, tenantId: string) =>
      `${API_BASE_URL}/api/global/tenant-groups/${encodeURIComponent(groupId)}/tenants/${encodeURIComponent(tenantId)}`,
    assign: (groupId: string) =>
      `${API_BASE_URL}/api/global/tenant-groups/${encodeURIComponent(groupId)}/assignees`,
    unassign: (groupId: string, upn: string) =>
      `${API_BASE_URL}/api/global/tenant-groups/${encodeURIComponent(groupId)}/assignees/${encodeURIComponent(upn)}`,
  },

  // ── Global Users (platform roles GlobalAdmin / GlobalReader, D-461) ───────
  globalAdmins: {
    list: () => `${API_BASE_URL}/api/auth/global-admins`,
    /** POST { upn, role?, homeTenantId?, objectId? } — role omitted ⇒ GlobalReader; 409 when the UPN already holds one. */
    add: () => `${API_BASE_URL}/api/auth/global-admins`,
    /** PATCH { role } — never the caller's own entry. */
    update: (upn: string) =>
      `${API_BASE_URL}/api/auth/global-admins/${encodeURIComponent(upn)}`,
    remove: (upn: string) =>
      `${API_BASE_URL}/api/auth/global-admins/${encodeURIComponent(upn)}`,
  },

  // ── MCP Users ─────────────────────────────────────────────────────────────
  mcpUsers: {
    list: () => `${API_BASE_URL}/api/global/mcp-users`,
    add: () => `${API_BASE_URL}/api/global/mcp-users`,
    remove: (upn: string) =>
      `${API_BASE_URL}/api/global/mcp-users/${encodeURIComponent(upn)}`,
    enable: (upn: string) =>
      `${API_BASE_URL}/api/global/mcp-users/${encodeURIComponent(upn)}/enable`,
    disable: (upn: string) =>
      `${API_BASE_URL}/api/global/mcp-users/${encodeURIComponent(upn)}/disable`,
    check: () => `${API_BASE_URL}/api/global/mcp-users/check`,
    setUsagePlan: (upn: string) =>
      `${API_BASE_URL}/api/global/mcp-users/${encodeURIComponent(upn)}/usage-plan`,
  },

  // ── MCP Usage ──────────────────────────────────────────────────────────────
  mcpUsage: {
    me: (dateFrom?: string, dateTo?: string) =>
      `${API_BASE_URL}/api/metrics/mcp-usage/me${qs({ dateFrom, dateTo })}`,
    /** Own tenant's organization budget by account (its members and service principals; delegated reads into it are charged to the reader's home tenant). Tenant Admin / Global Reader. */
    organization: (dateFrom?: string, dateTo?: string) =>
      `${API_BASE_URL}/api/metrics/mcp-usage/organization${qs({ dateFrom, dateTo })}`,
    /** One tenant's organization budget by account for a GA / Global Reader; tenantId is required (no aggregate). */
    globalOrganization: (tenantId: string, dateFrom?: string, dateTo?: string) =>
      `${API_BASE_URL}/api/global/metrics/mcp-usage/organization${qs({ tenantId, dateFrom, dateTo })}`,
    /** All-tenant overview of the GA metrics page: tenants, accounts, tools, refusals, per-minute peaks over 1–90 days. */
    overview: (days: number, platformAdmins: "include" | "exclude") =>
      `${API_BASE_URL}/api/global/metrics/mcp-usage/overview${qs({ days: String(days), platformAdmins })}`,
    planTiers: () => `${API_BASE_URL}/api/global/config/plan-tiers`,
  },

  // ── Critical-Table Backup (PR1 list/manifest/trigger + PR2 restore-row) ───
  backups: {
    list: () => `${API_BASE_URL}/api/global/backups`,
    manifest: (backupId: string) =>
      `${API_BASE_URL}/api/global/backups/${encodeURIComponent(backupId)}`,
    trigger: () => `${API_BASE_URL}/api/global/backups/trigger`,
    jobStatus: (jobId: string) =>
      `${API_BASE_URL}/api/global/backups/jobs/${encodeURIComponent(jobId)}`,
    restoreRow: (backupId: string) =>
      `${API_BASE_URL}/api/global/backups/${encodeURIComponent(backupId)}/restore-row`,
  },

  // ── Email Templates (GA) ──────────────────────────────────────────────────
  emailTemplates: {
    get: (kind: "welcome" | "farewell") =>
      `${API_BASE_URL}/api/global/email-templates/${encodeURIComponent(kind)}`,
    save: (kind: "welcome" | "farewell") =>
      `${API_BASE_URL}/api/global/email-templates/${encodeURIComponent(kind)}`,
    reset: (kind: "welcome" | "farewell") =>
      `${API_BASE_URL}/api/global/email-templates/${encodeURIComponent(kind)}`,
    sendTest: (kind: "welcome" | "farewell") =>
      `${API_BASE_URL}/api/global/email-templates/${encodeURIComponent(kind)}/test`,
  },

  // ── Maintenance ───────────────────────────────────────────────────────────
  maintenance: {
    /** GET → MaintenanceTasksResponse: the task catalog with cadence and last run, and the run state (Global Admin + Global Reader). */
    tasks: () => `${API_BASE_URL}/api/maintenance/tasks`,
    /** POST TriggerMaintenanceRequest → 202 TriggerMaintenanceResponse (queued); 409 while a run is active (Global Admin). */
    trigger: () => `${API_BASE_URL}/api/maintenance/trigger`,
    entraTenantCheck: () => `${API_BASE_URL}/api/maintenance/entra-tenant-check`,
  },

  // ── Health ────────────────────────────────────────────────────────────────
  health: {
    detailed: () => `${API_BASE_URL}/api/health/detailed`,
    mcp: () => `${API_BASE_URL}/api/health/mcp`,
    ingest: () => `${API_BASE_URL}/api/health/ingest`,
  },

  // ── Web Push (paired devices, plan push-relay) ────────────────────────────
  // Two route families with one shape: `push/…` is the caller's OWN tenant (JWT scope,
  // TenantAdminOrOperator), `global/push/…` the platform scope (GlobalAdminOnly). The scope
  // picks the prefix; every id is a path segment and goes through encodeURIComponent.
  push: {
    /** POST → 201 CreatePairingResponse; 409 PushChannelRequired without an enabled Push channel. */
    pairings: (scope: PushScope) => `${API_BASE_URL}/api/${pushRoot(scope)}/pairings`,
    /** GET → PairingStatusResponse (Pending · Redeemed · Confirmed · Rejected · Expired). */
    pairing: (scope: PushScope, pairingId: string) =>
      `${API_BASE_URL}/api/${pushRoot(scope)}/pairings/${encodeURIComponent(pairingId)}`,
    /** POST ConfirmPairingRequest (optional label) → ConfirmPairingResponse; 409 when the pairing is not waiting for confirmation. */
    confirmPairing: (scope: PushScope, pairingId: string) =>
      `${API_BASE_URL}/api/${pushRoot(scope)}/pairings/${encodeURIComponent(pairingId)}/confirm`,
    /** POST → 204. */
    rejectPairing: (scope: PushScope, pairingId: string) =>
      `${API_BASE_URL}/api/${pushRoot(scope)}/pairings/${encodeURIComponent(pairingId)}/reject`,
    /** GET → PushDeviceListResponse (own devices; scope admins see every device, isOwn marks the caller's). */
    devices: (scope: PushScope) => `${API_BASE_URL}/api/${pushRoot(scope)}/devices`,
    /**
     * Own device, or any for scope admins. PATCH RenamePushDeviceRequest → 204 (400 for a blank
     * name); DELETE → 204 (the wipe push goes out first).
     */
    device: (scope: PushScope, deviceId: string) =>
      `${API_BASE_URL}/api/${pushRoot(scope)}/devices/${encodeURIComponent(deviceId)}`,
    /** POST → TestWebhookNotificationResponse. */
    testDevice: (scope: PushScope, deviceId: string) =>
      `${API_BASE_URL}/api/${pushRoot(scope)}/devices/${encodeURIComponent(deviceId)}/test`,
  },

  // ── Realtime (SignalR) ────────────────────────────────────────────────────
  realtime: {
    hub: () => `${API_BASE_URL}/api/realtime`,
    joinGroup: () => `${API_BASE_URL}/api/realtime/groups/join`,
    leaveGroup: () => `${API_BASE_URL}/api/realtime/groups/leave`,
  },
};

// ── Backups response types (PR1 + PR2) ────────────────────────────────────

export type BackupTableStatus = "Ok" | "Empty" | "Skipped" | "Failed";

export interface BackupTableEntry {
  tableName: string;
  status: BackupTableStatus;
  rowCount: number;
  byteSize: number;
  sha256Hex: string;
  blobName: string;
  errorMessage?: string | null;
}

export interface BackupManifest {
  schemaVersion: number;
  backupId: string;
  startedAtUtc: string;
  completedAtUtc: string;
  triggeredBy: string;
  outcome: BackupOutcome;
  tables: BackupTableEntry[];
}

// ── PR2: single-row restore — request/response types are generated (RestoreRowRequest, RestoreRowMode) ──
