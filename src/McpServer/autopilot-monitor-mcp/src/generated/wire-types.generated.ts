// GENERATED — do not edit by hand. Second copy for the MCP server.
// Source: src/Web/autopilot-monitor-web/lib/generated/shared-manifests.json.
// Regenerate: npm run generate:manifests in src/Web/autopilot-monitor-web.
//
// Wire types reflected from AutopilotMonitor.Shared (every IApiResponse and IApiRequest
// implementer + [WireContract] type, transitively closed). Key ORDER, presence
// (optional = key absent under WhenWritingNull; for a request body: key may be omitted)
// and names mirror the C# wire exactly.


export interface AcceptDelegationInvitationRequest {
  token: string;
}

/** Response of POST delegations/accept. */
export interface AcceptDelegationInvitationResponse {
  homeTenantId: string;
  homeTenantDomain?: string;
  managedTenantId: string;
}

/** Success body of GET /api/global/raw/access-probe (GlobalAccessProbe): the no-op GlobalAdminOnly route the MCP fires when a non-GA caller attempts a GA-only tool, so the backend's deny path records the probe. A Global Admin gets this body; everyone else gets the middleware's 403. */
export interface AccessProbeResponse {
  success: boolean;
  /** Always "GlobalAdmin" — the only role that reaches the body. */
  role: string;
}

/** One currently active web user as listed by GET global/presence. */
export interface ActiveUserItem {
  tenantId: string;
  upn: string;
  userRole: string;
  lastSeen: string;
  /** Whole seconds since LastSeen, floored at 0. */
  secondsAgo: number;
}

/** Body of POST auth/global-admins. */
export interface AddGlobalAdminRequest {
  upn: string;
  /** The platform role: GlobalAdmin or GlobalReader. Omitted ⇒ GlobalReader (least privilege); anything else is refused. */
  role?: string | null;
  /** The grantee's home Entra tenant id (optional). Omitted, it is the tenant Microsoft Entra names for the UPN's domain; stated, it must be that tenant unless the object id is stated too. */
  homeTenantId?: string | null;
  /** The grantee's Entra object id (optional); without it the object id is pinned on their first sign-in, never taken from the sign-in history. */
  objectId?: string | null;
}

/** Response of POST auth/global-admins (201): the created row. */
export interface AddGlobalAdminResponse {
  admin: GlobalAdminRow;
  /** The Entra tenant the grantee's name is bound to. */
  homeTenantId: string;
}

/** Body of POST global/tenant-groups/{groupId}/tenants. */
export interface AddGroupTenantRequest {
  tenantId: string;
}

/** Response of POST vulnerability/ignored-software: how many entries were added. */
export interface AddIgnoredSoftwareResponse {
  success: boolean;
  added: number;
}

/** Body of POST global/mcp-users. */
export interface AddMcpUserRequest {
  /** The person's UPN. Omit when adding an application (ApplicationId). */
  upn?: string | null;
  /** The Entra application (client) id of a service principal; stored under the app:<client-id> key. HomeTenantId is then required (an application has no domain to take it from). */
  applicationId?: string | null;
  /** The grantee's HOME Entra tenant id (optional). Omitted, it is the tenant Microsoft Entra names for the UPN's domain; stated, it must be that tenant unless the object id is stated too. */
  homeTenantId?: string | null;
  /** The grantee's Entra object id (optional); without it the object id is pinned on their first sign-in, never taken from the sign-in history. */
  objectId?: string | null;
}

/** Response of POST global/mcp-users (201): the created whitelist row. */
export interface AddMcpUserResponse {
  user: McpUserEntry;
  /** The Entra tenant the grantee's name, or the application, is bound to. */
  homeTenantId: string;
}

/** Body of POST tenants/{tenantId}/admins. */
export interface AddTenantAdminRequest {
  /** The person's UPN. Omit when adding an application (ApplicationId). */
  upn?: string | null;
  /** The Entra application (client) id of a service principal in this tenant. Stored under the app:<client-id> member key; the role is fixed to Viewer. */
  applicationId?: string | null;
  role?: string | null;
  canManageBootstrapTokens: boolean;
}

/** Global platform configuration managed by Global Admins Stored in Azure Table Storage with single instance PartitionKey = "GlobalConfig" RowKey = "config" */
export interface AdminConfiguration {
  /** Partition key (always "GlobalConfig") */
  partitionKey: string;
  /** Row key (always "config") */
  rowKey: string;
  /** When the configuration was last updated */
  lastUpdated: string;
  /** Updated by (Global Admin user email) */
  updatedBy: string;
  /** Global default rate limit: Maximum requests per minute per device This applies to all tenants unless they have a custom override Default: 100 */
  globalRateLimitRequestsPerMinute: number;
  /** Per-user rate limit for requests the MCP server or a server-side integration makes on a user's behalf (confidential-client tokens) and for app-only principals. Requests per minute keyed by caller; the per-tenant override and the edition floor apply to this budget. Default: 120. */
  userRateLimitRequestsPerMinute: number;
  /** Per-user rate limit for interactive portal sessions (public-client tokens, appidacr 0). Requests per minute keyed by caller; all of one account's tabs share it. No per-tenant override, no edition floor. Default: 600. */
  portalUserRateLimitRequestsPerMinute: number;
  /** Per-user rate limit for Global Admins. Higher budget but not exempt. Default: 600. */
  globalAdminRateLimitRequestsPerMinute: number;
  /** JSON-serialized plan tier definitions mapping tier name to rate limits and features. Example: {"free":{"apiRateLimit":60},"pro":{"apiRateLimit":300},"enterprise":{"apiRateLimit":1000}} */
  planTierDefinitionsJson?: string | null;
  /** Container SAS URL used by maintenance to publish platform stats JSON files. Expected format: https://{account}.blob.core.windows.net/{container}?sv=...&sig=... */
  platformStatsBlobSasUrl: string;
  /** Idle timeout in minutes for periodic collectors (Performance, AgentSelfMetrics). When no real enrollment event (app install, ESP phase change, etc.) is detected within this window, collectors stop automatically to prevent session bloat. They restart automatically when new enrollment activity is detected. 0 = disabled (collectors run indefinitely). Default: 15 minutes. */
  collectorIdleTimeoutMinutes: number;
  /** DAD liveness threshold in minutes. When the V2 DesktopArrivalDetector polls for this duration without detecting either an excluded-user explorer.exe or a real user desktop, it emits a single desktop_detector_no_candidate observability event. State-change-only — NOT a periodic heartbeat; max 1 event per detector lifetime. Used to distinguish "user never logged in" from "detector wiring dead post-reboot" in sessions where desktop_arrived is missing. 0 = disabled (event never fires). Default: 10 minutes. */
  desktopDetectorNoCandidateTimeoutMinutes: number;
  /** Maintenance alarm threshold: sessions with more events than this value trigger an ExcessiveSessionEvents ops alert (dispatched through the alert rules). 0 = disabled. Default: 2000 (largest real sessions observed are ~500). */
  excessiveEventCountThreshold: number;
  /** Auto-action mode for runaway sessions whose EventCount exceeds ExcessiveEventAutoActionThreshold. One of "Off", "Block", or "Kill". Off (default) keeps the warn-only behaviour; Block stops the device's uploads for ExcessiveEventAutoActionDurationHours; Kill issues a remote self-destruct signal. Action runs in the 2h maintenance batch, is idempotent per session via its block record (SessionSummary.BlockCause), and never downgrades an existing Kill to Block. */
  excessiveEventAutoActionMode: string;
  /** Event-count threshold for auto-block/kill. Must be greater than ExcessiveEventCountThreshold so operators see the warn first. 0 disables regardless of ExcessiveEventAutoActionMode. Default: 2500. */
  excessiveEventAutoActionThreshold: number;
  /** Duration in hours for the device block created by the auto-action path. Default: 24. */
  excessiveEventAutoActionDurationHours: number;
  /** Retention period in days for operational events in the OpsEvents table. Events older than this are deleted by the periodic maintenance job. 0 = no cleanup (not recommended). Default: 90 days. */
  opsEventRetentionDays: number;
  /** Cooldown in hours between repeat SLA breach notifications for the same tenant + breach type. Persisted via SlaTenantStatus so it survives Function host recycles. Default: 24 hours (one notification per day). Range: 1-168. */
  slaNotificationCooldownHours: number;
  /** Global kill-switch for the in-app feedback prompt. When false, no user sees the feedback bubble regardless of other settings. Default: true. */
  feedbackEnabled: boolean;
  /** Minimum tenant age in days before users are prompted for feedback. Prevents asking brand-new tenants who haven't had meaningful experience yet. Default: 14 days. */
  feedbackMinTenantAgeDays: number;
  /** Pause in days before the rating prompt asks a second time, counted from the first dismissal. A person is asked at most twice and never again after a rating. 0 = ask only once. Default: 60 days. */
  feedbackCooldownDays: number;
  /** JSON-serialized list of global diagnostics log paths/wildcards to include in the diagnostics ZIP package for all tenants. Each entry: { "path": "...", "description": "...", "isBuiltIn": true } */
  diagnosticsGlobalLogPathsJson: string;
  /** Maximum allowed diagnostics download size in MB. Blobs exceeding this are rejected before streaming (413). 0 = no limit. Default: 500 MB. */
  maxDiagnosticsDownloadSizeMB: number;
  /** Timeout in seconds for the entire diagnostics download+stream operation. 0 = no timeout. Default: 120 seconds. */
  diagnosticsDownloadTimeoutSeconds: number;
  /** Controls who can access the remote MCP server (evaluated by McpUserService.IsAllowedAsync). "Disabled" = MCP off for everyone, platform roles included. "WhitelistOnly" = platform roles, delegated (MSP) admins and enabled McpUsers rows (default). "AllMembers" = the same grants plus every account holding an effective member role (Admin / Operator / Viewer) in the tenant its token was issued for — never "any authenticated token": an employee without a role, or a tenant that never onboarded, is denied. An explicitly disabled McpUsers row denies under every policy. */
  mcpAccessPolicy: string;
  /** Client-app binding of delegated tokens. A user token obtained by an application other than the platform's own registrations (a self-hosted AI client, an in-house tool) is always measured. When true it is also enforced: the token is accepted only while that application is an enabled member of the caller's tenant, and the caller then has at most Viewer rights, no platform role and at most DelegatedReader on managed tenants. Default false: measure only. */
  enforceClientAppBinding: boolean;
  /** MCP client registrations of a tenant. When true, Tenant Admins can register an exact OAuth callback (the one Microsoft uses for Microsoft 365 Copilot, or the one of a client their organization runs itself) and connect that client with client id amc_<id>; the MCP server binds that flow to the registering tenant. When false the portal section is hidden and every existing registration stops resolving (kill switch). Default false. */
  mcpClientRegistrationEnabled: boolean;
  /** NVD API key for higher rate limits (50 req/30s vs 5 req/30s without key). Free registration at https://nvd.nist.gov/developers/request-an-api-key null = operate without API key (slower, still functional). */
  nvdApiKey: string;
  /** JSON-serialized list of OpsAlertRule objects defining which event types trigger notifications. Provider-agnostic — rules apply to all enabled providers. */
  opsAlertRulesJson: string;
  /** JSON array of platform notification channels (NotificationChannel), the destinations an OpsAlertRule can target by id. Each channel carries its own provider, destination and name, so an operator can keep e.g. an "IT Engineer" push channel and a "Sales" webhook apart and bind each event type to only the channels that should see it. */
  opsNotificationChannelsJson: string;
  /** Version string of the latest published V2 agent (e.g. "2.0.647"). */
  latestAgentV2Version: string;
  /** SHA-256 (lowercase hex) of the latest published V2 agent ZIP. */
  latestAgentV2Sha256: string;
  /** SHA-256 (lowercase hex) of the latest published V2 agent EXE. */
  latestAgentV2ExeSha256: string;
  /** Version string of the latest published V2 bootstrap script. */
  latestBootstrapV2ScriptVersion: string;
  /** When true, the agent's self-updater is allowed to install a version strictly lower than the one it is currently running. Default: false (forward-only updates; prevents dev builds from being silently downgraded via the runtime_hash_mismatch force path). Set to true only for controlled rollback scenarios — flip back to false immediately afterwards. Single global flag; applies to whichever line the calling agent runs on. */
  allowAgentDowngrade: boolean;
  /** Global migration target served to ALL agents as AgentConfigResponse.MigrateToApiBaseUrl (e.g. "https://autopilotmonitor-api-us.azurewebsites.net"). Empty = no global migration. Set this on the backend being ABANDONED; clear it once the migration window closes. Per-tenant overrides in AgentMigrateTenantOverridesJson win over this. */
  agentMigrateApiBaseUrl: string;
  /** JSON object mapping tenantId → migration target URL for per-tenant moves (e.g. one tenant relocating EU→US). An entry with an EMPTY string value pins that tenant to the current backend even while AgentMigrateApiBaseUrl is set (staged rollout). Example: {"11111111-...": "https://autopilotmonitor-api-us.azurewebsites.net", "22222222-...": ""} */
  agentMigrateTenantOverridesJson: string;
  /** JSON-serialized list of Windows ModernDeployment EventIDs that are considered harmless. Matching events (Level 2 Error or Level 3 Warning) are downgraded to Debug severity by the agent — they stay visible for troubleshooting but do not surface as Error/Warning in the session timeline and are ignored by the stall-probe anomaly scan. Level 1 Critical is never downgraded. Example: "[100, 1005, 1010]" */
  modernDeploymentHarmlessEventIdsJson: string;
  /** JSON-serialized list of ImeLogPattern IDs whose match is re-emitted by the V2 agent as a WhiteGloveSealingPatternDetected DecisionSignal (in addition to the normal ime_pattern_match event). Example: "[\"wg-seal-1\",\"wg-seal-2\"]". Default null/empty = feature off (M3-compatible, no regression risk). Only IDs in this list count as sealing signals; other IME pattern matches follow the regular event path. Global-only — no per-tenant override (plan §M5 M4.4.5.e decision). */
  whiteGloveSealingPatternIdsJson: string;
  /** Whether vulnerability correlation is globally enabled. When false, agents still collect inventory but backend skips correlation. Default: true */
  vulnerabilityCorrelationEnabled: boolean;
  /** When true, new tenant signups are activated automatically ~1 minute after first sign-in (tenant-auto-approve queue worker). When false, every signup waits for a manual Global Admin approval in Tenant Management. Default false — the operator opts into auto-activation and can flip it off at any time (e.g. on abuse) to return to manual vetting; messages already in the queue are then dropped, not parked. Round-tripped via the 4-file web chain (memory feedback_admin_config_ui_roundtrip). */
  autoApproveNewTenants: boolean;
  /** When true, the first fleet-wide sighting of a new IME version enqueues an archive job (ime-msi-archive queue) that downloads the installer from the CSP-reported URL into the ime-archive blob container. Roughly one download per Microsoft IME release (~monthly). Default true — flip off to pause archiving (queued messages then wait, they are not dropped). Round-tripped via the 4-file web chain (memory feedback_admin_config_ui_roundtrip). */
  imeMsiArchivingEnabled: boolean;
  /** Size cap for the IME installer download in MB (Content-Length preflight AND streamed-byte guard). The MSI is ~12 MB today; the generous cap exists only so a tampered/wrong URL cannot stream gigabytes into the archive while still never missing a legitimately grown installer. 0 = no limit. Default: 250 MB. */
  maxImeMsiDownloadSizeMB: number;
  /** When true, the dual app-registration self-service homing flip is active: the Graph consent flow funnels legacy-homed tenants to the primary (new) app registration and auto-flips TenantConfiguration.HomedAppClientId once admin consent for the primary app is verified; tenant admins may also flip manually via POST config/{tenantId}/app-homing. When false (kill switch) all of the above stops immediately — consent URLs mint for the homed app again and only Global Admins can flip. Default false — the operator enables it after the dual-app config swap. Round-tripped via the 4-file web chain (memory feedback_admin_config_ui_roundtrip). */
  selfServiceAppHomingEnabled: boolean;
  /** When true, every member of a tenant sees the peer benchmark: the "How you compare" section on Fleet Health, GET metrics/peer-benchmark and its MCP tool. Global Admins see it either way, and the daily computation runs either way; an excluded tenant (PeerBenchmarkExcluded) sees it in no case. Default false. */
  peerBenchmarkVisibleToTenants: boolean;
  /** Global emergency kill-switch for the cascade-deletion subsystem (Plan §1 P8 / §9). When true: cascade producers return 503 Service Unavailable;the cascade worker returns its message to the queue on entry without processing. Round-tripped via the 4-file web chain (memory feedback_admin_config_ui_roundtrip) so admin saves preserve it. Default false. */
  sessionDeletionKillSwitch: boolean;
  /** Last successful CISA KEV catalog sync timestamp (UTC ISO 8601). Updated by VulnerabilityDataSyncFunction (daily timer) and TriggerVulnerabilityDataSyncFunction (manual /api/vulnerability/sync). Pre-existing field — semantically means "last KEV sync" since KEV is the only live data refresh that ran via the manual endpoint historically. */
  vulnerabilityDataLastSyncUtc: string;
  /** Last successful MSRC CVRF index refresh timestamp (UTC ISO 8601). Updated by VulnerabilityDataSyncFunction (daily timer) and TriggerMsrcSyncFunction (manual /api/vulnerability/sync-msrc). Empty/null means MSRC has never refreshed successfully since this field was introduced. */
  msrcLastSyncUtc: string;
  /** Last COMPLETED refresh of the stale NVD CVE cache rows (UTC ISO 8601) — a run that walked every stale row without being cut short by an NVD throttle cooldown. Updated by VulnerabilityDataSyncFunction (daily timer) and the manual /api/vulnerability/sync-nvd. */
  nvdCacheLastRefreshUtc: string;
  /** Last successful FIRST EPSS re-score of the cached CVEs (UTC ISO 8601). Updated by VulnerabilityDataSyncFunction (daily timer) and the manual /api/vulnerability/sync-epss. */
  epssLastSyncUtc: string;
  /** Last run of the weekly orphan-session reconciliation (UTC ISO 8601): the read-only EventTypeIndex-against-Sessions pass of the orphan sweep. Written by the sweep itself, never patched from the portal. */
  orphanDeepCheckLastRunUtc: string;
}

/** The immutable Entra identity behind a cross-tenant-role UPN: the HOME tenant the UPN was granted for and, once known, the user's object id. A role row (GlobalAdmins / DelegatedAdmins / TenantGroupAssignments) confers nothing unless the caller's validated JWT matches this binding. */
export interface AdminIdentityBinding {
  upn: string;
  /** The admin's home Entra tenant id (lowercase GUID) — must equal the JWT tid. */
  tenantId: string;
  /** The admin's Entra object id (lowercase GUID) — must equal the JWT oid. Empty ⇒ pinned on first sign-in. */
  objectId: string;
  boundBy: string;
  boundAt: string;
  /** When the object id was pinned (grant time, or the first matching sign-in). Null while unpinned. */
  objectIdPinnedAt?: string;
  /** When the binding was last written (storage timestamp): a grant, a rebind, a pin or a move. An unpinned binding is pinned only by a token issued after this. */
  writtenAt?: string;
  readonly isObjectIdPinned: boolean;
}

/** Response from the agent configuration endpoint Contains collector toggles and active gather rules for the tenant */
export interface AgentConfigResponse {
  /** Semantic config version from backend. Used for debugging and future schema evolution. */
  configVersion: number;
  /** Event upload debounce interval in seconds. Sourced from the shared constant so the served value, the offline fallback and this deserialization default can never diverge. */
  uploadIntervalSeconds: number;
  /** Whether to self-destruct after enrollment completion (remove Scheduled Task and all files). */
  selfDestructOnComplete: boolean;
  /** Preserve logs during self-destruct. */
  keepLogFile: boolean;
  /** Whether to enable geo-location detection. */
  enableGeoLocation: boolean;
  /** Whether to write a log of every IME log line matched by a pattern. When true, the default path is used: Constants.ImeMatchLogPath. */
  enableImeMatchLog: boolean;
  /** Whether to write a local gather-rule evaluation trace file. When true, the default path is used: Constants.GatherRuleDebugLogPath. */
  enableGatherRuleDebugLog: boolean;
  /** Continue-Anyway observation mode (operator-set tenant opt-in): a Device-phase ESP terminal failure on a Continue-Anyway-enabled profile is observed for up to 60 minutes instead of failing immediately — the real-user desktop then completes the session with an esp-soft-failure marker. Default false = immediate hard fail. */
  enableEspContinueAnywayObservation: boolean;
  collectors: CollectorConfiguration;
  /** User-defined ad-hoc gather rules (minimal set, not for IME log parsing) */
  gatherRules: GatherRule[];
  /** IME log regex patterns for smart enrollment tracking. Delivered from backend so patterns can be updated without agent rebuild. */
  imeLogPatterns: ImeLogPattern[];
  /** Pattern-IDs (aus ImeLogPatterns), deren Match vom V2-Agent als WhiteGloveSealingPatternDetected-DecisionSignal re-emittiert wird (zusätzlich zum normalen ime_pattern_match-Event). Plan §4.x M4.4.4 / M4.4.5.e. Default null/leer = Feature off (M3-kompatibel, kein Regressions-Risiko). Nur Pattern-IDs in dieser Liste werden als Sealing-Signal gewertet — alle anderen IME-Pattern-Matches laufen den normalen Event-Pfad. */
  whiteGloveSealingPatternIds: string[];
  /** Maximum consecutive authentication failures (401/403) before the agent shuts down. Prevents endless retry traffic when the device is not authorized. 0 = disabled (retry forever). Default: 5. */
  maxAuthFailures: number;
  /** Maximum time in minutes the agent keeps retrying after the first auth failure. 0 = disabled (no time limit, only MaxAuthFailures applies). Default: 0. */
  authFailureTimeoutMinutes: number;
  /** How many further boots the agent may try after a session registration was answered by a 401/403 this backend did not author (no echoed X-Correlation-ID: a proxy or the platform answered) before it cleans up like the 48-hour emergency break. 0 = clean up at the first intercepted registration. null = an older backend that does not send the field; the agent keeps its default. The agent clamps the value to 0..5 and keeps it in its config cache, because an intercepted start gets no live config. */
  interceptedRegistrationRetryBoots?: number;
  /** Log verbosity level for the agent; each level adds to the one before it. "Info" = the enrollment flow, "Debug" = decision details and extra attributes, "Verbose" = every detail (payloads, raw values), "Trace" = internal mechanics (watcher, poll and queue steps). Default: "Info" */
  logLevel: string;
  /** Whether to reboot the device after enrollment completes (and cleanup/self-destruct). Default: false */
  rebootOnComplete: boolean;
  /** Delay in seconds before the reboot is initiated (shutdown.exe /r /t X). Gives the user a short window to see what is happening. Default: 10 seconds */
  rebootDelaySeconds: number;
  /** Whether to show a visual enrollment summary dialog to the end user after enrollment completes (success or failure). Default: false (opt-in) */
  showEnrollmentSummary: boolean;
  /** Auto-close timeout in seconds for the enrollment summary dialog. 0 = no auto-close. Default: 60 */
  enrollmentSummaryTimeoutSeconds: number;
  /** Optional URL to a branding image displayed as a banner at the top of the enrollment summary dialog. Expected size: 540 x 80 px. Larger images will be center-cropped. null = no banner. */
  enrollmentSummaryBrandingImageUrl: string;
  /** Maximum time in seconds the agent retries launching the enrollment summary dialog when the user's desktop is locked by a credential UI (e.g. Windows Hello). 0 = no retry (single attempt). Default: 120 (2 minutes). */
  enrollmentSummaryLaunchRetrySeconds: number;
  /** Maximum number of events per upload batch. Default: 100 */
  maxBatchSize: number;
  /** Whether diagnostics upload is configured for this tenant. When true, the agent should request a short-lived upload URL via the API just before uploading. The SAS URL itself is never included in this config response — it is fetched on-demand. */
  diagnosticsUploadEnabled: boolean;
  /** When to upload diagnostics packages: "Off", "Always", "OnFailure". Default: "Off" */
  diagnosticsUploadMode: string;
  /** Merged list of log paths/wildcards to include in the diagnostics ZIP package. Global entries (IsBuiltIn=true) come first, followed by tenant-specific additions. The agent validates each path against DiagnosticsPathGuards before collection. */
  diagnosticsLogPaths: DiagnosticsLogPath[];
  /** Configuration for agent-side security and configuration analyzers. Controls which analyzers run and their per-analyzer parameters. */
  analyzers: AnalyzerConfiguration;
  /** Whether the agent should send Trace-severity events to the backend. Trace events capture key agent decisions (e.g. "AccountSetup suppressed — no real user profile") for backend troubleshooting without relying on the agent log file. Default: true (on in preview). */
  sendTraceEvents: boolean;
  /** When true, agent guardrails are relaxed: all registry, WMI, and command targets are allowed. File/diagnostics paths allow everything except C:\Users. Default: false. */
  unrestrictedMode: boolean;
  /** SHA-256 hash (lowercase hex) of the latest published agent ZIP, provided by the backend. Used for integrity verification during self-update as a second trust channel (separate from the hash in version.json on blob storage). null = backend does not have a hash (backward compat with older backend deployments). */
  latestAgentSha256: string;
  /** SHA-256 hash (lowercase hex) of the latest published agent EXE, provided by the backend. Used for post-config binary integrity verification: the agent compares this against the hash of its own running executable. null = backend does not have an EXE hash (backward compat with older backend deployments). */
  latestAgentExeSha256: string;
  /** When true, the self-updater will install a lower version if the backend advertises one. Default: false (forward-only). Gated per tenant via the admin configuration. Only honoured by the runtime force-update path (hash mismatch) — startup version comparison never downgrades regardless of this flag. */
  allowAgentDowngrade: boolean;
  /** NTP server address for time check during enrollment. Default: "time.windows.com" */
  ntpServer: string;
  /** Whether to automatically set the device timezone based on IP geolocation. Requires EnableGeoLocation to be true. Uses tzutil /s to apply. Default: false */
  enableTimezoneAutoSet: boolean;
  /** Whether to set the Delivery Optimization group ID (DOGroupId policy value) from a deterministic network fingerprint (default gateway IP + MAC, RealmJoin-compatible byte layout). Existing DOGroupId/DOGroupIdSource policies are never overwritten. Default: false */
  enableDoGroupIdAutoSet: boolean;
  /** Control-channel mirror of the telemetry-response block signal: the calling device (serial) or agent version matched an active admin Block/Kill rule. Delivered on the config channel because config is fetched at every agent start (boot via Scheduled Task) — the telemetry channel alone cannot reach an agent whose upload loop is paused, empty or gone. Kill is only honoured from a LIVE fetch; the on-disk config cache strips these fields on both write and read. */
  deviceBlocked: boolean;
  /** Hard kill by administrator — the agent must terminate and self-destruct (overrides SelfDestructOnComplete=false), same semantics as the telemetry response's DeviceKillSignal. */
  deviceKillSignal: boolean;
  /** When DeviceBlocked is a temporary block: UTC time the block auto-expires. null = indefinite (or kill). */
  unblockAt?: string;
  /** Endpoint migration on the control channel: names another backend base URL for this device. The agent tries that address once and moves there only when the backend answers with a config; otherwise the run stays where it is. Honoured only from a LIVE fetch (the on-disk cache strips the field on write and read), validated against AgentEndpointMigrationRules on both sides, single hop (a target named by the config of the new address is not followed), and a kill signal always wins over it. null = no migration. */
  migrateToApiBaseUrl?: string;
}

/** Response of GET global/metrics/agent-efficiency (GetGlobalAgentEfficiency). */
export interface AgentEfficiencyMetricsResponse {
  windowDays: number;
  sessionLimit: number;
  /** Echo of the requested tenant filter; null = cross-tenant aggregate. */
  tenantId?: string;
  /** Sessions the scan covered — compare against SessionLimit for truncation. */
  sessionsScanned: number;
  sessionsWithSnapshots: number;
  byVersion: AgentVersionEfficiency[];
  overall?: AgentVersionEfficiency;
  computedAt: string;
  computeDurationMs: number;
  fromCache: boolean;
}

export interface AgentVersionEfficiency {
  /** Null on the cross-version "overall" bucket (omitted on the wire). */
  agentVersion?: string;
  sessionsScanned: number;
  sessionsWithSnapshots: number;
  spoolPressureSessions: number;
  avgCpuPercent?: PercentileStats;
  maxCpuPercent?: PercentileStats;
  maxWorkingSetMb?: PercentileStats;
  maxPrivateBytesMb?: PercentileStats;
  maxThreadCount?: PercentileStats;
  maxHandleCount?: PercentileStats;
  maxSpoolDepth?: PercentileStats;
  maxSpoolFileBytes?: PercentileStats;
  apiLatencyMs?: PercentileStats;
  apiRequestCount?: PercentileStats;
  crashRate?: CrashRateMetrics;
  topOffenders?: EfficiencyOffender[];
}

/** Defines how to analyze collected events to detect issues Analyze rules run server-side during event ingestion */
export interface AnalyzeRule {
  /** Unique rule identifier (e.g., "ANALYZE-NET-001") */
  ruleId: string;
  /** Human-readable rule title (e.g., "Proxy Authentication Required") */
  title: string;
  /** Detailed description of what this rule detects */
  description: string;
  /** Severity level: "info", "warning", "high", "critical" */
  severity: string;
  /** Rule category: network, identity, enrollment, apps, esp, device */
  category: string;
  /** Semantic version of this rule (e.g., "1.0.0") */
  version: string;
  /** Author of this rule */
  author: string;
  /** Whether this rule is currently enabled for the tenant */
  enabled: boolean;
  /** Whether this is a built-in rule (shipped with the system) */
  isBuiltIn: boolean;
  /** Whether this is a community-contributed rule Community rules behave like built-in rules (read-only, state stored separately) but are displayed with a distinct "Community" badge in the portal */
  isCommunity: boolean;
  /** Where this global rule row came from — see RuleProvenance. Drives the self-maintaining sunset: "embedded"/null = owned by the deployed binary's catalog (may be sunset when it leaves that catalog); "github" = reseeded from GitHub ahead of the binary (exempt from the embedded catalog sunset/filter). Null on pre-existing rows = embedded. */
  provenance?: string | null;
  /** Rule trigger type: "single" (matches individual events) or "correlation" (combines multiple event types) Both types run at the same time during analysis - this field is organizational/descriptive */
  trigger: string;
  /** When this rule is evaluated. Null/empty = ["enrollment_end"] — the historical terminal-only behavior. Additional interim triggers let a rule fire before the session is terminal: "whiteglove_sealed" (first genuine whiteglove_complete seal) and "on_event:<eventType>" (an ingest batch contained that event type). Interim runs suppress the KO path and record no stats — see AnalyzeRuleTriggers and internal/docs/rules/analyze-rule-triggers.md. */
  evaluateOn?: string[];
  /** Optional device-fact gates evaluated BEFORE conditions. ALL preconditions must pass; if any fails the rule is silently skipped — no result, no UI card. Used to filter out hardware/OS profiles where a rule does not apply (e.g. "skip on virtual machines"). */
  preconditions: RulePrecondition[];
  /** Conditions that must be evaluated against the event stream All required conditions must match for the rule to fire */
  conditions: RuleCondition[];
  /** Base confidence score (0-100) when the rule's required conditions match Additional confidence is added from ConfidenceFactors */
  baseConfidence: number;
  /** Additional factors that increase confidence when matched */
  confidenceFactors: ConfidenceFactor[];
  /** Minimum confidence score (0-100) to create a RuleResult Default: 40 */
  confidenceThreshold: number;
  /** Detailed explanation of the detected issue Supports markdown formatting */
  explanation: string;
  /** Steps to remediate the detected issue */
  remediation: RemediationStep[];
  /** Links to relevant documentation */
  relatedDocs: RelatedDoc[];
  /** How a finding of this rule is shown (role, summary, subject, key facts); templates resolved when rendered. Optional: renderers fall back to the explanation without it. */
  presentation?: RulePresentation | null;
  /** Template variables that must be customized per-tenant before the rule can be used. If non-empty, the rule is a template: enabling it creates a tenant custom copy with the user's values substituted into the conditions. */
  templateVariables: TemplateVariable[];
  /** If this custom rule was created from a template, stores the original template rule's ID. Used to track lineage and prevent duplicate copies. */
  derivedFromTemplateRuleId?: string | null;
  /** Rule-definition default for whether firing this rule should mark the entire session as failed. Shipped in the rule JSON. A tenant can override this via MarkSessionAsFailed in their RuleState — a firing rule is considered a "KO criterion" for the enrollment when the effective value (override ?? default) is true. */
  markSessionAsFailedDefault: boolean;
  /** Tenant-scoped override for MarkSessionAsFailedDefault. Not persisted in the rule JSON — populated at load time from the RuleStates table. Null means the tenant has not expressed a preference (fall back to the default). */
  markSessionAsFailed?: boolean | null;
  /** Rule-definition default for whether newly detected findings of this rule send an outbound notification. Off for all shipped rules — notification targets are tenant-specific channel ids, so notify only becomes actionable through the tenant override + channel selection. */
  notifyDefault: boolean;
  /** Tenant-scoped override for NotifyDefault. Not persisted in the rule JSON — populated at load time from the RuleStates table. Null = no preference (use the default). */
  notify?: boolean | null;
  /** Tenant-scoped notification targets: ids of the tenant's notification channels (TenantConfiguration.NotificationChannelsJson) that receive an alert when this rule fires. Populated at load time from the RuleStates table alongside Notify. Effective notify requires both the flag and at least one resolvable channel id. */
  notifyChannelIds?: string[];
  /** Tags for filtering and categorization */
  tags: string[];
  /** When this rule was created */
  createdAt: string;
  /** When this rule was last updated */
  updatedAt: string;
}

/** Analyze-rule listing envelope shared by GetAnalyzeRules (tenant-scoped) and GetGlobalAnalyzeRules (Global Admin, ?tenantId= scoped). */
export interface AnalyzeRuleListResponse {
  success: boolean;
  rules: AnalyzeRule[];
}

/** Configuration for agent-side analyzers (security and configuration checks). Analyzers differ from collectors: they run checks, produce a confidence-scored finding, and emit a single structured event — rather than streaming raw telemetry data. */
export interface AnalyzerConfiguration {
  /** Whether to run the LocalAdminAnalyzer at startup and shutdown. Detects pre-enrollment local admin account creation (Autopilot bypass technique). Default: true */
  enableLocalAdminAnalyzer: boolean;
  /** The tenant's allowed-list entries, merged with the built-in entries of LocalAdminAllowList: name (glob allowed) in any role, or name|user only while the account is not a member of the local Administrators group. A local account that no entry allows, or that breaks a standard-user entry, is flagged. Default: empty list (built-in entries only) */
  localAdminAllowedAccounts: string[];
  /** Whether to run the SoftwareInventoryAnalyzer at startup and shutdown. Collects installed software registry inventory, normalizes entries, and emits a baseline snapshot (startup) plus delta (shutdown) for vulnerability insight. Default: true */
  enableSoftwareInventoryAnalyzer: boolean;
  /** Whether to run the IntegrityBypassAnalyzer at startup and shutdown. Detects Windows 11 TPM/SecureBoot/CPU/RAM/Disk install-time bypass keys, the MoSetup upgrade bypass flag, the per-user PCHC UpgradeEligibility flag, and suspicious post-OOBE SetupComplete/ErrorHandler scripts. Default: true */
  enableIntegrityBypassAnalyzer: boolean;
  /** Whether to enable the RealmJoin watcher, which tracks RealmJoin deployment state and enrollment packages during provisioning. This is not an IAgentAnalyzer; the flag gates creation of the RealmJoin collector host in the agent runtime. Default: false (opt-in; most tenants do not deploy via RealmJoin). */
  enableRealmJoinWatcher: boolean;
  /** Whether to enable the ConfigMgr watcher, which reports whether the Configuration Manager client is installed (service state, version, site code). This is not an IAgentAnalyzer; the flag gates creation of the ConfigMgr client host in the agent runtime. Default: false (opt-in; most tenants do not co-manage with ConfigMgr). */
  enableConfigMgrWatcher: boolean;
  /** Whether to keep the device awake (system + display) during the User-ESP (AccountSetup) phase so idle standby/sleep cannot stall app installs or account provisioning. This is not an IAgentAnalyzer; the flag gates creation of the UserEspKeepAwake host in the agent runtime. Reboots are unaffected (the hold only resets idle timers). Default: false (opt-in per tenant). */
  keepAwakeDuringUserEsp: boolean;
  /** Whether to detect an interactive console opened during enrollment — the classic Shift+F10 OOBE bypass. Gates BOTH the live ConsoleBypass host (an interactive-session cmd.exe with a bare, non-scripted command line; stopped on real-user desktop arrival) and the startup ConsolePrefetchScanner (CMD.EXE-*.pf ran after boot). Detection is best-effort, not gapless — a press before the agent installs is only coarsely covered by the prefetch artifact. Security-sensitive; not an IAgentAnalyzer toggle in the usual sense (it also gates a collector host). Default: true (opt-out per tenant — a Shift+F10 console during enrollment is a finding worth surfacing by default; tenants that knowingly use Shift+F10 for support can disable it). */
  enableConsoleBypassDetection: boolean;
}

/** The one generic error body: { error, code, correlationId, hint?, retryAfterSeconds?, operation? }. Written by ResponseHelper.ErrorAsync (functions) and ApiErrorWriter (middleware). */
export interface ApiErrorResponse {
  /** Human-readable message. Never carries stack traces or infrastructure detail. */
  error: string;
  /** Machine-readable code — Constants.ApiErrorCodes unless a domain class owns it. */
  code: string;
  /** The request's correlation id (also the X-Correlation-ID response header); the handle for backend log lookup. */
  correlationId: string;
  /** Recovery hint for the caller (MCP clients read it into the tool error text); absent when none applies. */
  hint?: string;
  /** Mirrors the Retry-After header on 429/503; absent otherwise. */
  retryAfterSeconds?: number;
  /** The failing operation (function name) — 500 bodies for MCP clients only; absent otherwise. */
  operation?: string;
}

/** One of the top 5 failure codes of the analytics window. */
export interface AppAnalyticsFailureCode {
  code: string;
  /** First observed exit code; absent when none of the rows carried one. */
  exitCode?: number;
  count: number;
  sampleMessage: string;
}

/** Response of GET apps/analytics?appName= and its global variant. */
export interface AppAnalyticsResponse {
  success: boolean;
  appName: string;
  /** Install channel (AppInstallSources): "ime" or "realmjoin". */
  source: string;
  appType: string;
  windowDays: number;
  collisionExcluded: number;
  /** "day" (windows up to 30 days) or "week". */
  bucket: string;
  summary: AppAnalyticsSummary;
  timeSeries: AppAnalyticsTimeBucket[];
  versionBreakdown: AppVersionBreakdownItem[];
  installerPhaseBreakdown: AppInstallerPhaseCount[];
  topFailureCodes: AppAnalyticsFailureCode[];
  /** Failed installs that IME did not detect after the installer finished: error 0x87D1041C, IME's own verdict after its check, or the ESP's detection failure. */
  detectionFailureCount: number;
  deviceModelBreakdown: AppDeviceModelBreakdownItem[];
  /** Active duration-regression episodes for this app (tracker rows). */
  versionRegressions: AppVersionRegressionAlert[];
}

/** Headline aggregate of one app's analytics window. */
export interface AppAnalyticsSummary {
  totalInstalls: number;
  succeeded: number;
  skipped: number;
  unmeasured: number;
  failed: number;
  /** Still installing when the session's observation ended — outcome unknown, outside the rate. */
  incomplete: number;
  failureRate: number;
  avgDurationSeconds: number;
  p95DurationSeconds: number;
  avgDownloadBytes: number;
  /** "improving" | "worsening" | "stable". */
  trend: string;
  /** Absent when either window half has under 5 finished installs. */
  trendDelta?: number;
  /** Share of installs with AttemptNumber > 1 (0-1, three decimals). */
  flakinessScore: number;
}

/** One day/week bucket of the analytics time series. */
export interface AppAnalyticsTimeBucket {
  bucketStart: string;
  installs: number;
  succeeded: number;
  failed: number;
  failureRate: number;
  avgDurationSeconds: number;
}

/** Per device-model failure aggregate (lift vs the app's baseline rate, descending). */
export interface AppDeviceModelBreakdownItem {
  manufacturer: string;
  model: string;
  installs: number;
  /** Succeeded and not a skip. With Failed the base of FailureRate; the rest of Installs (in progress, incomplete, skipped) is outside it. */
  succeeded: number;
  failed: number;
  failureRate: number;
  liftVsBaseline: number;
}

/** One failure code with its occurrence count. */
export interface AppFailureCodeCount {
  code: string;
  count: number;
}

/** Success response of PATCH config/{tenantId}/fields and POST config/{tenantId}/revert (both flow through the same outcome writer): which fields changed, the masked diff, and the pre-write backup id. */
export interface AppHomingDeniedResponse {
  error: string;
  code: string;
  correlationId: string;
  /** The consent probe outcome; absent for pre-probe refusals (target/tenant/window checks). */
  probe?: AppHomingProbeWire;
}

/** Consent-probe verdict embedded in app-homing responses (success and deny alike). Built by AppHomingFunction.ProbePayload. */
export interface AppHomingProbeWire {
  /** False when the decision needed no probe (e.g. GA force flip). */
  attempted: boolean;
  succeeded: boolean;
  isTransient: boolean;
  /** Legacy add-on Graph roles the primary app lacks (probe refused, not transient), or null — the key is omitted when null. The admin grants exactly these on the primary app. */
  missingRoles?: string[];
}

/** Body of POST config/{tenantId}/app-homing. */
export interface AppHomingRequest {
  target?: string | null;
  force: boolean;
}

/** App install SLA snapshot. */
export interface AppInstallSlaSnapshot {
  totalInstalls: number;
  succeeded: number;
  failed: number;
  successRate: number;
  targetMet: boolean;
  /** Top failing apps by failure count. */
  topFailingApps: TopFailingApp[];
}

/** Failed installs per installer phase (descending). */
export interface AppInstallerPhaseCount {
  phase: string;
  failed: number;
}

/** One app's aggregate across its install rows in the window. */
export interface AppMetricsAppGroup {
  appName: string;
  /** Install channel (AppInstallSources): "ime" or "realmjoin". */
  source: string;
  totalInstalls: number;
  succeeded: number;
  skipped: number;
  unmeasured: number;
  failed: number;
  /** Still installing when the session's observation ended — outcome unknown, outside the rate. */
  incomplete: number;
  /** Failed / (failed + succeeded) as a percentage; skips never count as attempts. */
  failureRate: number;
  /** Average measured FINAL-attempt duration (whole seconds); 0 with no measured installs. */
  avgDurationSeconds: number;
  maxDurationSeconds: number;
  measuredInstalls: number;
  avgDownloadBytes: number;
  doTotalBytesDownloaded: number;
  doBytesFromPeers: number;
  doBytesFromCacheServer: number;
  doBytesFromHttp: number;
  peerOffloadPercent: number;
  /** Top 3 failure codes by count, descending. */
  topFailureCodes: AppFailureCodeCount[];
}

/** Fleet-wide Delivery Optimization rollup across every install row in the window. */
export interface AppMetricsDeliveryOptimization {
  totalBytesDownloaded: number;
  fromPeers: number;
  fromCacheServer: number;
  fromHttp: number;
  /** Share of bytes not pulled from the CDN (peers + Microsoft Connected Cache), 0-100 one decimal. */
  peerOffloadPercent: number;
}

/** Response of GET metrics/app and GET global/metrics/app: per-app install health over the requested window (slowest apps by average FINAL-attempt duration, top failing apps) plus the fleet Delivery Optimization rollup. */
export interface AppMetricsResponse {
  success: boolean;
  totalApps: number;
  totalInstalls: number;
  totalSkipped: number;
  totalUnmeasured: number;
  /** Rows still installing when the session's observation ended — outcome unknown, outside the failure rate. */
  totalIncomplete: number;
  /** Rows excluded from per-app groups because their name-keyed row merged distinct appIds. */
  totalCollisionExcluded: number;
  slowestApps: AppMetricsAppGroup[];
  topFailingApps: AppMetricsAppGroup[];
  deliveryOptimization: AppMetricsDeliveryOptimization;
}

export interface AppScriptMetrics {
  avgAppsPerSession: number;
  totalUniqueApps: number;
  avgPlatformScriptsPerSession: number;
  avgRemediationScriptsPerSession: number;
  totalPlatformScripts: number;
  totalRemediationScripts: number;
}

/** One install row of the app-sessions drilldown (failed first, then in-progress, newest first). */
export interface AppSessionItem {
  sessionId: string;
  tenantId: string;
  deviceName: string;
  manufacturer: string;
  model: string;
  appVersion: string;
  status: string;
  installerPhase: string;
  failureCode: string;
  /** Absent when the install carried no exit code. */
  exitCode?: number;
  attemptNumber: number;
  startedAt: string;
  durationSeconds: number;
  /** 2+ = the IME processed this app in multiple passes (device-ESP evaluation + real install). */
  installPassCount: number;
}

/** Response of GET apps/sessions?appName= and its global variant (offset-paged). */
export interface AppSessionsResponse {
  success: boolean;
  total: number;
  offset: number;
  limit: number;
  items: AppSessionItem[];
}

/** Per-app-version aggregate (installs descending). */
export interface AppVersionBreakdownItem {
  appVersion: string;
  installs: number;
  /** Succeeded and not a skip. With Failed the base of FailureRate; the rest of Installs (in progress, incomplete, skipped) is outside it. */
  succeeded: number;
  failed: number;
  failureRate: number;
  measuredInstalls: number;
  medianDurationSeconds: number;
  p95DurationSeconds: number;
}

/** One ACTIVE app-version duration regression: an app whose newest version's median install duration rose ≥2× (and ≥5 minutes absolute) over the previous version's median, both sides with enough measured installs. Persisted as the appversionregression|{app}|{version} keyspace of the notification tracker table — the row IS the dedup (one bell per episode), and the versionRegressions[] payload on the app-analytics response. Deleted when the episode re-arms (median falls back under 1.5× or the version drains out of the horizon) or by the tracker's 30-day retention sweep. Numbers refresh on every radar pass while the episode stays active; FirstNotifiedAt never moves. */
export interface AppVersionRegressionAlert {
  tenantId: string;
  appName: string;
  /** Install channel (AppInstallSources): "ime" or "realmjoin". */
  source: string;
  /** The regressed (newer) version — episode key together with the app. */
  currentVersion: string;
  /** The comparison version: latest first-seen strictly before the current version's first-seen. */
  previousVersion: string;
  currentMedianSeconds: number;
  previousMedianSeconds: number;
  /** Measured installs backing each median (gate: both ≥10). */
  currentMeasuredCount: number;
  previousMeasuredCount: number;
  /** Current median ÷ previous median (gate: ≥2.0; previous median is never 0 — measured durations are ≥1s). */
  lift: number;
  /** When the episode first fired (bell + ops event moment). Never moves on refresh; drives the 30d retention re-arm. */
  firstNotifiedAt: string;
  /** Last radar pass that re-confirmed/refreshed this episode. */
  lastEvaluatedAt: string;
}

/** One app row of the apps list (failed desc, then failure rate, then name). */
export interface AppsListItem {
  appName: string;
  /** Install channel (AppInstallSources): "ime" or "realmjoin". */
  source: string;
  appType: string;
  totalInstalls: number;
  succeeded: number;
  skipped: number;
  unmeasured: number;
  failed: number;
  failureRate: number;
  avgDurationSeconds: number;
  maxDurationSeconds: number;
  avgDownloadBytes: number;
  /** "improving" | "worsening" | "stable". */
  trend: string;
  /** Failure-rate delta between window halves; absent when either half has under 5 finished installs. */
  trendDelta?: number;
  lastSeenAt: string;
}

/** Response of GET apps/list and GET global/apps/list. Legacy mode (no pageSize) returns the full array with the paging keys absent; opt-in pagination adds count/offset/pageSize and a nextLink while more pages remain. */
export interface AppsListResponse {
  success: boolean;
  totalApps: number;
  totalInstalls: number;
  /** Rows excluded because their name-keyed row merged distinct appIds. */
  collisionExcluded: number;
  windowDays: number;
  /** Rows on this page; absent in legacy full-array mode. */
  count?: number;
  /** Absent in legacy full-array mode. */
  offset?: number;
  /** Absent in legacy full-array mode. */
  pageSize?: number;
  apps: AppsListItem[];
  /** Next-page link; absent in legacy mode and on the last page. */
  nextLink?: string;
}

/** Body of POST global/tenant-groups/{groupId}/assignees. */
export interface AssignGroupRequest {
  upn: string;
  role?: string | null;
  /** The assignee's HOME Entra tenant id (optional). Omitted, it is the tenant Microsoft Entra names for the UPN's domain; stated, it must be that tenant unless the object id is stated too. */
  homeTenantId?: string | null;
  /** The assignee's Entra object id (optional); without it the object id is pinned on their first sign-in, never taken from the sign-in history. */
  objectId?: string | null;
}

/** Response of POST global/tenant-groups/{groupId}/assignees (201). */
export interface AssignGroupResponse {
  message: string;
  /** The Entra tenant the assignee's name is bound to. */
  homeTenantId: string;
}

export interface AuditLogEntry {
  id: string;
  tenantId: string;
  action: string;
  entityType: string;
  entityId: string;
  performedBy: string;
  timestamp: string;
  details: string;
}

/** Shared response of the audit-log listing endpoints (GET audit/logs and GET global/audit/logs), paged and non-paged: the non-paged variant leaves NextLink null so the key is absent, exactly like the old literal. */
export interface AuditLogListResponse {
  success: boolean;
  count: number;
  logs: AuditLogEntry[];
  /** Absolute-path link to the next page, or null on the last page / non-paged variant — the key is omitted when null. */
  nextLink?: string;
}

/** Success body of GET auth/me: the caller's resolved identity, roles and effective entitlement flags. Blocked outcomes (TenantSuspended / PendingActivation) are error shapes and stay anonymous by design. */
export interface AuthMeResponse {
  tenantId: string;
  upn: string;
  displayName: string;
  objectId: string;
  isGlobalAdmin: boolean;
  isGlobalReader: boolean;
  isTenantAdmin: boolean;
  /** True when the caller holds delegated ("MSP") assignments to other tenants. */
  isDelegated: boolean;
  /** The OTHER tenants this caller may manage; empty for non-delegated callers. */
  delegatedTenantIds: string[];
  /** Tenant role (Admin / Operator / Viewer); the key is omitted for a roleless caller. */
  role?: string;
  canManageBootstrapTokens: boolean;
  hasMcpAccess: boolean;
  /** "primary" or "legacy" — which app registration this tenant is homed on. */
  homedApp: string;
  bootstrapTokenEnabled: boolean;
  unrestrictedModeEnabled: boolean;
  /** Whether Tenant Admins can register MCP clients for their tenant (platform switch); drives the settings section. */
  mcpClientRegistrationEnabled: boolean;
  /** When this user last viewed the Platform tab of What's new; null = never and the key is omitted (client treats as first visit). */
  whatsNewSeenPlatformUtc?: string;
  /** Same for the Agent tab; null = never and the key is omitted. */
  whatsNewSeenAgentUtc?: string;
  /** True while the caller's tenant still has to accept the Terms + DPA (its first sign-in skipped the get-started tick); the portal asks before it opens. */
  dpaAcceptancePending: boolean;
  /** The company name the tenant's admins entered under Contact, for callers with a tenant role or Global Admins; omitted otherwise or when none is set. Shown in the navbar. */
  companyName?: string;
  /** Set while a Global Admin views a tenant as one of its members (read-only "view as"): every other field then describes that member of TenantId. Null on an ordinary sign-in, and the key is omitted. */
  viewAs?: AuthMeViewAs;
  /** True when the caller's UPN holds a member entry that belongs to a previous account with this name (a re-created account or a reassigned UPN) and the caller has no tenant role. The portal then tells them to ask a Tenant Admin to add them again, which re-binds the entry to this account. */
  memberEntryBoundToOtherAccount: boolean;
}

/** The read-only "view as" behind an auth/me answer: which tenant, as which role, and who is really viewing. */
export interface AuthMeViewAs {
  /** The viewed tenant (same as the response's tenantId). */
  tenantId: string;
  /** The viewed tenant's company name, else its domain, else its ID. */
  tenantName: string;
  /** The emulated tenant role: Admin, Operator or Viewer. */
  role: string;
  /** The Global Admin's own home tenant — telemetry is attributed there, never to the viewed tenant. */
  homeTenantId: string;
}

export interface AutoResolveCpeMappingItem {
  softwareName: string;
  publisher?: string;
  normalizedVendor?: string;
}

/** Body of POST vulnerability/cpe-mapping/auto-resolve. */
export interface AutoResolveCpeMappingRequest {
  items: AutoResolveCpeMappingItem[];
}

/** Response of POST vulnerability/cpe-mapping/auto-resolve: per-item outcomes plus totals. */
export interface AutoResolveCpeMappingResponse {
  resolved: AutoResolveResultItem[];
  failed: AutoResolveFailedItem[];
  totalProcessed: number;
  totalResolved: number;
  totalFailed: number;
}

/** One software title the bulk auto-resolver could not map, with a reason code. */
export interface AutoResolveFailedItem {
  softwareName: string;
  /** empty_name | already_mapped | ignored | no_exact_product | no_cves | unversioned_cves | store_package | nvd_unavailable | no_dictionary. */
  reason: string;
}

/** One software title the bulk auto-resolver mapped to a CPE. */
export interface AutoResolveResultItem {
  softwareName: string;
  cpeUri: string;
  /** Always 1: a name is mapped automatically only when it is exactly an NVD product name. Kept so the shape stays what clients read. */
  confidence: number;
}

/** Response of GET config/{tenantId}/autopilot-device-validation/access-check. */
export interface AutopilotAccessCheckResponse {
  accessPresent: boolean;
  /** True when the probe was inconclusive (timeout / Graph 5xx) — treat as unknown, not "absent". */
  isTransient: boolean;
  requiredPermission: string;
  homingFlipped: boolean;
  /** True when the homing auto-flip was deferred (consent still propagating / transient) — a retry converges. */
  appHomingPending: boolean;
  /** Legacy add-on Graph roles the primary app lacks, blocking the homing flip until granted on the primary app; null when nothing blocks — the key is omitted when null. */
  appHomingMissingRoles?: string[];
}

/** Body of POST config/{tenantId}/autopilot-device-validation/consent-failure. */
export interface AutopilotConsentFailureRequest {
  error?: string | null;
  errorDescription?: string | null;
}

/** Response of GET config/{tenantId}/autopilot-device-validation/consent-status. */
export interface AutopilotConsentStatusResponse {
  isConsented: boolean;
  /** Human-readable detail from the consent probe, or null — the key is omitted when null. */
  message?: string;
  homingFlipped: boolean;
  /** True when the homing auto-flip was deferred (consent still propagating / transient) — a retry converges. */
  appHomingPending: boolean;
  /** Legacy add-on Graph roles the primary app lacks, blocking the homing flip until granted on the primary app; null when nothing blocks — the key is omitted when null. */
  appHomingMissingRoles?: string[];
}

/** Body of POST config/{tenantId}/autopilot-device-validation/consent-success. */
export interface AutopilotConsentSuccessRequest {
  trigger?: string | null;
}

/** Response of GET config/{tenantId}/autopilot-device-validation/consent-url. */
export interface AutopilotConsentUrlResponse {
  consentUrl: string;
  /** True when the self-service app-homing funnel targeted the primary app registration. */
  willAutoFlipHoming: boolean;
}

/** Response of POST maintenance/backfill-occurred-utc: the backfill run report plus trigger attribution. Key layout is identical to ReclassifyJobRunResponse — the two one-shot job triggers share one wire shape, split into two classes only for the typed slot. */
export interface BackfillJobRunResponse {
  success: boolean;
  result: BackfillResult;
  triggeredBy: string;
  triggeredAt: string;
}

/** Run report of the one-shot OccurredUtc backfill (POST maintenance/backfill-occurred-utc). */
export interface BackfillResult {
  table: string;
  dryRun: boolean;
  rowsExamined: number;
  wouldWrite: number;
  written: number;
  skippedAlreadySet: number;
  skippedUndecodable: number;
  errors: number;
  nextContinuation?: string;
  samples: BackfillSample[];
}

/** One sampled row of a backfill run. PartitionKey/RowKey are PAYLOAD here — they identify the sampled storage row in a Global-Admin-only run report, not ITableEntity metadata. */
export interface BackfillSample {
  partitionKey: string;
  rowKey: string;
  decodedUtc: string;
}

export type BackupJobKind = "Backup" | "RestoreTable";

/** Six-state job machine. Terminal states (Completed / Failed / Skipped / BlockedTerminal) short-circuit the worker's duplicate-detection on reappearance: message is dropped, no re-run. Failed vs BlockedTerminal vs Skipped is intentional so operator-action follow-up can be distinguished (logs / re-trigger / nothing-to-do). */
export type BackupJobState = "Queued" | "Running" | "Completed" | "Failed" | "Skipped" | "BlockedTerminal";

/** Per-job state machine for asynchronous backup + restore work. Persisted as !:BackupJobStatusEntity in BackupJobs (PartitionKey="BackupJobs", RowKey={jobId}). The domain DTO carries strongly-typed enums; the Repository layer maps from/to the string-typed Azure Table columns (Azure Tables has no EDM enum). Unknown strings on read MUST throw — silent fallback is a regression risk after enum refactorings. */
export interface BackupJobStatus {
  jobId: string;
  kind: BackupJobKind;
  state: BackupJobState;
  /** UPN for manual triggers; "Timer" never reaches this DTO — Timer skips the queue. */
  requestedBy: string;
  queuedAtUtc: string;
  startedAtUtc?: string;
  completedAtUtc?: string;
  /** Updated by the renewal-loop and per-phase progress writes; drives the watchdog. */
  lastHeartbeatUtc: string;
  /** For Kind=Backup: the worker-generated id of the manifest this job produced (null until the worker has acquired the lease and stamped it). UI uses this to deep-link from a completed job to its manifest detail page. */
  backupId?: string;
  /** For Kind=RestoreTable: the manifest id the operator is restoring FROM. */
  sourceBackupId?: string;
  /** For Kind=RestoreTable: the table being restored. */
  tableName?: string;
  /** For Kind=RestoreTable: upsert-only | replace-all. */
  strategy?: string;
  /** Free-form JSON for in-flight worker progress (phase, counters). Informational only — recovery does not depend on it. */
  progress?: string;
  error?: string;
  /** For Kind=Backup with State=Completed: Success | Partial. Null for any other (Kind, State) combination. */
  backupOutcome?: BackupOutcome;
}

/** Manifest-level outcome. Job-level state (Failed for fatal errors) is tracked separately on BackupJobStatus; a manifest only exists when the run reached the "all tables attempted, manifest write succeeded" milestone. */
export type BackupOutcome = "Success" | "Partial";

/** Response of POST global/backups/trigger (202 Accepted): the job is queued, not done. The portal polls StatusUrl for the BackupJobStatus. */
export interface BackupTriggerResponse {
  jobId: string;
  statusUrl: string;
}

/** POST push/pair/begin — the receiver validates its code before asking for notification permission. */
export interface BeginPairRequest {
  code: string;
}

/** The VAPID application server key the receiver must subscribe with, and its identity. */
export interface BeginPairResponse {
  kid: string;
  /** Uncompressed P-256 point, base64url — pushManager.subscribe({applicationServerKey}). */
  vapidPublicKey: string;
}

/** Body of POST devices/block (Global Admin). */
export interface BlockDeviceRequest {
  tenantId: string;
  serialNumber: string;
  /** 1..720 hours; defaults to 12 when omitted. */
  durationHours?: number | null;
  reason?: string | null;
  /** Block (default) or Kill, case-insensitive. */
  action?: string | null;
  /** The session the block was raised from, when known — normalised by the endpoint. */
  blockedSessionId?: string | null;
}

/** Response of POST devices/block: block/kill acknowledgement. */
export interface BlockDeviceResponse {
  success: boolean;
  message: string;
  unblockAt: string;
  /** "Block" or "Kill" (normalized casing). */
  action: string;
}

/** Body of POST versions/block (Global Admin). */
export interface BlockVersionRequest {
  versionPattern: string;
  /** Block (default) or Kill, case-insensitive. */
  action?: string | null;
  reason?: string | null;
}

/** Response of POST versions/block: block/kill rule acknowledgement. */
export interface BlockVersionResponse {
  success: boolean;
  message: string;
  versionPattern: string;
  /** "Block" or "Kill" (normalized casing). */
  action: string;
}

export interface BlockedDeviceEntry {
  tenantId: string;
  serialNumber: string;
  blockedAt: string;
  unblockAt?: string;
  blockedByEmail?: string;
  durationHours: number;
  reason?: string;
  action: string;
  /** Comma-separated session IDs that triggered this block (maintenance auto-block). Null = whole-device block (manual or legacy). When set, only these specific sessions are blocked; a new session on the same device will auto-unblock. */
  blockedSessionIds?: string;
}

/** Shared response of the blocked-device listings (GET devices/blocked and GET global/devices/blocked): the active blocks in scope. */
export interface BlockedDeviceListResponse {
  success: boolean;
  blocked: BlockedDeviceEntry[];
}

export interface BlockedVersionEntry {
  versionPattern: string;
  action: string;
  createdByEmail: string;
  createdAt: string;
  reason?: string;
}

/** Response of GET versions/blocked: every active version block rule. */
export interface BlockedVersionListResponse {
  success: boolean;
  rules: BlockedVersionEntry[];
}

/** Install interval of one ESP-blocking app, measured from EVENT timestamps (first started/download event → last terminal event; source-data audit Q1 forbids the agent payload timing, which freezes at the first terminal state across IME retries). */
export interface BlockingAppInterval {
  appId: string;
  appName: string;
  startUtc: string;
  endUtc: string;
  seconds: number;
}

/** Response of POST maintenance/entra-tenant-check: what Microsoft Entra's public sign-in metadata said about every tenant (offboarding tombstones aside). A tenant Entra does not know (AADSTS90002) carries the mark entraTenantNotFoundSince on its configuration; nothing is restricted by it. */
export interface CheckEntraTenantsResponse {
  /** Tenants asked; the rest of the rows count as Unchecked. */
  checked: number;
  /** Tenants Entra answered with metadata; their region was filled or corrected where needed. */
  found: number;
  /** Tenants Entra does not know (AADSTS90002), including NewlyNotFound. */
  notFound: number;
  /** Of NotFound: tenants this check marked for the first time. */
  newlyNotFound: number;
  /** Marked tenants Entra answered again; their mark was cleared. */
  foundAgain: number;
  /** Tenants without an answer (timeout, error status) or whose row could not be written; unchanged. */
  failed: number;
  /** Tenants left unasked because the check ran out of time; a later check asks them. */
  unchecked: number;
  durationMs: number;
  /** Preformatted ISO-8601 timestamp of this response. */
  checkedAt: string;
}

/** Body of GET auth/mcp (200 when allowed, 403 when denied — same shape on both). The four platform/delegated keys are emitted ONLY when the caller actually holds the tier (null ⇒ key omitted): ordinary tenant users must not learn a platform tier exists, and IsGlobalAdmin is only ever emitted as literal true. */
export interface CheckMcpAccessResponse {
  allowed: boolean;
  upn: string;
  accessGrant: string;
  reason: string;
  /** Which deny branch answered (Constants.McpAccessDenials), for the MCP server's log line; omitted when allowed. Reason stays the text the user reads. */
  denialCode?: string;
  /** Back-compat / write-tier hint for the MCP access-guard; true or omitted, never false. */
  isGlobalAdmin?: boolean;
  /** "GlobalAdmin" | "GlobalReader"; omitted without a platform role. */
  globalRole?: string;
  /** Managed tenant ids (lowercase) of a delegated (MSP) caller; omitted otherwise. */
  delegatedTenantIds?: string[];
  /** "DelegatedAdmin" | "DelegatedReader"; omitted without delegated scope. */
  delegatedRole?: string;
  /** "Admin" | "Operator" | "Viewer": the caller's member role in the tenant the token was issued for (client-capped like every tenant endpoint); omitted without a role and for platform roles. The MCP server registers tools whose backend route needs a role (the rule dry-runs) only for callers holding it. */
  tenantRole?: string;
}

/** Configuration for optional agent collectors */
export interface CollectorConfiguration {
  /** Enable CPU, memory, disk, network performance monitoring (always on for UI chart) Generates traffic: ~1 event per interval */
  enablePerformanceCollector: boolean;
  /** Interval in seconds for performance snapshots Default: 30 seconds */
  performanceIntervalSeconds: number;
  /** Idle timeout in minutes for periodic collectors (Performance, AgentSelfMetrics). Collectors stop after this many minutes without real enrollment activity and restart automatically when new activity is detected. 0 = disabled (collectors run indefinitely). Default: 15 minutes. */
  collectorIdleTimeoutMinutes: number;
  /** DAD liveness threshold (minutes). After this many minutes of polling without detecting either an excluded-user explorer.exe or a real user desktop, the V2 DesktopArrivalDetector emits a single desktop_detector_no_candidate event (state-change-only, NOT periodic). Distinguishes "user never logged in" from "detector wiring dead post-reboot" in sessions missing desktop_arrived. 0 = disabled. Default: 10 minutes. */
  desktopDetectorNoCandidateTimeoutMinutes: number;
  /** Enable the agent self-metrics collector (process CPU, memory, network traffic). Default: true */
  enableAgentSelfMetrics: boolean;
  /** Interval in seconds for agent self-metrics snapshots. Default: 60 seconds */
  agentSelfMetricsIntervalSeconds: number;
  /** Seconds to wait for the Windows Hello wizard after ESP exit (range 30..3600). Values up to 300 keep the built-in 300 s Hello window; larger values extend it. Default: 300 seconds */
  helloWaitTimeoutSeconds: number;
  /** Maximum agent lifetime in minutes. Safety net to prevent zombie agents. 0 = disabled (no lifetime limit). Default: 360 (6 hours). */
  agentMaxLifetimeMinutes: number;
  /** Enable OS-level Delivery Optimization status polling via Get-DeliveryOptimizationStatus. Captures DO peer caching telemetry for app downloads, especially when newer IME versions no longer emit [DO TEL] log entries. Default: true */
  enableDeliveryOptimizationCollector: boolean;
  /** Interval in seconds for polling Get-DeliveryOptimizationStatus. Only polls when active downloads are detected (dormant otherwise). Default: 3 seconds */
  deliveryOptimizationIntervalSeconds: number;
  /** Enable the Microsoft 365 Apps (Office Click-to-Run) install detector. Event-driven (no idle polling): woken by a WMI Win32_ProcessStartTrace push on OfficeC2RClient.exe, progress via RegNotifyChangeKeyValue, stop via Process.Exited. Surfaces the real background install lifecycle (+ Office's Delivery-Optimization download telemetry) even when the Intune "integrated" Office app reports done to IME within 1-2 min. High-value package → on by default, kept as a kill-switch. DO sampling reuses DeliveryOptimizationIntervalSeconds. Default: true */
  enableOfficeInstallDetector: boolean;
  /** Settle window (seconds) for the Office install detector. C2R spawns several short-lived OfficeC2RClient.exe workers (with small gaps) during one install; after the last worker exits the detector waits this long before deciding terminal completed/failed, so a brief gap before the next worker does not produce a premature office_install_failed. A new worker within the window keeps the install window open. 0 = decide immediately. Default: 10. */
  officeInstallSettleSeconds: number;
  /** Enable the live AC/battery power-state watcher. Event-driven (no polling): a WMI Win32_PowerManagementEvent (EventCode 10) push triggers a GetSystemPowerStatus re-probe; emits power_state_change on AC↔battery transitions and downward battery threshold crossings (50/30/15 %). Never armed on devices without a battery. Cheap and high-value → on by default, kept as a kill-switch. Default: true */
  enablePowerStateWatcher: boolean;
  /** Master switch for the stall probe mechanism. When enabled, probes run at idle-time thresholds (see StallProbeThresholdsMinutes) to detect stuck enrollments via registry, EventLog and AppWorkload log scans. Default: true */
  stallProbeEnabled: boolean;
  /** Idle-time thresholds in minutes at which probes run. Each probe is fire-once per idle window; the counter resets on any real (non-periodic) event. Default: [2, 15, 30, 60, 180] Probe 1 (2 min): early quick-response, silent unless anomaly found. Probe 2 (15 min): main gate with guaranteed trace heartbeat. Probe 3 (30 min): silent unless found. Probe 4 (60 min): fires session_stalled event → backend sets status to Stalled. Probe 5 (180 min): last-chance scan before 5h backend timeout, silent unless found. */
  stallProbeThresholdsMinutes: number[];
  /** Probe indices (1-based) that emit a stall_probe_check trace event even when no anomaly is found. Default: [2] — only Probe 2 (15 min) sends a heartbeat. Set to [1, 2] for more observability at the cost of extra trace events. */
  stallProbeTraceIndices: number[];
  /** Which sources to scan per probe. Any source can be removed from the list to disable it individually without affecting the others. Default: all four sources enabled. */
  stallProbeSources: string[];
  /** After which probe index (1-based) the fire-once session_stalled event is emitted. Default: 4 → after Probe 4 (60 min idle). */
  sessionStalledAfterProbeIndex: number;
  /** Master switch for the ModernDeployment EventLog watcher. When enabled, the agent subscribes to two Windows event channels and forwards matching events as modern_deployment_log events to the backend. Default: true */
  modernDeploymentWatcherEnabled: boolean;
  /** Maximum Windows event level to capture from ModernDeployment channels. Windows levels: 1=Critical, 2=Error, 3=Warning, 4=Information, 5=Verbose. Default: 3 → captures Critical, Error and Warning. */
  modernDeploymentLogLevelMax: number;
  /** Enable backfill for targeted ModernDeployment events (e.g. Event 509 / WhiteGlove start) that may have been written before the agent started during OOBE. Uses EventLogReader to scan the event log for recent occurrences on startup. Default: true */
  modernDeploymentBackfillEnabled: boolean;
  /** List of Windows ModernDeployment EventIDs that are considered harmless. Matching Level 2 (Error) and Level 3 (Warning) events are downgraded to Debug severity and skipped by the stall-probe anomaly scan. Level 1 (Critical) is never downgraded. Default: [100, 1005, 1010] — known noise EventIDs with no enrollment impact (1010 = Autopilot.dll WIL hardwareinfo.cpp HRESULT 0x80070002 / file-not-found probe). Configurable per Admin in the global settings. */
  modernDeploymentHarmlessEventIds: number[];
  /** Lookback window in minutes for the ModernDeployment backfill scan. Only events within this window are considered. Set generously because the gap between WhiteGlove initiation and MDM enroll (when the agent starts) can be 5–15 minutes depending on TPM attestation and disk encryption setup. Default: 30 minutes. */
  modernDeploymentBackfillLookbackMinutes: number;
  /** Master switch for the Windows Update watcher. When enabled the agent subscribes to Microsoft-Windows-WindowsUpdateClient/Operational and forwards update install/failure events (windows_update_succeeded / _failed / _started) so quality and cumulative updates that run DURING enrollment become visible with evidence. Default: true. */
  windowsUpdateWatcherEnabled: boolean;
  /** WindowsUpdateClient EventIDs the install watcher captures: 19=install success, 20=install failure (carries HRESULT), 43=install started, 44=download started. The provider manifest writes these to the System log, so the agent routes every ID to the channel the manifest assigns it (System: 16–24, 27, 28, 32, 33, 43, 44, 212–218; Operational: all others). Default: [19, 20, 43, 44]. */
  windowsUpdateTargetedEventIds: number[];
  /** WindowsUpdateClient/Operational EventIDs the scan/download watcher captures: 25=scan failed, 26=scan found N updates, 31=download failed, 41=update downloaded. Separate from WindowsUpdateTargetedEventIds on purpose: agents that predate the update classification ignore this field, so they never receive the high-volume Store/Defender download events unthrottled. Default: [25, 26, 31, 41]. */
  windowsUpdateOperationalEventIds: number[];
  /** Master switch for the servicing watcher on the Setup log (Microsoft-Windows-Servicing EventIDs 1/2/3/4/6): the CBS package steps of an OS update — staged, installed, reboot required, failed. Default: true. */
  servicingWatcherEnabled: boolean;
  /** Mode of the OOBE update phase: "Off", "Shadow" or "Active". Off: Windows/.NET update activity is only shown on the timeline. Shadow: the update watchers also feed it into the decision engine, which records the phase and reports at the post-ESP-exit completion window what the phase would decide; today's rule still decides. Active: the phase holds that window while Windows installs an update in OOBE and waits a bounded time for the sign-in after the update restart instead of failing the session. Any other value counts as Shadow. Default: "Active". */
  oobeUpdatePhaseMode: string;
  /** Lookback window in minutes for the Windows Update backfill scan on startup. OOBE quality updates run at the early "Getting updates" screen — often BEFORE the agent starts — but the WindowsUpdateClient/Operational .evtx persists across the mid-OOBE reboot, so a generous backfill catches them. Set higher than the ModernDeployment backfill because the update scan/download can begin well before MDM enrollment. 0 = backfill disabled. Default: 60 minutes. */
  windowsUpdateBackfillLookbackMinutes: number;
  /** Self-evidencing blind-spot census (session 7443317c: an OOBE quality update installed — OS build changed across the reboot — yet the WindowsUpdateClient channel carried NONE of the targeted EventIDs). When enabled and the OS build changed across an agent restart while zero targeted WU events were captured, the tracker emits a one-shot windows_update_channel_census event with an unfiltered EventID histogram of the WindowsUpdateClient AND UpdateOrchestrator channels over the backfill lookback window — field evidence for which EventIDs/channel to add to WindowsUpdateTargetedEventIds via remote config, without diagnostics upload access. Default: true. */
  windowsUpdateChannelCensusEnabled: boolean;
  /** Master switch for the MDM reboot-policy watcher. When enabled the agent subscribes to Microsoft-Windows-DeviceManagement-Enterprise-Diagnostics-Provider/Admin EventID 2800 and emits one mdm_policy_reboot_required event per device-assigned policy URI that forces a coalesced reboot during ESP DeviceSetup (the "unexpected reboot + second sign-in" pattern). Internal steering lever only — not surfaced in any admin UI; disable by pushing config server-side. Default: true. */
  mdmRebootPolicyWatcherEnabled: boolean;
  /** Lookback window in minutes for the MDM reboot-policy backfill scan on startup. Device policies can apply before the agent starts, and after the coalesced reboot the restarted agent must re-scan past the reboot gap (the cross-restart watermark keeps re-reads from re-emitting). 0 = backfill disabled. Default: 60 minutes. */
  mdmRebootPolicyBackfillLookbackMinutes: number;
  /** Master switch for the system timeline watcher. When enabled the agent subscribes to the System event log for Kernel-General EventID 1 (system clock stepped — ground truth for time jumps incl. old/new time, delta and the setting process) and completed sleep episodes (Power-Troubleshooter EventID 1 for classic sleep/hibernate, Kernel-Power EventID 507 for Modern Standby) and emits system_clock_changed / system_sleep_episode events. Explains timeline gaps and time jumps that are otherwise blind spots. Default: true. */
  enableSystemTimelineWatcher: boolean;
  /** Lookback window in minutes for the system timeline backfill scan on startup. The decisive clock correction (w32time fixing a wrong BIOS clock) and pre-agent standby episodes happen early in OOBE, often before the agent starts; the System .evtx persists across reboots, so a generous backfill recovers them. Bounded well inside the backend's 168 h past-tolerance clamp. 0 = backfill disabled. Default: 1440 minutes (24 h). */
  systemEventBackfillLookbackMinutes: number;
}

/** A factor that increases confidence when matched */
export interface ConfidenceFactor {
  /** Descriptive name for this factor */
  signal: string;
  /** Condition expression (e.g., "count >= 5", "exists", "duration > 300") */
  condition: string;
  /** Confidence weight to add when this factor matches (0-100) Total confidence = BaseConfidence + sum of matched factor weights, capped at 100 */
  weight: number;
}

/** POST push/pairings/{pairingId}/confirm — optional body; a blank label keeps the name the device sent. */
export interface ConfirmPairingRequest {
  label?: string | null;
}

/** POST push/pairings/{pairingId}/confirm — the device is Active from now on. */
export interface ConfirmPairingResponse {
  deviceId: string;
}

/** One CPE mapping row (seed, custom, or community) as browsed by the Admin UI. */
export interface CpeMappingItem {
  normalizedVendor: string;
  normalizedProduct: string;
  cpeVendor: string;
  cpeProduct: string;
  cpeUri: string;
  category: string;
  displayNamePatterns: string[];
  publisherPatterns: string[];
  excludePatterns: string[];
  /** seed | custom | community | auto. "auto" is a mapping taken over from the NVD product dictionary without a human looking at it. */
  source: string;
  /** Preformatted ISO-8601 creation/import timestamp; empty when the row carries neither. */
  createdAt: string;
  /** Table row key of the mapping; what a delete names. */
  rowKey: string;
  /** True when the mapped product counts as self-updating. The flag belongs to the product, so every mapping that points to it carries the same value. */
  selfUpdating: boolean;
  /** The value the seed list ships for the product; differs from SelfUpdating while an operator's own value is in place. */
  selfUpdatingDefault: boolean;
}

export interface CrashExceptionSummary {
  exceptionType: string;
  count: number;
}

export interface CrashRateMetrics {
  totalStarts: number;
  cleanExits: number;
  exceptionCrashes: number;
  hardKills: number;
  rebootKills: number;
  firstRuns: number;
  crashRatePercent: number;
  topExceptions: CrashExceptionSummary[];
}

/** Body of POST rules/analyze/{ruleId}/create-from-template: template variable values by name. */
export interface CreateAnalyzeRuleFromTemplateRequest {
  variables: Record<string, string>;
}

/** Response of POST rules/analyze/{ruleId}/create-from-template: the newly created custom rule instantiated from the template. */
export interface CreateAnalyzeRuleFromTemplateResponse {
  success: boolean;
  rule: AnalyzeRule;
  message: string;
}

/** Request to create a new bootstrap session for OOBE agent deployment */
export interface CreateBootstrapSessionRequest {
  tenantId: string;
  /** How long the bootstrap URL should be valid (1–168 hours, default 8) */
  validityHours: number;
  /** Optional human-readable label (e.g. "Lab A", "Floor 3") */
  label: string;
}

/** Response of POST delegations/invitations: the token is shown ONCE (the link is copy-only). */
export interface CreateDelegationInvitationResponse {
  invitationId: string;
  token: string;
  expiresUtc: string;
}

/** Body of POST tenants/{tenantId}/mcp-client-registrations. */
export interface CreateMcpClientRegistrationRequest {
  /** Display name, 1-64 characters. */
  name: string;
  /** The client's exact OAuth callback URL: https, or http on localhost / 127.0.0.1; no query, fragment or wildcard. */
  redirectUri: string;
}

/** Response of POST tenants/{tenantId}/mcp-client-registrations: the stored registration. */
export interface CreateMcpClientRegistrationResponse {
  registration: McpClientRegistrationItem;
}

/** POST push/pairings · POST global/push/pairings — a fresh pairing code for the caller's own person. */
export interface CreatePairingResponse {
  /** Handle for the PC-side status poll and the confirm/reject calls. */
  pairingId: string;
  /** The 11-character code to type into the receiver app. */
  code: string;
  /** The same code as the pairing link (QR payload): …/push/pair/#p=<code>. */
  url: string;
  expiresUtc: string;
}

/** Body of POST global/tenant-groups. */
export interface CreateTenantGroupRequest {
  name: string;
}

/** Response of POST global/tenant-groups: the created group's id and (trimmed) name. */
export interface CreateTenantGroupResponse {
  groupId: string;
  name: string;
}

/** Response of DELETE global/customs-archive/{tenantId}/{historyRowKey}: bulk-delete acknowledgement. */
export interface CustomsArchiveDeleteRunResponse {
  success: boolean;
  /** Number of archive rows removed. */
  deleted: number;
}

/** Response of GET global/customs-archive/{tenantId}/{historyRowKey}: the run's entries. */
export interface CustomsArchiveEntryListResponse {
  success: boolean;
  count: number;
  entries: CustomsArchiveEntrySummary[];
}

/** Response of GET global/customs-archive/{tenantId}/{historyRowKey}/{archiveRowKey}: one full entry. */
export interface CustomsArchiveEntryResponse {
  success: boolean;
  entry: TenantOffboardingCustomsArchiveEntry;
}

/** One archived entry of a customs-archive run with a truncated EntityJson preview, as listed by GET global/customs-archive/{tenantId}/{historyRowKey}. */
export interface CustomsArchiveEntrySummary {
  partitionKey: string;
  rowKey: string;
  originalTable: string;
  originalRowKey: string;
  archivedAt: string;
  /** First 200 characters of the archived EntityJson. */
  entityJsonPreview: string;
}

/** Response of GET global/customs-archive: every archive run, newest first. */
export interface CustomsArchiveRunListResponse {
  success: boolean;
  count: number;
  runs: CustomsArchiveRunSummary[];
}

/** One customs-archive run (one (tenantId, historyRowKey) partition) with per-source-table row counts, as listed by GET global/customs-archive. */
export interface CustomsArchiveRunSummary {
  partitionKey: string;
  tenantId: string;
  historyRowKey: string;
  /** Earliest ArchivedAt across the run's rows. */
  archivedAt: string;
  gatherRulesCount: number;
  analyzeRulesCount: number;
  imeLogPatternsCount: number;
}

/** Fleet vulnerability exposure summary, aggregated from CveIndex rows. Serialized directly as the response body of GET metrics/vulnerability and GET global/metrics/vulnerability; consumed by the MCP get_metrics(metric="vulnerabilities") tool - key names are part of that contract. */
export interface CveExposureSummary {
  windowDays: number;
  totalAffectedSessions: number;
  /** Distinct affected tenants; null (key omitted) on tenant-scoped reads. */
  totalAffectedTenants?: number;
  distinctCves: number;
  /** Distinct affected products, grouped as in TopSoftware, with at least one CVE in the window. */
  distinctSoftware: number;
  kevCves: number;
  /** Distinct affected sessions that carry at least one CISA KEV (known-exploited) CVE. */
  kevAffectedSessions: number;
  severityBreakdown: SeverityBreakdown;
  priorityBreakdown: PriorityBreakdown;
  /** The topN CVEs by affected sessions, plus the KEV CVEs that rank below them (at most 25 extra), all ordered by affected sessions. The list can therefore be longer than topN. */
  topCves: TopCve[];
  /** The top min(topN, 20) products by affected sessions, plus the products with a KEV CVE that rank below them (at most 10 extra), ordered by affected sessions. */
  topSoftware: TopSoftware[];
  /** For list filters: per CVSS severity band and per priority band, the band's top CVEs by affected sessions that TopCves does not already hold (at most perBand per band). Only on request (perBand above 0, which the portal sends); null (key omitted) otherwise. */
  bandCves?: TopCve[];
  /** The same for products, banded by their most severe CVE and their highest priority, minus the entries of TopSoftware. Only on request; null (key omitted) otherwise. */
  bandSoftware?: TopSoftware[];
  truncated: boolean;
  /** False (the default): software that updates itself is left out of every number and list above. True when the request asked for it (includeSelfUpdating=true), and when the product flags could not be read, because then everything is counted. */
  selfUpdatingIncluded: boolean;
  /** Self-updating products with a CVE in the window, whether or not they are included above. */
  selfUpdatingSoftware: number;
  /** Distinct sessions that carry a CVE in a self-updating product. */
  selfUpdatingAffectedSessions: number;
}

/** One CVE on one session as the CVE index recorded it: the cve key of a sessions-by-cve row. Text the index row lacks (legacy rows) is absent, never an empty string. When several installed programs carry the CVE, the row names the first and keeps the highest priority, EPSS and risk of all of them. */
export interface CveSessionExposure {
  /** Display name of the installed software the CVE matched, as the inventory reported it. */
  softwareName?: string;
  /** CPE "vendor:product" of the match; absent on legacy rows and findings without a CPE. */
  product?: string;
  /** CVSS v3 base score from NVD; 0 with cvssSeverity "UNKNOWN" while NVD has not scored the CVE. */
  cvssScore: number;
  /** NVD base severity (CRITICAL, HIGH, MEDIUM, LOW, NONE) or UNKNOWN while unscored. */
  cvssSeverity?: string;
  /** True when the CVE is on the CISA list of known exploited vulnerabilities. */
  isKev: boolean;
  /** FIRST EPSS probability (0..1) at correlation time; absent when FIRST has no score for the CVE. */
  epssScore?: number;
  /** Remediation priority (act / attend / track); absent on legacy rows. */
  priority?: string;
  /** Risk level of the software finding that names the CVE (the highest when several do). */
  overallRisk?: string;
  /** When the index first recorded the CVE on this session. */
  detectedAt?: string;
}

/** SearchSessionsByCve envelope. Each Sessions item is a session row plus the key cve (a CveSessionExposure: this CVE on that session as the CVE index recorded it): the full SessionSummary with cve appended, or a dictionary projection when the caller passed a fields= subset, which carries cve only when the subset names it. */
export interface CveSessionListResponse {
  success: boolean;
  count: number;
  sessions: Partial<SessionSummary>[];
  /** Absent when there is no further page. */
  nextLink?: string;
  /** True when the server ended this page early because its scan budget was spent before pageSize matches were found. Nothing is lost: every match up to the cursor is on this page and NextLink resumes exactly where the scan stopped. Absent on a page that filled or drained normally. */
  partial?: boolean;
}

/** One delegated-admin assignment: UPN X may access tenant Y at role Role. The "scoped global" tier (subset of tenants) between a single-tenant member and a platform GlobalAdmin. Surfaced as "MSP mode". */
export interface DelegatedAdminEntry {
  upn: string;
  tenantId: string;
  /** Constants.DelegatedRoles: "DelegatedReader" (default) or "DelegatedAdmin". */
  role: string;
  isEnabled: boolean;
  /** Constants.DelegatedStatus: "Active" / "PendingApproval" / "Revoked". Only Active confers scope. */
  status: string;
  /** Constants.DelegatedSource: "OperatorGranted" / "CustomerDelegated". */
  source: string;
  grantedAt: string;
  grantedBy: string;
}

/** Response of POST global/delegated-admins: the granted (created/replaced) assignment. */
export interface DelegatedAdminGrantResponse {
  assignment: DelegatedAdminEntry;
  /** The Entra tenant the grantee's name is bound to. */
  homeTenantId: string;
}

/** Response of GET global/delegated-admins: every delegated assignment. */
export interface DelegatedAdminListResponse {
  assignments: DelegatedAdminEntry[];
}

/** One release hold nested in DelegatedSlotUsageResponse. */
export interface DelegatedSlotHold {
  invitationId: string;
  /** The managed tenant that was removed; absent when unknown. */
  tenantId?: string;
  holdUntilUtc: string;
  releasedBy: string;
}

/** 409 body when a delegated-admin mutation (grant, group assign, add tenant to group, self-service invitation or accept) would push a managing (MSP) tenant over its delegated tenant slot limit. error comes first so generic error rendering keeps working; code lets the GA UI offer the "raise the limit and retry" flow. */
export interface DelegatedSlotLimitReachedResponse {
  error: string;
  code: string;
  correlationId: string;
  /** The managing (home) tenant whose slots are exhausted. */
  homeTenantId: string;
  /** Its display name; absent when the config row carries none. */
  homeTenantDomain?: string;
  /** Slots in use (distinct managed tenants + pending invitations + release holds). */
  used: number;
  /** The effective limit (plan entitlement or the Global Admin override). */
  limit: number;
  /** New slots the rejected mutation needed. */
  required: number;
}

/** Response of GET global/delegated-slots/{tenantId} and GET delegations/slots: a managing tenant's slot usage. */
export interface DelegatedSlotUsageResponse {
  homeTenantId: string;
  /** Effective limit (override when set, else the plan entitlement). */
  limit: number;
  /** The plan entitlement (Community 0, Pro 2). */
  catalogLimit: number;
  /** The Global Admin override; absent when the catalog value applies. */
  overrideLimit?: number;
  used: number;
  /** Distinct managed tenant ids (lowercase) reachable by users homed in this tenant. */
  managedTenantIds: string[];
  /** Pending self-service invitations (each holds a slot until accepted, cancelled or expired). */
  pendingInvitations: number;
  /** Release holds: slots freed by a removal that stay occupied for 24 hours. */
  holds: DelegatedSlotHold[];
}

/** Response of GET delegations/accept?token=: what accepting would do — no mutation. */
export interface DelegationAcceptPreviewResponse {
  /** The inviting (managing) tenant. */
  homeTenantId: string;
  homeTenantDomain?: string;
  expiresUtc: string;
  /** Pending | Accepted | Cancelled | Released | Expired. */
  status: string;
  /** The caller's tenant — the one that would be managed. */
  targetTenantId: string;
  targetTenantDomain?: string;
}

export interface DelegationAssignRequest {
  /** The member's principal key as listed under Access Management: a person's UPN, or the app:<client-id> key of a service principal member (read-only like every assignee). */
  upn: string;
}

/** Response of POST delegations/assignees. */
export interface DelegationAssignResponse {
  assignment: TenantGroupAssignment;
}

/** Response of GET delegations/assignees: the managing tenant's own users on its self-service group. */
export interface DelegationAssigneeListResponse {
  homeTenantId: string;
  groupId: string;
  assignees: TenantGroupAssignment[];
}

/** One invitation row as the managing tenant sees it. Never carries the token. */
export interface DelegationInvitationItem {
  invitationId: string;
  /** Pending | Accepted | Cancelled | Released | Expired (derived: pending past its expiry). */
  status: string;
  createdBy: string;
  createdUtc: string;
  expiresUtc: string;
  acceptedUtc?: string;
  acceptedBy?: string;
  /** The managed tenant (accepted / released rows). */
  tenantId?: string;
  tenantDomain?: string;
  /** Released rows: while in the future the slot is still occupied. */
  holdUntilUtc?: string;
}

/** Response of GET delegations/invitations. */
export interface DelegationInvitationListResponse {
  homeTenantId: string;
  invitations: DelegationInvitationItem[];
}

/** Body of DELETE vulnerability/cpe-mapping. */
export interface DeleteCustomCpeMappingRequest {
  /** Defaults to "unknown". */
  normalizedVendor?: string | null;
  normalizedProduct: string;
  /** The mapping's row key as the listing gives it; when set, vendor and product are not needed. */
  rowKey?: string | null;
  /** custom (default) or auto. Seed and community mappings are not deleted here. */
  source?: string | null;
}

/** One sampled table row key (delete preview / stored manifest summary). */
export interface DeletionRowKeySample {
  pk: string;
  rk: string;
}

export interface DeliveryLatencyMetrics {
  p50Ms: number;
  p95Ms: number;
  p99Ms: number;
  avgMs: number;
  sampleCount: number;
  clockSkewPercent: number;
}

/** Sessions in the window in three groups, each summing to Total: enrollment type (AutopilotV1 + DevicePreparation), join type (EntraJoin + HybridJoin) and Autopilot deployment mode (UserDriven + SelfDeploying + WhiteGlove, summing to AutopilotV1). Every percentage is the share of all sessions in the window. */
export interface DeploymentTypeMetrics {
  /** Windows Autopilot sessions (classic, enrollment type v1). */
  autopilotV1: number;
  autopilotV1Percentage: number;
  /** Windows Autopilot device preparation sessions (enrollment type v2). */
  devicePreparation: number;
  devicePreparationPercentage: number;
  /** Sessions whose Autopilot profile does not ask for a hybrid join. */
  entraJoin: number;
  entraJoinPercentage: number;
  /** Sessions whose Autopilot profile asks for a hybrid join. */
  hybridJoin: number;
  hybridJoinPercentage: number;
  /** Autopilot v1 sessions that are neither pre-provisioned nor self-deploying. */
  userDriven: number;
  userDrivenPercentage: number;
  /** Autopilot v1 sessions with a self-deploying profile that are not pre-provisioned. Sessions whose agent predates the profile flag count as user-driven. */
  selfDeploying: number;
  selfDeployingPercentage: number;
  /** Pre-provisioned (White Glove) sessions. */
  whiteGlove: number;
  whiteGlovePercentage: number;
}

/** Response of GET health/detailed: the full system health report (always 200; per-check status is in the body). Non-GA callers get a filtered check list. */
export interface DetailedHealthCheckResponse {
  service: string;
  timestamp: string;
  overallStatus: string;
  checks: HealthCheck[];
  version: string;
  commitHash: string;
  buildUtc: string;
}

/** Per-device enrollment history for F2 (insights spec §F2) — one row per device key (TenantId, normalized serial), holding the compact chain of the device's terminal sessions (capped at the 20 most recent) plus derived journey counts. Written inline at every session-terminal transition (so the session-detail banner is fresh) and healed by the rolling maintenance sweep, which also drops refs of deleted sessions (tombstone-driven) and deletes the row when the chain empties. Junk serials (placeholder identities) never get a row. Persisted in DeviceHistories; wiped on tenant offboarding — deliberately NOT part of the per-session deletion manifest, because the row aggregates many sessions. */
export interface DeviceHistory {
  tenantId: string;
  /** Normalized device key component: trimmed + lower-cased serial (spec: trim + case-fold). */
  serialKey: string;
  /** Display serial as last reported (trimmed, original casing). */
  serialNumber: string;
  manufacturer: string;
  model: string;
  /** Terminal session refs ordered by StartedAt ascending, capped at the 20 most recent. */
  chain: DeviceSessionRef[];
  /** Attempt count of the LAST journey in the chain (open or completed) — the "Attempt N" the session banner shows. */
  currentJourneyAttempts: number;
  /** Journeys represented in the retained chain (the 20-cap can hide older journeys — this is a chain-scoped count, not a lifetime claim). */
  journeyCount: number;
  /** Journey-grouping algorithm version (truthfulness rule 8: a definition change never silently mixes semantics). */
  journeyVersion: number;
  lastUpdated: string;
}

/** One attempt-histogram bucket: how many completed journeys took exactly Attempts attempts. */
export interface DeviceJourneyAttemptBucket {
  attempts: number;
  journeyCount: number;
}

/** Daily First-Time-Right rollup for one (tenant, date) — F2 PR4 (insights spec §F2). A journey counts on the StartedAt date of its COMPLETING success session (same StartedAt-date bucketing as every other daily aggregate; the rolling sweep re-buckets late-terminating sessions idempotently). Only journeys that ended with a terminal success are counted — open journeys (no success yet, incl. WhiteGlove waiting for its user session) and gap-abandoned journeys never enter numerator or denominator. Counts are additive across days, so a window rate is the sum of daily rows — no rolling-window row is needed (unlike the median-based time-attribution aggregates). Rows are written even below the ≥20-completed-journeys UI gate: the UI needs the n to say "insufficient data (n=3)" (truthfulness rule 4). Junk-serial exclusions are disclosed per day (rule 7). "global" mirror rows sum all tenants. */
export interface DeviceJourneyDailyAggregate {
  /** Calendar day (UTC, "yyyy-MM-dd") the completing success sessions STARTED. */
  date: string;
  /** Tenant GUID, or "global" for the cross-tenant row. */
  tenantId: string;
  /** Journey-grouping algorithm version the counts were computed with (rule 8). */
  journeyVersion: number;
  /** Journeys completed (first terminal success) on this date — the FTR denominator. */
  completedJourneyCount: number;
  /** Completed journeys with attempt count == 1 — the FTR numerator. */
  firstTimeRightCount: number;
  /** Attempt distribution across the completed journeys, ordered by attempts ascending. */
  attemptHistogram: DeviceJourneyAttemptBucket[];
  /** Terminal sessions on this date excluded for junk/placeholder serials — disclosed, never silent (rule 7). */
  excludedSessionCount: number;
  computedAt: string;
}

/** Response of GET metrics/device-journeys and GET global/metrics/device-journeys: daily First-Time-Right rows of the window plus their sums, the merged attempt histogram, and the repeat-devices violator list (absent on the cross-tenant aggregate). */
export interface DeviceJourneyMetricsResponse {
  success: boolean;
  windowDays: number;
  totals: DeviceJourneyWindowTotals;
  /** Daily rows of the window, date ordinal order. */
  daily: DeviceJourneyDailyAggregate[];
  /** Devices whose current journey took at least 2 attempts; absent on the cross-tenant aggregate (no per-device drill there). */
  repeatDevices?: DeviceJourneyRepeatDevice[];
}

/** One repeat-device violator row (current journey took at least 2 attempts, newest terminal session in the window). */
export interface DeviceJourneyRepeatDevice {
  serialNumber: string;
  manufacturer: string;
  model: string;
  attempts: number;
  journeyCount: number;
  lastStatus: string;
  lastSessionId: string;
  lastStartedAt: string;
  /** Failure reason of the newest failed attempt; empty when unavailable (fail-soft point-read). */
  lastFailureReason: string;
}

/** Window totals of the device-journey response (additive sums over the daily rows). */
export interface DeviceJourneyWindowTotals {
  completedJourneys: number;
  firstTimeRight: number;
  /** Null with zero completed journeys — no rate claim, never 0 (truthfulness rule 1). */
  ftrRatePct?: number;
  excludedSessions: number;
  attemptHistogram: DeviceJourneyAttemptBucket[];
}

/** One serial-number bucket in the GetDeviceNotRegistered aggregation. All values are self-reported by devices through the unauthenticated distress channel — UNVERIFIED. */
export interface DeviceNotRegisteredItem {
  serialNumber: string;
  manufacturer: string;
  model: string;
  /** Sticky-true across the bucket: once any report carried the W365 marker. */
  isCloudPc: boolean;
  attemptCount: number;
  firstSeen: string;
  lastSeen: string;
}

/** Success body of GET audit/device-not-registered: unregistered-device rejections aggregated by serial number over the distress-report retention window. */
export interface DeviceNotRegisteredResponse {
  success: boolean;
  aggregated: DeviceNotRegisteredItem[];
  /** Count of raw DeviceNotRegistered distress reports before aggregation. */
  totalRawReports: number;
  dataQualityNotice: string;
}

/** One terminal session of a device inside its Chain — the compact ref the F2 journey grouping runs on (insights spec §F2). Only terminal sessions (Succeeded / Failed / Incomplete) become refs: a WhiteGlove Pending or an AwaitingUser/Stalled session is an OPEN session and must never appear as an attempt. */
export interface DeviceSessionRef {
  sessionId: string;
  startedAt: string;
  /** Terminal timestamp; feeds the 30-day journey-gap rule (fallback: StartedAt). */
  completedAt?: string;
  /** SessionStatus name ("Succeeded" / "Failed" / "Incomplete"). */
  status: string;
  /** "v1" (Autopilot Classic/ESP) or "v2" (Windows Device Preparation). */
  enrollmentType: string;
  isPreProvisioned: boolean;
  /** The session's authoritative DurationSeconds verbatim (WhiteGlove pause excluded by design) — F2 surfaces must never recompute CompletedAt − StartedAt, which is later in 25 % of terminal sessions. Null for Incomplete (deliberately stores no duration). */
  durationSeconds?: number;
  /** An administrator flipped this session's terminal status via the portal — the chain flags it (truthfulness guard §F2). */
  adminMarked: boolean;
}

/** One thing the evidence names as the cause: an app, a Store package or an ESP policy provider. */
export interface DiagnosisCulprit {
  /** What it is (DiagnosisCulpritKinds). */
  kind: string;
  /** How it was identified (DiagnosisCulpritEvidence). */
  evidence: string;
  /** Stable identity: the Intune app id, the package full name or the provider name; null when only a name is known. */
  key?: string;
  /** Display name. */
  name: string;
  /** App type as the agent reported it (Win32, MSI, WinGet). */
  appType?: string;
  /** Assignment intent as the agent reported it (Install, Available). */
  intent?: string;
  /** Who the app is assigned to as the agent reported it (User, Device, Dependency). */
  targeted?: string;
  /** The last install state the agent reported (Installing, Error, Downloading, NotInstalled). */
  state?: string;
  /** The error the app or package reported, as sent: a decimal exit code, a hex HRESULT, or an HRESULT in the signed decimal form the IME log writes (0x87D1041C arrives as -2016345060). */
  errorCode?: string;
  /** The installer exit code (signed decimal). */
  exitCode?: string;
  /** IME's check right after the install, or after the restart the installer requested: Detected, NotDetected or DetectedDifferentVersion. Null when the agent did not see it (older agent, restart still pending). */
  postInstallDetection?: string;
  /** How often the install started in this session. */
  installStarts?: number;
  /** The last install start. */
  lastStartedAt?: string;
  /** When the failure was reported. */
  failedAt?: string;
  /** True when the ESP lists the app as blocking; null when that is unknown (never false). */
  espBlocking?: boolean;
  /** Download progress of an app still in flight. */
  progressPercent?: number;
  /** The analyzer's confidence for a Store package (high, medium, low). */
  confidence?: string;
  /** Scope of a policy provider: device, or the user's SID. */
  scope?: string;
  /** How long a policy provider has been stuck. */
  stalledForMinutes?: number;
  /** The event the evidence comes from. */
  eventId?: string;
}

/** The last reported state of one ESP phase. */
export interface DiagnosisEspCategory {
  /** DevicePreparation, DeviceSetup or AccountSetup. */
  category: string;
  /** succeeded, failed or in_progress. */
  state: string;
  /** The steps of the phase in reported order. */
  subcategories: DiagnosisEspSubcategory[];
}

/** The ESP profile settings the device reported. */
export interface DiagnosisEspConfig {
  /** Users may continue past an error ("Continue anyway"). */
  continueAnyway?: boolean;
  /** Users may retry after an error. */
  tryAgain?: boolean;
  /** Users may reset the device after an error. */
  reset?: boolean;
  /** The ESP time limit in minutes. */
  timeoutMinutes?: number;
  /** The user part of the ESP (Account setup) is skipped. */
  skipUserEsp?: boolean;
  /** The device part of the ESP (Device setup) is skipped. */
  skipDeviceEsp?: boolean;
  /** Distinct apps the ESP lists as blocking; the lists are capped, see the blocking_list_truncated caveat. */
  blockingAppCount?: number;
}

/** One step of an ESP phase. */
export interface DiagnosisEspSubcategory {
  /** Apps, Certificates, SecurityPolicies, NetworkConnections, WaitingForAadRegistration and so on. */
  name: string;
  /** The reported state: notStarted, inProgress, succeeded, failed or notRequired. */
  state: string;
  /** The ESP's own status text. */
  statusText?: string;
  /** The HRESULT of a failed step (lowercase hex). */
  errorCode?: string;
}

/** The failed ESP step of an explicit failure. */
export interface DiagnosisFailedStep {
  /** ESP phase: DevicePreparation, DeviceSetup or AccountSetup; null when the failure named none. */
  category?: string;
  /** ESP subcategory such as Apps, Certificates, SecurityPolicies or NetworkConnections. */
  subcategory?: string;
  /** The ESP error as lowercase hex HRESULT (0x87d1041c). */
  errorCode?: string;
  /** The agent's failure type (Provisioning_AccountSetup_Apps_Failed, ESPProgress_Timeout, WhiteGlove_Failed). */
  failureType?: string;
  /** The agent's failure reason (esp_terminal_failure, oobe_update_not_finished). */
  reason?: string;
  /** When the agent reported the failure. */
  at: string;
  /** The event that carries the failure. */
  eventId?: string;
}

/** The verdict of one session and the facts it rests on. */
export interface DiagnosisHeadline {
  /** The session status in the diagnosis vocabulary (DiagnosisOutcomes). */
  outcome: string;
  /** Why the session ended up there (DiagnosisCauses). */
  cause: string;
  /** The code path that set the status (VerdictPaths); derived for rows written before it was stamped. */
  verdictPath: string;
  /** The session's own reason text: the failure, stall or classification reason, or the reconcile reason of a success. The honest fallback whenever the cause is unknown. */
  reasonText?: string;
  /** When the verdict was reached (completion, stall detection or the last event); null while in progress. */
  at?: string;
  /** The analyze rule that marked the session failed (cause rule_ko). */
  ruleId?: string;
  /** The newer session of the same device that replaced this one (cause superseded). */
  supersededBySessionId?: string;
  /** The ESP step that failed, for an explicit failure. */
  failedStep?: DiagnosisFailedStep;
  /** What the evidence names as the cause, strongest first; at most five. */
  culprits?: DiagnosisCulprit[];
  /** The last reported state of each ESP phase (Device preparation, Device setup, Account setup). */
  esp?: DiagnosisEspCategory[];
  /** The ESP profile the device reported. */
  espConfig?: DiagnosisEspConfig;
  /** What the enrollment still waited for, for a session that did not finish. */
  waiting?: DiagnosisWaitItem[];
  /** Limits of the observation that weaken the verdict (DiagnosisCaveats). */
  caveats?: string[];
}

/** Something an unfinished enrollment still waited for. */
export interface DiagnosisWaitItem {
  /** What it is (DiagnosisWaitKinds). */
  kind: string;
  /** The prerequisite, app or provider name as the agent reported it. */
  name: string;
  /** For an app: installing, downloading, pending or likely_stuck. */
  state?: string;
}

/** Wire projection of one built-in diagnostics section. Condition travels as the enum NAME ("Always" | "RealmJoinWatcher" | "DevicePreparation"), never the integer — the web switches on the string. */
export interface DiagnosticsBuiltInSectionWire {
  id: string;
  zipFolder: string;
  /** UNEXPANDED source folder (may contain %ProgramData% or the user-profile token). */
  sourceFolder: string;
  patterns: string[];
  includeSubfolders: boolean;
  description: string;
  condition: string;
}

/** Response of POST diagnostics/download-ticket: a short-lived, self-authenticating download URL for one diagnostics blob (HMAC ticket in the query string). */
export interface DiagnosticsDownloadTicketResponse {
  success: boolean;
  /** Relative download URL ("/api/diagnostics/download?t=..."). */
  url: string;
  expiresAt: string;
  blobName: string;
  /** "Hosted" or "CustomerSas". */
  destination: string;
  /** Best-effort blob size, or null when the size probe timed out/failed — the key is omitted when null. */
  sizeBytes?: number;
}

/** Represents a log file path (or wildcard pattern) to include in the diagnostics ZIP package. Global (built-in) entries are defined by Global Admins; tenants may add their own. */
export interface DiagnosticsLogPath {
  /** File system path or wildcard pattern. Environment variables are expanded by the agent. Wildcards are only allowed in the last path segment (e.g. "C:\Windows\Panther\*.log"). */
  path: string;
  /** Human-readable description shown in the portal. */
  description: string;
  /** True when defined globally by a Global Admin — displayed as read-only for tenants. False when added by the tenant itself. */
  isBuiltIn: boolean;
  /** When true, the agent also collects matching files from subdirectories recursively. Subdirectory structure is preserved in the ZIP (e.g. AdditionalLogs/Logs/subfolder/file.log). Default is false (top-level only). */
  includeSubfolders: boolean;
}

/** Response of GET diagnostics/paths: what every diagnostics package collects before a tenant's own entries — the built-in section catalog (compiled into the agent) and the platform-wide global paths set by Global Admins. Member-readable by design. */
export interface DiagnosticsPathsResponse {
  builtIn: DiagnosticsBuiltInSectionWire[];
  globalPaths: DiagnosticsLogPath[];
}

/** Shared response of POST global/notifications/dismiss-all and POST notifications/dismiss-all: how many notifications were dismissed. */
export interface DismissAllNotificationsResponse {
  success: boolean;
  dismissedCount: number;
}

export interface DistressReportEntry {
  tenantId: string;
  errorType: string;
  manufacturer?: string;
  model?: string;
  serialNumber?: string;
  agentVersion?: string;
  httpStatusCode?: number;
  message?: string;
  agentTimestamp: string;
  ingestedAt: string;
  sourceIp?: string;
  /** Agent-reported W365 marker verdict (CloudPcDetector). UNVERIFIED like every distress field; false for rows written before the field existed. */
  isCloudPc: boolean;
  certSourceState?: string;
  certThumbprint?: string;
  certSubject?: string;
  certIssuer?: string;
  certNotBefore?: string;
  certNotAfter?: string;
  osBuild?: string;
  oobeState?: string;
  tpmVersion?: string;
  espPhase?: string;
  deviceBootUtc?: string;
}

/** Success body of GET global/distress-reports: the newest pre-auth distress reports across all tenants, newest first (Global Admin). */
export interface DistressReportListResponse {
  success: boolean;
  count: number;
  reports: DistressReportEntry[];
  /** True when the table held more reports than the list carries (the oldest are left out). */
  truncated: boolean;
}

/** Body of POST diagnostics/download-ticket and POST global/session-reports/download-ticket. */
export interface DownloadTicketRequest {
  blobName?: string | null;
}

/** Body of POST rules/analyze/dryrun: a draft rule evaluated against one session. */
export interface DryRunAnalyzeRuleRequest {
  sessionId?: string | null;
  rule?: AnalyzeRule | null;
}

/** Response of POST rules/analyze/dryrun: the full diagnostic trace of one draft-rule evaluation against a session. */
export interface DryRunAnalyzeRuleResponse {
  success: boolean;
  sessionId: string;
  /** The full diagnostic trace of the evaluation. */
  result: RuleDryRun;
}

export interface EfficiencyOffender {
  sessionId: string;
  tenantId: string;
  deviceName?: string;
  dimension: string;
  value: number;
}

/** Body of PUT global/email-templates/{kind}: the override HTML to store. */
export interface EmailTemplateRequest {
  html?: string | null;
}

/** Response of DELETE global/email-templates/{kind}: reset to the built-in template. */
export interface EmailTemplateResetResponse {
  /** "welcome" or "farewell". */
  kind: string;
  isOverridden: boolean;
}

/** Response of GET global/email-templates/{kind}: the effective template. */
export interface EmailTemplateResponse {
  /** "welcome" or "farewell". */
  kind: string;
  subject: string;
  isOverridden: boolean;
  /** The effective template HTML: the override when stored, otherwise the built-in raw template. */
  html: string;
  builtInHtml: string;
  /** Who stored the override, or null when no override exists — the key is omitted when null. */
  updatedBy?: string;
  /** When the override was stored, or null when no override exists — the key is omitted when null. */
  updatedUtc?: string;
  /** The domain placeholder token used in the raw template. */
  placeholder: string;
  maxLength: number;
  /** Where a test send goes when the request names no recipient: the caller's tenant activation notification address, else its ContactEmail, else the caller's UPN. Null when none of them is set — the key is omitted when null. */
  testRecipient?: string;
  /** Which field TestRecipient came from: "notificationEmail", "contactEmail" or "userPrincipalName". Null together with it — the key is omitted when null. */
  testRecipientSource?: string;
}

/** Response of PUT global/email-templates/{kind}: override stored. */
export interface EmailTemplateSaveResponse {
  /** "welcome" or "farewell". */
  kind: string;
  isOverridden: boolean;
  updatedBy: string;
  updatedUtc: string;
}

/** Body of POST global/email-templates/{kind}/test (optional; empty = the stored template to the default recipient). */
export interface EmailTemplateTestSendRequest {
  /** An unsaved draft to send instead of the effective template. */
  html?: string | null;
  /** One plain address to send the test to instead of the caller's default test recipient. */
  toEmail?: string | null;
}

/** Response of POST global/email-templates/{kind}/test: the test mail was accepted by the provider. */
export interface EmailTemplateTestSendResponse {
  sentTo: string;
  domainName: string;
  /** True when an unsaved draft body was sent instead of the effective template. */
  draft: boolean;
}

/** POST notifications/email-updates/confirm — the code from the confirmation link (anonymous). */
export interface EmailUpdatesConfirmRequest {
  code: string;
}

/** POST notifications/email-updates/confirm — what the confirmed subscription delivers, and where. */
export interface EmailUpdatesConfirmResponse {
  email: string;
  whatsNew: boolean;
  announcements: boolean;
}

/** GET · PUT · DELETE notifications/email-updates — the caller's own subscription to What's new and Service announcements by e-mail. */
export interface EmailUpdatesStatusResponse {
  /** none · pending (a confirmation link is out) · confirmed (updates go out). */
  status: string;
  /** The address updates go to, or the one waiting for confirmation; absent with status none. */
  email?: string;
  whatsNew: boolean;
  announcements: boolean;
  /** When the address was confirmed; present with status confirmed. */
  confirmedUtc?: string;
}

/** PUT notifications/email-updates — subscribe, change topics or address, or send the confirmation again. A new address needs a new confirmation and stops updates to the old one; topics alone do not. */
export interface EmailUpdatesSubscribeRequest {
  email: string;
  whatsNew: boolean;
  announcements: boolean;
  /** Send a new confirmation link for the pending address; the previous link stops working. */
  resend: boolean;
}

/** POST notifications/email-updates/unsubscribe — the address that gets no more update e-mails. */
export interface EmailUpdatesUnsubscribeResponse {
  email: string;
}

/** Represents a single event during enrollment */
export interface EnrollmentEvent {
  /** Unique identifier for this event */
  eventId: string;
  /** Session identifier this event belongs to */
  sessionId?: string;
  /** Tenant identifier */
  tenantId?: string;
  /** Timestamp when the agent detected/created this event on the device (UTC). Set at construction time (DateTime.UtcNow) or from the source's native timestamp (e.g., Windows EventLog TimeCreated). The backend stores this as-is — it is the authoritative "agent-side" timestamp, not a server-side receive time. */
  timestamp: string;
  /** Server-side UTC timestamp set when the backend receives and stores this event. Null for events that pre-date this feature. Never set by the agent. */
  receivedAt?: string;
  /** Device-clock UTC timestamp of the moment the agent SENT the upload batch carrying this event (X-Send-Time-Utc request header, one value per ingest request — never set by the agent per event). Same clock frame as Timestamp, so SentAt − Timestamp is pure spool delay and ReceivedAt − SentAt is network latency plus device-vs-server clock offset — the two are indistinguishable without this field. Null for events from agents that pre-date the header. */
  sentAt?: string;
  /** Type of event (e.g., "phase_transition", "app_install_start", "error") */
  eventType: string;
  /** Severity as string for JSON serialization */
  readonly severity: string;
  /** Source of the event — typically the producing class name (e.g. "ImeLogTracker", "EnrollmentTracker", "DecisionEngine") or a stable lifecycle label ("Agent"). */
  source: string;
  /** Phase as number for JSON serialization (frontend expects number) */
  readonly phase: number;
  /** Phase name as string for JSON serialization */
  readonly phaseName: string;
  /** Human-readable message */
  message: string;
  /** Additional structured data */
  data: Record<string, unknown>;
  /** Sequence number for ordering events with same timestamp */
  sequence: number;
  /** Original agent-side timestamp preserved when the backend clamps an out-of-range value. Null when the timestamp was within the valid range and no correction was needed. Use this for troubleshooting and root-cause analysis of clock issues on devices. */
  originalTimestamp?: string;
  /** True when the backend had to clamp the agent-side Timestamp to a valid range. When set, OriginalTimestamp contains the raw value the agent sent. AI analysis and UI should treat clamped timestamps with caution. */
  timestampClamped: boolean;
  /** Azure Table Storage RowKey — format: {Timestamp:yyyyMMddHHmmssfff}_{Sequence:D10} Represents the exact sort key used in storage. */
  rowKey: string;
  /** Reducer StepIndex of the DecisionTransition whose EmitEventTimelineEntry effect produced this event. Nullable for forward-compat (events that pre-date Codex follow-up #3 or that are emitted outside the reducer pipeline). Together with CausedBySignalOrdinal this replaces the always-empty DecisionTransition.EmittedEventSequences — the forward link lives on the event side because the event's Sequence is assigned after the journal record is already on disk. */
  causedByTransitionStepIndex?: number;
  /** SessionSignalOrdinal of the signal that drove the transition which emitted this event. Nullable for the same reason as CausedByTransitionStepIndex. Lets the Inspector jump "event → causing signal" without joining through the transitions table. */
  causedBySignalOrdinal?: number;
}

/** Outcome of the last EPSS re-score run on THIS instance (in-memory). */
export interface EpssRefreshRunWire {
  rows: number;
  cves: number;
  scored: number;
  rowsRewritten: number;
  error?: string;
  /** Preformatted ISO-8601 start timestamp. */
  startedUtc: string;
  /** Preformatted ISO-8601 finish timestamp, or null (key omitted) while still running. */
  finishedUtc?: string;
}

/** Response of GET feedback/eligibility: whether the caller should be shown the feedback prompt. */
export interface FeedbackEligibilityResponse {
  eligible: boolean;
}

/** One feedback interaction as rendered on the Global Admin dashboard. */
export interface FeedbackEntryWire {
  type?: string;
  upn?: string;
  tenantId?: string;
  displayName?: string;
  /** Absent on dismissals. */
  rating?: number;
  /** Absent on dismissals. */
  comment?: string;
  dismissed: boolean;
  submitted: boolean;
  /** ISO-8601 round-trip string; absent when never stamped. */
  interactedAt?: string;
  historyRowKey?: string;
  domainName?: string;
  /** The entry's 12-character reference (lowercase hex) on every kind; absent only on a row that has none yet. */
  feedbackId?: string;
  /** Reply address a general-feedback sender entered; absent when none was given. */
  contactEmail?: string;
  /** How often a rating prompt was dismissed (0 to 2); absent on the other kinds. */
  dismissCount?: number;
  /** When an operator marked the entry Done (ISO-8601 round-trip string); absent while it is open. */
  handledAt?: string;
  /** Sign-in name of the operator who marked the entry Done; absent while it is open. */
  handledBy?: string;
  /** The operator's internal note on the entry; absent when there is none. */
  adminNote?: string;
}

/** Response of GET feedback/all (Global Admin dashboard): every stored feedback entry. */
export interface FeedbackListResponse {
  feedback: FeedbackEntryWire[];
}

/** Body of POST feedback. */
export interface FeedbackRequest {
  /** 1..5 for a submission; omitted on a dismissal. */
  rating?: number | null;
  comment?: string | null;
  dismissed: boolean;
}

export interface FleetDailyPoint {
  date: string;
  success: number;
  failed: number;
}

/** Same bucket shape as FleetModelHealth. */
export interface FleetFailingModel {
  manufacturer: string;
  model: string;
  label: string;
  failed: number;
  /** All sessions on this model in the window, including in-flight ones. */
  total: number;
  /** Failed / (Failed + Succeeded) * 100, rounded — finished enrollments only. */
  failureRate: number;
}

export interface FleetFailureReason {
  reason: string;
  count: number;
}

/** One Autopilot group tag bucket. GroupTag is the tag's most frequent spelling in the window and the value to filter by (empty for the sessions without a tag); Label is the same spelling, or "No group tag". */
export interface FleetGroupTagHealth {
  groupTag: string;
  label: string;
  /** All sessions with this tag in the window, including in-flight ones. */
  total: number;
  succeeded: number;
  /** Clients derive the rate as Succeeded / (Succeeded + Failed). */
  failed: number;
  /** True when the view filter took this bucket out of the other figures. */
  excluded: boolean;
}

/** Server-computed Fleet Health aggregates. Replaces the client-side pass that drained up to 200k raw sessions into the browser and aggregated on the main thread. Built once per request from the windowed session list — see MetricsMath.BuildFleetHealthPayload. Presentation-only derivations (bar-chart maxima, weekday/month axis labels) stay on the client; this payload carries the data, not the formatting. */
export interface FleetHealthMetrics {
  success: boolean;
  days: number;
  stats: FleetHealthStats;
  /** One entry per day in the window, oldest-first. Date is UTC "yyyy-MM-dd". */
  dailyData: FleetDailyPoint[];
  /** Top failure reasons by count (descending). */
  failureReasons: FleetFailureReason[];
  /** Device models by enrollment volume (descending). */
  modelHealth: FleetModelHealth[];
  /** Device models by average successful enrollment duration (descending). */
  slowestModels: FleetSlowModel[];
  /** Device models by failure count (descending). */
  topFailingModels: FleetFailingModel[];
  /** Sessions per Autopilot group tag over the whole window — buckets the group-tag view filter excluded stay in the list, flagged — by volume, at most 50. Empty when no session in the window carries a group tag. */
  groupTagHealth: FleetGroupTagHealth[];
  /** Sessions the group-tag view filter took out of every other figure; 0 without a filter. */
  excludedSessions: number;
  /** The group tags the view filter excluded, as requested. */
  excludedGroupTags: string[];
  /** Whether the view filter excluded the sessions without a group tag. */
  excludeUntagged: boolean;
  computedAt: string;
}

export interface FleetHealthStats {
  total: number;
  succeeded: number;
  failed: number;
  inProgress: number;
  /** Terminal, non-failure sessions (timeout reclassification). Surfaced as its own count; not a failure. */
  incomplete: number;
  /** Succeeded / (Succeeded + Failed) * 100 (one decimal) — finished enrollments only, matching the SLA convention. 0 when nothing has finished yet (clients render "—"). */
  successRate: number;
  /** Average duration in minutes over non-in-progress sessions that carry a duration. Kept for API compatibility; the cards lead with the median, which a handful of multi-hour outliers (overnight ESP, WhiteGlove late user phase) cannot drag around. */
  avgDurationMinutes: number;
  /** Median duration in minutes over the same population as AvgDurationMinutes. */
  medianDurationMinutes: number;
  /** 90th-percentile duration in minutes over the same population — the tail signal the median alone would hide. */
  p90DurationMinutes: number;
}

/** One device-model bucket. Sessions are grouped by (Manufacturer, Model) as stored on the session; the two fields travel separately so a client can address them as the two session fields they are (the dashboard search's manufacturer=… model=…), and Label is the display key — "{Manufacturer} {Model}" trimmed, or "Unknown" when both are blank. */
export interface FleetModelHealth {
  manufacturer: string;
  model: string;
  label: string;
  /** All sessions on this model in the window, including in-flight ones. */
  total: number;
  succeeded: number;
  /** Clients derive the per-model rate as Succeeded / (Succeeded + Failed). */
  failed: number;
}

/** Same bucket shape as FleetModelHealth. */
export interface FleetSlowModel {
  manufacturer: string;
  model: string;
  label: string;
  avgMinutes: number;
  count: number;
}

/** Defines what data the agent should collect Gather rules are delivered to the agent via the config API and can be managed (enabled/disabled, created) through the portal */
export interface GatherRule {
  /** Unique rule identifier (e.g., "GATHER-NET-001") */
  ruleId: string;
  /** Human-readable rule title (e.g., "Collect WinHTTP Proxy Settings") */
  title: string;
  /** Detailed description of what this rule collects and why */
  description: string;
  /** Rule category: network, identity, apps, device, esp, enrollment */
  category: string;
  /** Semantic version of this rule (e.g., "1.0.0") */
  version: string;
  /** Author of this rule */
  author: string;
  /** Whether this rule is currently enabled for the tenant */
  enabled: boolean;
  /** Whether this is a built-in rule (shipped with the system) Built-in rules cannot be deleted, only disabled */
  isBuiltIn: boolean;
  /** Whether this is a community-contributed rule Community rules behave like built-in rules (read-only, state stored separately) but are displayed with a distinct "Community" badge in the portal */
  isCommunity: boolean;
  /** Where this global rule row came from — see RuleProvenance. Drives the self-maintaining sunset: "embedded"/null = owned by the deployed binary's catalog (may be sunset when it leaves that catalog); "github" = reseeded from GitHub ahead of the binary (exempt from the embedded catalog sunset/filter). Null on pre-existing rows = embedded. */
  provenance?: string | null;
  /** Type of data collection: - "registry": Read values from the Windows Registry - "eventlog": Read entries from a Windows Event Log - "wmi": Execute a WMI/CIM query - "file": Check file/directory existence and optionally read content - "command_allowlisted": Run a pre-approved command (PowerShell or CLI). Only commands on the agent's hardcoded allowlist in GatherRuleExecutor.cs are permitted. Unlisted commands are blocked and generate a security_warning event. See the allowlist in GatherRuleExecutor.cs for the full list of approved commands. - "logparser": Parse a CMTrace-format log file using a regex pattern with named capture groups */
  collectorType: string;
  /** Target for collection: - registry: Registry path (e.g., "HKLM\SOFTWARE\Microsoft\...") - eventlog: Event log name (e.g., "Microsoft-Windows-DeviceManagement-Enterprise-Diagnostics-Provider/Admin") - wmi: WMI query (e.g., "SELECT * FROM Win32_TPM WHERE __NAMESPACE='root\\CIMV2\\Security\\MicrosoftTpm'") - file: File or directory path with env vars (e.g., "C:\Windows\INF\setupapi.dev.log") - command_allowlisted: Exact command string as it appears in the allowlist (e.g., "Get-Tpm", "dsregcmd /status") - logparser: Log file path with env vars (e.g., "%ProgramData%\Microsoft\IntuneManagementExtension\Logs\AppWorkload.log") */
  target: string;
  /** Additional parameters for the collector: - registry: { "valueName": "ProxyServer" } — omit to read all values - eventlog: { "maxEntries": "10", "source": "...", "eventId": "62407", "messageFilter": "*ESPProgress*" } - wmi: { "namespace": "root\\CIMV2\\Security\\MicrosoftTpm" } - file: { "readContent": "true" } — only reads files <50 KB - command_allowlisted: (no additional parameters — command is the full string in Target) - logparser: { "pattern": "regex with (?<namedGroups>)", "trackPosition": "true", "maxLines": "1000" } */
  parameters: Record<string, string>;
  /** Trigger type: "startup", "phase_change", "phase_exit", "interval", "on_event". "phase_change" fires once when the phase in is ENTERED, "phase_exit" once when it is LEFT — the two one-shot bookends of a phase. */
  trigger: string;
  /** Interval in seconds (only used when Trigger = "interval") */
  intervalSeconds?: number | null;
  /** Phase to trigger on (used when Trigger = "phase_change" or "phase_exit"). Canonical tokens are the EnrollmentPhase enum names, e.g. "DeviceSetup", "AccountSetup", "Complete". Empty = every phase transition. */
  triggerPhase: string;
  /** Event type to trigger on (only used when Trigger = "on_event") e.g., "app_install_failed" */
  triggerEventType: string;
  /** Restricts the rule to run only while the current enrollment phase is one of these phases. Canonical tokens are the EnrollmentPhase enum names ("Start", "DevicePreparation", "DeviceSetup", "AppsDevice", "AccountSetup", "AppsUser", "FinalizingSetup", "Complete"); "Unknown" and "Failed" are rejected by backend validation. Null or empty = unrestricted (runs in every phase — legacy behavior). Mutually exclusive with ActiveFromPhase; if both are set the agent defensively prefers this list. Applies to ALL trigger types. Before the first phase signal of a session, scoped rules are inactive. */
  activePhases?: string[];
  /** Activates the rule once the enrollment phase first reaches this phase (ordinal comparison on EnrollmentPhase, ignoring Unknown/Failed), then keeps it active for the rest of the session (sticky latch — including through Failed). Canonical tokens as in ActivePhases. Null = unrestricted. Mutually exclusive with ActivePhases. */
  activeFromPhase?: string | null;
  /** Emit behavior for collected results: null / "always" = emit on every collection (legacy behavior); "on_change" = poll on the trigger cadence but emit only when the collected result differs from the last emitted one. The first in-scope result always emits; the suppressed poll count is carried on the next emitted event (suppressedPolls / suppressedSinceUtc in the event data). */
  emitMode?: string | null;
  /** Opt-in: let the backend explain error-code fields in this rule's output (exitCode, errorCode, hresult, …) with the Windows/MSI/Intune catalog, i.e. attach the *Info siblings the built-in events get. Default false — gather-rule payload keys are author-chosen and the codes usually come from third-party logs or commands (HP Image Assistant, Dell Command Update, custom scripts) with their own exit-code numbering, where the catalog meaning would be confidently wrong. Set to true only when the parsed source really uses Windows codes (e.g. an msiexec or IME log). The agent stamps enrichErrorCodes: true into the event data so the read-time enricher can honour it without knowing the rule. */
  enrichErrorCodes: boolean;
  /** EventType for the emitted event (e.g., "gather_proxy_settings") */
  outputEventType: string;
  /** Severity for the emitted event Default: "Info" */
  outputSeverity: string;
  /** Tags for filtering and categorization */
  tags: string[];
  /** When this rule was created */
  createdAt: string;
  /** When this rule was last updated */
  updatedAt: string;
}

/** Gather-rule listing envelope shared by GetGatherRules (tenant-scoped) and GetGlobalGatherRules (Global Admin, ?tenantId= scoped). */
export interface GatherRuleListResponse {
  success: boolean;
  rules: GatherRule[];
}

/** Body of POST feedback/general: free-text feedback from a member of a tenant to the Autopilot Monitor team. */
export interface GeneralFeedbackRequest {
  /** The feedback text, 1 to 4096 characters after trimming. */
  message: string;
  /** Optional reply address, for senders whose sign-in name is not a mailbox. */
  contactEmail?: string | null;
}

/** Default (lean) geographic drilldown envelope shared by GetGeographicLocationSessions and GetGlobalGeographicLocationSessions — per-row payload an order of magnitude smaller than the full LocationSessionRow shape. */
export interface GeographicLocationSessionsLeanResponse {
  success: boolean;
  sessions: LocationSessionLeanRow[];
  totalCount: number;
}

/** Full geographic drilldown envelope shared by GetGeographicLocationSessions and GetGlobalGeographicLocationSessions when the caller passes ?full=1. */
export interface GeographicLocationSessionsResponse {
  success: boolean;
  sessions: LocationSessionRow[];
  totalCount: number;
}

/** Response containing geographic performance metrics aggregated by location. */
export interface GeographicMetricsResponse {
  success: boolean;
  /** Locations of physical devices; GlobalAverages is computed over these. */
  locations: LocationMetrics[];
  /** Windows 365 Cloud PC sessions, grouped like Locations. A Cloud PC's location is the Azure region it runs in, not where its users work, so these rows stay out of Locations and the benchmark; their vs-global figures compare with the physical devices, and they never count as outliers. */
  cloudPcLocations: LocationMetrics[];
  globalAverages: GlobalAverages;
  computedAt: string;
  totalSessions: number;
  /** Sessions with location data, Cloud PCs included. */
  locationsWithData: number;
  /** Sessions in CloudPcLocations (part of LocationsWithData). */
  cloudPcSessionsWithData: number;
  /** Whether geo-location collection is enabled for this tenant */
  geoLocationEnabled: boolean;
  /** Paged requests only (pageSize): every location in the window, of which Locations is one page. Null, and the key omitted, on an unpaged request. */
  totalLocations?: number;
  /** Absolute-path link to the next page, or null on the last page / non-paged variant — the key is omitted when null. */
  nextLink?: string;
}

/** Response of GET global/presence: users active within the requested window. */
export interface GetActiveUsersResponse {
  success: boolean;
  windowMinutes: number;
  activeCount: number;
  users: ActiveUserItem[];
}

/** Response of GET preview/notification-emails: every stored notification address, keyed by lowercased tenant id. */
export interface GetAllPreviewNotificationEmailsResponse {
  count: number;
  emails: Record<string, string>;
}

/** Paginated/projected response of GET config/all (delegated one-shot page and the GA ?pageSize= mode): keep-list projections of the tenant configurations (TenantConfigProjection dictionaries — secrets can never be selected). */
export interface GetAllTenantConfigurationsResponse {
  count: number;
  /** Keep-list field projections (TenantConfigProjection.ProjectAll dictionaries). */
  tenants: (Record<string, unknown>)[];
  /** Absolute-path link to the next page, or null on the last page — the key is omitted when null. */
  nextLink?: string;
}

/** Response of GET apps/fleet-context?appName=: how one app fared in the tenant's other enrollments of the last WindowDays days, for the diagnosis page. One row is one enrollment; the asking session is left out. */
export interface GetAppFleetContextResponse {
  success: boolean;
  appName: string;
  source: string;
  windowDays: number;
  /** Succeeded and not a skip. */
  installed: number;
  /** Succeeded as Skipped or Postponed: no install attempt. */
  skipped: number;
  failed: number;
  /** The observation ended before an outcome. */
  incomplete: number;
  /** No outcome yet. */
  inProgress: number;
  /** Rows left out because the name stood for two apps in one enrollment. */
  collisionExcluded: number;
  /** The three most frequent failure codes of the failed rows, most frequent first. */
  topFailureCodes: AppAnalyticsFailureCode[];
}

/** Response of GET vulnerability/cpe-mappings: every mapping plus the count. */
export interface GetCpeMappingsResponse {
  mappings: CpeMappingItem[];
  total: number;
}

/** Device enrollment-history envelope (GetDeviceHistory). History is absent as a NORMAL outcome (unknown device, junk serial, or every chain ref pruned). */
export interface GetDeviceHistoryResponse {
  success: boolean;
  /** Absent when the device has no history row — the banner simply stays hidden. */
  history?: DeviceHistory;
  /** The requesting session's attempt number within its journey; absent without a ?sessionId= parameter, when the session is unknown, or when the position cannot be computed (fail-soft, never a guessed position). */
  attemptNumber?: number;
}

/** Request to get a short-lived SAS URL for diagnostics package upload. Called by the agent just before upload — the URL is never cached in config. */
export interface GetDiagnosticsUploadUrlRequest {
  tenantId: string;
  sessionId: string;
  fileName: string;
}

/** Response containing a short-lived SAS URL for diagnostics package upload. Also the body of the route's 4xx/5xx refusals (Success = false + Message), which the agent reads as-is. */
export interface GetDiagnosticsUploadUrlResponse {
  success: boolean;
  uploadUrl?: string;
  expiresAt: string;
  message?: string;
  /** Canonical blob path the agent MUST persist as SessionSummary.DiagnosticsBlobName after a successful upload. Encodes the destination-specific path layout so the download path can find the blob later without having to reconstruct it: CustomerSas: equal to the request filename (e.g. AgentDiagnostics-...zip).Hosted: tenant-prefixed (e.g. {tenantId}/AgentDiagnostics-...zip). Null for older backends that predate this field — the agent then falls back to the request filename for back-compat. */
  blobName?: string;
  /** Which destination minted the SAS in UploadUrl: "CustomerSas" or "Hosted". Surfaced so the agent's ingest path can attach it to the next telemetry batch (the download path needs the per-session destination, NOT the current tenant setting — those can diverge if the admin switches modes after some sessions have already uploaded). */
  destination?: string;
}

/** Response of GET auth/global-admins: every Global Admin/Reader row. */
export interface GetGlobalAdminsResponse {
  admins: GlobalAdminRow[];
}

/** The all-tenant MCP usage overview of the Global Admin metrics page (GetGlobalMcpUsageOverview) over whole UTC days: tenants with their accounts and quota state, the tool ranking, the quota refusals, the per-minute peaks and the daily trend. "Calls" are tool calls (request telemetry, one MCP correlation id per call); "requests" are backend requests charged to the quota (the quota counters). What a telemetry store did not answer is empty and named in Telemetry. */
export interface GetGlobalMcpUsageOverviewResponse {
  /** First day of the window (yyyyMMdd, UTC). */
  dateFrom: string;
  /** Last day of the window (yyyyMMdd, UTC) — today. */
  dateTo: string;
  /** False when Global Admins and Global Readers are left out of every number. */
  includesPlatformAdmins: boolean;
  telemetry: McpUsageTelemetryStatus;
  /** The window's totals over the lists below, computed once for every consumer. */
  totals: McpUsageTotalsNode;
  /** One item per day of the window, oldest first. */
  daily: McpUsageDayItem[];
  /** Every tenant with MCP use in the window, most calls first. */
  tenants: McpUsageTenantItem[];
  /** Every tool called in the window, most calls first. */
  tools: McpUsageToolItem[];
  /** Refusals by the daily or monthly quota, one item per day, account and window, newest first. */
  quotaHits: McpUsageQuotaHitItem[];
  minuteLimits: McpUsageMinuteLimits;
}

/** Response of GET tenants/{tenantId}/graph-permissions/status: the client id of the app homed for the tenant, the transient flag, the granted Graph app roles and the per-feature verdict matrix. */
export interface GetGraphPermissionsStatusResponse {
  /** ClientId of the app registration that acts for this tenant (empty string when unresolved, never null). */
  clientId: string;
  /** True when the snapshot is not authoritative (token-acquire timeout / transient failure) — the UI renders "try again". */
  isTransient: boolean;
  grantedRoles: string[];
  features: GraphFeatureStatusItem[];
}

/** Response of GET vulnerability/ignored-software: the full ignore list. */
export interface GetIgnoredSoftwareResponse {
  items: IgnoredSoftwareItem[];
  total: number;
}

/** Response of GET config/latest-versions: the latest published agent + bootstrap script versions (null slots when the version blob could not be fetched). */
export interface GetLatestVersionsResponse {
  latestAgentVersion?: string;
  latestBootstrapScriptVersion?: string;
  latestAgentSha256?: string;
  fetchedAtUtc?: string;
  /** "cache" or "blob". */
  source: string;
}

/** Organization-wide MCP usage by user for ONE tenant — the caller's own (GetMcpOrganizationUsage) or the tenant a Global Admin / Global Reader names (GetGlobalMcpOrganizationUsage): every account of the tenant whose requests were charged to its organization budget (a member's reads into managed tenants included), plus the tenant's organization windows. Built from the tenant's organization counters. */
export interface GetMcpOrganizationUsageResponse {
  tenantId: string;
  /** Effective range start (yyyyMMdd). */
  dateFrom: string;
  /** Effective range end (yyyyMMdd, inclusive). */
  dateTo: string;
  users: McpOrganizationUsageItem[];
  /** The tenant's organization windows (plan, limits, today / this month) from the same counters. */
  quota: McpOrganizationQuotaNode;
  /** Requests charged to the tenant per day inside the range, oldest first; days without requests are absent. */
  daily: McpOrganizationDailyItem[];
}

/** Per-user MCP/API usage envelope (GetMcpUserUsage). Non-global callers only receive the records attributed to their own tenant; a foreign oid and an unknown oid are indistinguishable (both 200 with empty records). The MCP server paginates over the records key — its name is wire-critical. */
export interface GetMcpUserUsageResponse {
  userId: string;
  records: UserUsageRecord[];
}

/** Response of GET global/mcp-users: the effective MCP access policy name plus every whitelist row. */
export interface GetMcpUsersResponse {
  policy: string;
  users: McpUserEntry[];
}

/** Self-service MCP/API usage envelope (GetMyMcpUsage): the caller's own usage records plus resolved plan and quota state. The MCP server paginates over the records key — its name is wire-critical. */
export interface GetMyMcpUsageResponse {
  userId: string;
  /** Absent when the token carries no UPN claim. */
  upn?: string;
  /** Per-user plan override from the caller's own whitelist row; absent without one. */
  usagePlan?: string;
  /** Resolved effective plan (per-user override → tenant edition). */
  effectivePlan: string;
  quota: McpUsageQuotaNode;
  records: UserUsageRecord[];
}

/** Response of GET global/metrics/offboarded-tenants: every completed tenant offboarding, from the audit trail that outlives the tenant's data. Whether a tenant signed up again is not part of it: the caller tells that from the tenants that exist. Operator-only (Global Admin and Global Reader). */
export interface GetOffboardedTenantsResponse {
  /** One entry per offboarding, oldest first; a tenant that left twice has two. */
  offboardings: OffboardedTenantItem[];
}

/** Landing-page platform stats envelope (GetPlatformStats, unauthenticated). When no stats row has been computed yet, the zero shape is served: all counters 0 with TotalSignedUpTenants and LastUpdated absent. */
export interface GetPlatformStatsResponse {
  totalEnrollments: number;
  totalUsers: number;
  totalTenants: number;
  /** Absent on the not-yet-computed zero shape. */
  totalSignedUpTenants?: number;
  uniqueDeviceModels: number;
  totalEventsProcessed: number;
  successfulEnrollments: number;
  issuesDetected: number;
  /** Always absent today: the computed shape never sets it, the zero shape sets null. */
  lastUpdated?: string;
}

/** Response of GET preview/notification-email/{tenantId}. Empty string when no address is stored (never null — the site coalesces). */
export interface GetPreviewNotificationEmailResponse {
  email: string;
}

/** Response of GET preview/whitelist: every approved tenant (Global Admin only). */
export interface GetPreviewWhitelistResponse {
  tenants: PreviewWhitelistTenantEntry[];
}

/** Session ids where a rule produced a result within the window (GetRuleHitSessions) — powers the dashboard's ?ruleId= deep link. */
export interface GetRuleHitSessionsResponse {
  ruleId: string;
  days: number;
  sessionIds: string[];
  /** True when the result hit the hit-set cap (2000) — the list is a lower bound. */
  truncated: boolean;
}

/** Response of GET sessions/{sessionId}/analysis: persisted rule results plus severity counts over the still-open (unresolved) findings. */
export interface GetRuleResultsResponse {
  /** False when any rule result failed to persist during an on-demand reanalyze. */
  success: boolean;
  sessionId: string;
  /** All persisted results, including resolved findings (kept for audit). */
  results: RuleResult[];
  /** Count of open (unresolved) findings only. */
  totalIssues: number;
  criticalCount: number;
  highCount: number;
  warningCount: number;
  persistFailureCount: number;
  /** Rule ids that failed to persist during the reanalyze — the key is omitted entirely when there were no failures (the happy-path contract stays unchanged). */
  persistFailureRuleIds?: string[];
  /** Rule ids the reanalyze could not evaluate within its time limit (a regex timed out, or the run's budget ran out first); their previous results are kept. The key is omitted when every rule was evaluated. */
  stoppedRuleIds?: string[];
}

/** Response of POST tenants/{tenantId}/scripts/display-names: resolved Intune script display names keyed by the canonical ref string. Always 200, possibly partial — unresolved refs stay in the dictionary with a null VALUE (dictionary values are NOT subject to WhenWritingNull, so the key is emitted with an explicit JSON null). */
export interface GetScriptDisplayNamesResponse {
  /** Display name per canonical script ref ("Platform:{id}" / "Remediation:{id}"). IMPORTANT: dictionary KEYS do not run through the camelCase PropertyNamingPolicy (ApiJsonOptions sets no DictionaryKeyPolicy) — the ref strings are serialized verbatim, including the PascalCase type prefix. Pinned by GraphWireParityTests. */
  refs: Record<string, string | null>;
  /** Ref tokens from the request that failed to parse, or null when there were none — the key is omitted when null (the empty-body and empty-refs early-exit sites never wrote this key at all; they leave it null). */
  malformed?: string[];
  /** True when the lookup ran into one of its time limits before every ref had an answer, so asking again can return more names. Null otherwise — the key is omitted. A failed Graph call does not set it. */
  timedOut?: boolean;
}

/** Response of GET sessions/{sessionId}/annotations: the annotation lanes visible to the caller plus the server-computed list of lanes the caller may write. */
export interface GetSessionAnnotationsResponse {
  success: boolean;
  sessionId: string;
  tenantId: string;
  annotations: SessionAnnotationItem[];
  /** Lanes the caller is allowed to write — the web renders lanes writable exactly when this list says so. */
  writableLanes: string[];
}

/** Dry-run cascade-delete preview envelope (GetSessionDeletePreview, mode=summary). */
export interface GetSessionDeletePreviewResponse {
  success: boolean;
  /** Always "summary" — full/download modes bypass the JSON envelope. */
  mode: string;
  /** Operator hint when a cascade is already in flight; absent otherwise. */
  inFlightHint?: string;
  preflightCounts: Record<string, number>;
  /** Up to five sample row keys per table/step. */
  sampleKeys: Record<string, DeletionRowKeySample[]>;
  estimatedRowCount: number;
  /** -1 when the size estimation itself failed. */
  estimatedSnapshotBytes: number;
  builderDurationMs: number;
  schemaHash: string;
  manifestId: string;
}

/** Stored cascade-delete snapshot summary envelope (GetSessionDeletionManifest, mode=summary). */
export interface GetSessionDeletionManifestResponse {
  success: boolean;
  /** Always "summary" — full/download modes bypass the JSON envelope. */
  mode: string;
  /** Always "stored" (vs the delete-preview's freshly built manifest). */
  source: string;
  manifestId: string;
  schemaHash: string;
  snapshotSha256: string;
  estimatedRowCount: number;
  estimatedSnapshotBytes: number;
  preflightCounts: Record<string, number>;
  /** Up to five sample row keys per table/step. */
  sampleKeys: Record<string, DeletionRowKeySample[]>;
  /** Absent while no progress blob exists yet (Preparing phase) or it could not be read. */
  progress?: SessionDeletionProgressWire;
}

/** Cross-tenant listing of sessions in a cascade-deletion state (GetSessionDeletionsList). */
export interface GetSessionDeletionsListResponse {
  success: boolean;
  state: string;
  /** Echo of the request filter; absent unless the caller passed it. */
  strandedSinceMinutes?: number;
  count: number;
  sessions: SessionDeletionListItem[];
}

/** GET /api/sessions/{sessionId}/diagnosis — the session's verdict in one object: what happened (Outcome), why (Cause) and the evidence behind it. Built on demand from the session row and its events, never from rule confidence; analyze findings stay a separate list. */
export interface GetSessionDiagnosisResponse {
  success: boolean;
  sessionId: string;
  headline: DiagnosisHeadline;
}

/** Session events envelope (GetSessionEvents, paginated and unpaginated paths). Events carries full EnrollmentEvent items, or dictionary projections of them when the caller passed a fields= subset. */
export interface GetSessionEventsResponse {
  success: boolean;
  sessionId: string;
  count: number;
  events: Partial<EnrollmentEvent>[];
  /** Absent on the unpaginated path and when there is no further page. */
  nextLink?: string;
  /** True when the server ended this filtered page early because its scan budget was spent before pageSize matching events were found. Nothing is lost: every match up to the cursor is on this page and NextLink resumes exactly where the scan stopped. Absent on a page that filled or drained normally, and on unfiltered pages. */
  partial?: boolean;
}

/** Single-session detail envelope (GetSession). */
export interface GetSessionResponse {
  success: boolean;
  session: SessionSummary;
  /** Platform-role callers only: true when the session's tenant withdrew detection-improvement analysis, so this read serves that tenant's support case only. Absent for every other caller and tenant. */
  tenantDetectionImprovementOptOut?: boolean;
  /** The session's peer benchmark group (PeerBenchmarkGroups), for the comparison hint on the session page. Absent for a virtual machine and when the caller does not see the peer benchmark. */
  peerBenchmarkGroup?: string;
}

/** Per-session time-attribution envelope (GetSessionTimeAttribution). A missing breakdown is a NORMAL outcome (pre-feature session, non-terminal, Incomplete — no wall clock). */
export interface GetSessionTimeAttributionResponse {
  success: boolean;
  /** Absent when no breakdown row exists — the UI simply omits the lane. */
  breakdown?: SessionTimeBreakdown;
}

/** Response of GET global/metrics/tenant-activity: how every signed-up tenant used the product in the last N full UTC days, against the N days before. Built from the daily usage rows (written once per day at the first maintenance run after midnight UTC), the per-tenant counters and the portal sign-in history. Operator-only (Global Admin and Global Reader). */
export interface GetTenantActivityResponse {
  windowDays: number;
  /** Inclusive window start ("yyyy-MM-dd", UTC). */
  windowStart: string;
  /** Inclusive window end ("yyyy-MM-dd", UTC): the last day the daily usage rows cover — yesterday, or the day before while yesterday is not aggregated yet. Today is never in the window. */
  usageDaysThrough: string;
  /** Inclusive start of the previous window of the same length ("yyyy-MM-dd"). */
  previousWindowStart: string;
  /** First day the daily usage rows reach ("yyyy-MM-dd", 180 days back); a first day with sessions before it is unknown. */
  rowsFrom: string;
  /** False when the portal sign-in history could not be read; every portal figure is then absent. */
  portalActivityAvailable: boolean;
  totals: TenantActivityTotals;
  /** One entry per window day, oldest first, days without enrollments included. */
  daily: TenantActivityDailyItem[];
  /** Every signed-up tenant: most enrollments in the window first, then most enrollments since signup. */
  tenants: TenantActivityTenantItem[];
}

/** Response of GET config/fields-schema: the machine-readable tenant-config field schema for the MCP write surface. */
export interface GetTenantConfigFieldsSchemaResponse {
  count: number;
  writableCount: number;
  fields: TenantConfigFieldSchema[];
}

/** Per-tenant deletion-manifest tree envelope (GetTenantDeletionManifests). */
export interface GetTenantDeletionManifestsResponse {
  success: boolean;
  tenantId: string;
  /** Echo of the optional sessionId filter; absent when not passed. */
  sessionFilter?: string;
  sessionCount: number;
  manifestCount: number;
  sessions: TenantDeletionManifestSessionNode[];
}

/** Response of GET global/metrics/tenant-device-endpoints: for every tenant, each backend address its devices reported to, when that last happened and when a device last arrived there because its preferred address did not work. Operator-only (Global Admin and Global Reader). */
export interface GetTenantDeviceEndpointsResponse {
  /** One entry per tenant and address. */
  endpoints: TenantDeviceEndpointItem[];
}

/** Tenants that have at least one deletion-manifest blob (GetTenantsWithDeletionManifests). */
export interface GetTenantsWithDeletionManifestsResponse {
  success: boolean;
  count: number;
  tenantIds: string[];
}

/** Response of GET vulnerability/unmatched-software: one page of the aggregated report. */
export interface GetUnmatchedSoftwareResponse {
  software: UnmatchedSoftwareItem[];
  /** Total distinct unmatched titles before paging. */
  total: number;
  skip: number;
  take: number;
}

/** Response of GET sessions/{sessionId}/vulnerability-report on the rescan paths and the no-stored-report path. (A stored-report hit streams the raw report JSON directly and bypasses this DTO.) */
export interface GetVulnerabilityReportResponse {
  success: boolean;
  sessionId: string;
  /** The freshly generated report, or null (key omitted) when there is none. */
  report?: Record<string, unknown>;
  /** True on the ?rescan=true paths; null (key omitted) on the plain read. */
  rescanned?: boolean;
  /** Human-readable outcome note on the no-inventory / no-findings rescan paths; null (key omitted) otherwise. */
  message?: string;
}

/** Response of GET vulnerability/sync-status: live KEV/MSRC/NVD/EPSS cache sizes, the persisted last-sync timestamps, and the in-memory last-run stats of this instance. */
export interface GetVulnerabilitySyncStatusResponse {
  kevCatalogEntries: number;
  /** Preformatted ISO-8601 timestamp from AdminConfiguration, or null (key omitted) when never synced. */
  kevLastSyncUtc?: string;
  msrcIndexedCves: number;
  msrcCoveredDocuments: number;
  msrcLastSyncUtc?: string;
  nvdCacheEntries: number;
  nvdCacheLastRefreshUtc?: string;
  nvdRefreshRunning: boolean;
  /** Last run on THIS instance (in-memory; null / key omitted after a cold start). */
  nvdLastRun?: NvdRefreshRunWire;
  epssLastSyncUtc?: string;
  epssRefreshRunning: boolean;
  /** Last run on THIS instance (in-memory; null / key omitted after a cold start). */
  epssLastRun?: EpssRefreshRunWire;
  /** Products in the stored NVD product dictionary, which program names are matched against; null (key omitted) while none was ever stored. Not the CVE cache: NvdCacheEntries counts the products CVE data is held for. */
  cpeDictionaryProducts?: number;
  /** When the stored dictionary was last replaced (ISO-8601); null (key omitted) while none was ever stored. */
  cpeDictionaryLastRefreshUtc?: string;
}

/** One Global Admin/Reader row on the wire. Deliberately NOT the storage entity: the ITableEntity keys (partitionKey/rowKey/eTag/timestamp) that the pre-2026-08-31 wire carried are storage internals and were dropped from the contract (no consumer read them). */
export interface GlobalAdminRow {
  /** User Principal Name (lowercase). */
  upn: string;
  isEnabled: boolean;
  addedDate: string;
  addedBy: string;
  /** "GlobalAdmin" or "GlobalReader" (legacy empty rows are normalized to GlobalAdmin). */
  role: string;
}

/** Global average benchmarks for geographic comparison. */
export interface GlobalAverages {
  avgDurationMinutes: number;
  medianDurationMinutes: number;
  avgMinutesPerApp: number;
  avgThroughputBytesPerSec: number;
  stdDevDurationMinutes: number;
  /** Global request-weighted average agent→backend API latency (ms); 0 = no data yet */
  avgApiLatencyMs: number;
  /** Global median of per-session average API latency (ms), robust against outliers; 0 = no data yet */
  medianApiLatencyMs: number;
  /** Global weighted average peer caching percentage */
  avgDoPercentPeerCaching: number;
  /** Total peer bytes across all locations with DO data */
  totalDoBytesFromPeers: number;
  /** Total HTTP bytes across all locations with DO data */
  totalDoBytesFromHttp: number;
}

/** One in-app notification (global pool or tenant-scoped; both endpoints share this DTO). A null Href key is omitted (WhenWritingNull). */
export interface GlobalNotificationDto {
  id: string;
  type: string;
  title: string;
  message: string;
  href?: string;
  createdAt: string;
}

/** Body of POST global/delegated-admins. */
export interface GrantDelegatedAdminRequest {
  upn: string;
  /** The MANAGED (target) tenant the UPN may read. */
  tenantId: string;
  role?: string | null;
  /** The grantee's HOME Entra tenant id (optional). Omitted, it is the tenant Microsoft Entra names for the UPN's domain; stated, it must be that tenant unless the object id is stated too. */
  homeTenantId?: string | null;
  /** The grantee's Entra object id (optional); without it the object id is pinned on their first sign-in, never taken from the sign-in history. */
  objectId?: string | null;
}

/** One feature row of the graph-permissions status matrix: the feature identifier, the granted verdict (null while the snapshot is transient) and the Graph application permissions the feature requires. */
export interface GraphFeatureStatusItem {
  name: string;
  /** Granted verdict, or null when the snapshot is transient (verdict unknown) — the key is omitted when null. */
  granted?: boolean;
  requiredPermissions: string[];
}

/** The window's signups by the UTC days from signup to their first day with sessions. */
export interface GrowthActivation {
  enrolled: number;
  succeeded: number;
  neverEnrolled: number;
  firstEnrollmentSameDay: number;
  firstEnrollmentNextDay: number;
  firstEnrollmentDays2To7: number;
  firstEnrollmentLater: number;
  /** Enrolled today for the first time; the daily usage row is written tomorrow. */
  firstEnrollmentPending: number;
  /** Enrolled, but no daily usage row since signup (beyond the rows' 180 days). */
  firstEnrollmentUnknown: number;
  /** Median UTC days to the first day with sessions; absent while no first day is known. */
  medianDaysToFirstEnrollment?: number;
}

/** Signups of one day or week bucket. */
export interface GrowthBucket {
  /** First UTC day of the bucket ("yyyy-MM-dd"). */
  start: string;
  count: number;
}

/** The signups of one Monday-anchored UTC week and how far they got. */
export interface GrowthCohortWeek {
  /** Monday of the week ("yyyy-MM-dd"); in the window's first week the window may start after it. */
  weekStart: string;
  signups: number;
  /** Registered at least one enrollment session. */
  enrolled: number;
  /** At least one session reached Succeeded. */
  succeeded: number;
  /** Had sessions in the last 7 days. */
  activeLast7Days: number;
  /** Median UTC days from signup to the first day with sessions; absent while no first day is known. */
  medianDaysToFirstEnrollment?: number;
}

/** Response of GET global/metrics/growth: the signups of the last N UTC days (today included), how far they got, and the activity of every tenant that exists today. A signup is a configuration row with a domain, dated by the row's insert time; offboarding deletes the row, so the figures are net. Operator-only. */
export interface GrowthMetricsResponse {
  windowDays: number;
  /** Inclusive window start ("yyyy-MM-dd", UTC). */
  windowStart: string;
  /** Inclusive window end ("yyyy-MM-dd", UTC, today). */
  windowEnd: string;
  /** IANA time zone of the hour and weekday counts. */
  timeZone: string;
  /** First day ("yyyy-MM-dd") whose signup times are exact; earlier rows carry their approval time and stay out of the hour and weekday counts. */
  exactSignupTimesFrom: string;
  /** Last day ("yyyy-MM-dd", yesterday) the daily usage rows cover; a first enrollment after it is pending. */
  usageDaysThrough: string;
  /** Tenants of excludeTenantIds (own and test tenants) left out of every figure; fewer than named means an id without a configuration row. */
  excludedTenants: number;
  signups: GrowthSignups;
  /** One entry per Monday-anchored UTC signup week of the window, oldest first. */
  cohorts: GrowthCohortWeek[];
  activation: GrowthActivation;
  allTenants: GrowthTenantSegments;
  plans: GrowthPlans;
  /** One row per signup of the window, oldest first; only with includeTenants=true. */
  tenants?: GrowthTenantRow[];
}

/** A day that stands out against the two weeks before it. */
export interface GrowthPeakDay {
  /** UTC day ("yyyy-MM-dd"). */
  day: string;
  count: number;
  /** Median signups per day of the 14 days before. */
  baselineMedian: number;
}

/** Tenants of one stored plan tier. */
export interface GrowthPlanCount {
  planTier: string;
  tenants: number;
}

/** Plan state of every tenant that exists today. */
export interface GrowthPlans {
  /** Tenants per stored plan tier, most first. */
  byPlanTier: GrowthPlanCount[];
  trialsStartedInWindow: number;
  /** Trials whose expiry lies in the future. */
  trialsActive: number;
  payingCustomers: number;
}

/** Signups of the window. */
export interface GrowthSignups {
  total: number;
  /** Signups of the window of the same length just before. */
  previousWindowTotal: number;
  /** "day" up to 90 days, "week" (Monday-anchored, clipped to the window) beyond. */
  bucketSize: string;
  /** Oldest first, empty buckets included. */
  buckets: GrowthBucket[];
  /** Days with at least 3 signups and at least twice the median of the 14 days before, oldest first. */
  peakDays: GrowthPeakDay[];
  /** 24 counts; the index is the hour of day in the response's time zone. */
  byHour: number[];
  /** 7 counts, Monday first, in the response's time zone. */
  byWeekday: number[];
}

/** One signup of the window: ids and dates only, no domain. */
export interface GrowthTenantRow {
  tenantId: string;
  onboardedAt: string;
  planTier: string;
  enrolled: boolean;
  succeeded: boolean;
  /** First UTC day with sessions since signup ("yyyy-MM-dd"); absent while pending or unknown. */
  firstEnrollmentDay?: string;
  /** Latest UTC day with sessions ("yyyy-MM-dd"; today when the counters moved today); absent without any. */
  lastActiveDay?: string;
}

/** Every tenant that exists today, whenever it signed up. */
export interface GrowthTenantSegments {
  tenants: number;
  /** No enrollment on record. The counters started on 2026-07-11 from the sessions kept then, so a tenant whose sessions had all aged out by that day counts here. */
  neverEnrolled: number;
  enrolled: number;
  /** Enrolled, but no session reached Succeeded. Rows from before 2026-09-18 may lack the success counter. */
  enrolledWithoutSuccess: number;
  /** Sessions in the last 7 days. */
  active7Days: number;
  /** Sessions in the last 30 days. */
  active30Days: number;
  /** Enrolled, but no sessions in the last 30 days. */
  dormant: number;
}

/** One manufacturer or model in the window. The lists rank by sessions: a device that was reset and enrolled again adds one session per enrollment but stays one device. */
export interface HardwareCount {
  name: string;
  /** Enrollment sessions in the window. */
  count: number;
  /** Distinct devices behind those sessions, told apart by serial number per tenant. A session without a usable serial number counts as its own device, so this never exceeds Count. */
  deviceCount: number;
  /** Share of all sessions in the window. */
  percentage: number;
}

export interface HardwareMetrics {
  topManufacturers: HardwareCount[];
  topModels: HardwareCount[];
}

/** One manufacturer+model bucket in the GetHardwareRejected aggregation. All values are self-reported by devices through the unauthenticated distress channel — UNVERIFIED. */
export interface HardwareRejectedItem {
  manufacturer: string;
  model: string;
  attemptCount: number;
  uniqueSerials: number;
  firstSeen: string;
  lastSeen: string;
  /** Up to five distinct serial numbers from the bucket. */
  sampleSerialNumbers: string[];
}

/** Success body of GET audit/hardware-rejected: hardware-whitelist rejections aggregated by manufacturer+model over the distress-report retention window. */
export interface HardwareRejectedResponse {
  success: boolean;
  aggregated: HardwareRejectedItem[];
  /** Count of raw HardwareNotAllowed distress reports before aggregation. */
  totalRawReports: number;
  dataQualityNotice: string;
}

/** One health check result inside GET health/detailed / health/mcp / health/ingest. Details is a heterogeneous per-check bag by design (endpoint URLs only for Global Admins); a null Details key is omitted (WhenWritingNull). */
export interface HealthCheck {
  name: string;
  description: string;
  /** One of: "healthy" (working), "warning" (degraded but reachable), "unhealthy" (failing), "unknown" (not determined), "warming" (health/mcp only — the scale-to-zero MCP container did not answer inside the probe budget and is still starting; the caller should re-check, and it must NOT be rated as a fault in any aggregate or overall banner). */
  status: string;
  message: string;
  details?: Record<string, unknown>;
}

/** Response of GET health: liveness probe plus the backend build identity. */
export interface HealthCheckResponse {
  status: string;
  service: string;
  timestamp: string;
  version: string;
  commitHash: string;
  buildUtc: string;
}

/** Response of GET global/identity-bindings: every admin identity binding. */
export interface IdentityBindingListResponse {
  bindings: AdminIdentityBinding[];
}

/** Body of PUT global/identity-bindings/{upn}: the home tenant (GUID, required) and object id (GUID, optional) a person is pinned to. */
export interface IdentityBindingRequest {
  homeTenantId?: string | null;
  objectId?: string | null;
}

/** Response of PUT global/identity-bindings/{upn}: the replaced binding. */
export interface IdentityBindingResponse {
  binding: AdminIdentityBinding;
}

/** Body of DELETE vulnerability/ignored-software. */
export interface IgnoreSoftwareDeleteRequest {
  softwareName: string;
  publisher?: string | null;
}

export interface IgnoreSoftwareItem {
  softwareName: string;
  publisher?: string;
  reason?: string;
  /** The vendor the unmatched entry is filed under; the publisher is used when it is missing. */
  normalizedVendor?: string;
}

/** Body of POST vulnerability/ignored-software. */
export interface IgnoreSoftwareRequest {
  items: IgnoreSoftwareItem[];
}

/** One entry of the persistent software ignore list. */
export interface IgnoredSoftwareItem {
  softwareName: string;
  publisher: string;
  reason: string;
  /** Preformatted ISO-8601 timestamp; empty when the row carries none. */
  ignoredAt: string;
}

/** Defines a regex pattern for IME log parsing. Delivered from backend via agent config endpoint. Allows updating patterns without agent rebuild when Microsoft changes IME log formats. */
export interface ImeLogPattern {
  /** Unique pattern identifier (e.g., "IME-ESP-PHASE") */
  patternId: string;
  /** Pattern category controlling when the pattern is active: - "always": Always active regardless of ESP phase - "currentPhase": Only active during the current ESP phase - "otherPhases": Only active during non-current ESP phases (for history/completed apps) */
  category: string;
  /** Regex pattern string to match against IME log message content. Supports named capture groups (e.g., (?<id>...)) which are passed to the action handler. Uses {GUID} as placeholder for the standard GUID capture pattern. */
  pattern: string;
  /** Action to perform when the pattern matches: - "setCurrentApp": Set the current app being processed (uses 'id' capture group) - "updateStateInstalled": Mark app as installed - "updateStateDownloading": Mark app as downloading (uses 'bytes'/'ofbytes' for progress) - "updateStateInstalling": Mark app as installing - "updateStateSkipped": Mark app as skipped/not applicable - "updateStateError": Mark app as errored - "updateStatePostponed": Mark app as postponed (e.g., timeout) - "espPhaseDetected": ESP phase transition detected (uses 'espPhase' capture group) - "imeStarted": IME agent started - "policiesDiscovered": App policies JSON discovered (uses 'policies' capture group) - "ignoreCompletedApp": Add current app to ignore list (already completed in prior phase) - "imeAgentVersion": IME version detected (uses 'agentVersion' capture group) - "espTrackStatus": ESP tracked install status update (uses 'from'/'to'/'id' capture groups) - "updateName": Update app name (uses 'id'/'name' capture groups) - "updateWin32AppState": Update from Win32 app state (uses 'id'/'state' capture groups) - "cancelStuckAndSetCurrent": Cancel stuck app and set new current (uses 'id' capture group) */
  action: string;
  /** Optional extra parameters for the action handler. Examples: - { "phase": "AccountSetup" } for espPhaseDetected to force a specific phase - { "useCurrentApp": "true" } to use CurrentPackageId instead of captured 'id' - { "checkTo": "true" } to check the 'to' capture group value before applying state */
  parameters: Record<string, string>;
  /** Whether this pattern is enabled. Allows disabling patterns without removing them. */
  enabled: boolean;
  /** Human-readable description of what this pattern detects and why. Not used by the agent — purely for documentation and UI display. */
  description: string;
  /** Whether this is a built-in pattern (shipped with the system). Built-in patterns cannot be deleted, only disabled. */
  isBuiltIn: boolean;
}

/** IME log pattern listing envelope (GetImeLogPatterns). */
export interface ImeLogPatternListResponse {
  success: boolean;
  patterns: ImeLogPattern[];
}

export interface ImePatternDriftAlert {
  version: string;
  patternId: string;
  /** Today's baseline version, not necessarily the one the flag was raised against. */
  baselineVersion: string;
  /** The pattern's hit rate on today's baseline version. */
  baselineRate: number;
  sessions: number;
  flaggedAt?: string;
}

export interface ImePatternHealthCatalog {
  /** github (last written by a GitHub reseed) or embedded (the deployed backend's catalog). */
  source: string;
  /** When that reseed ran; null when no reseed was ever stamped. */
  stampedAt?: string;
  /** Patterns in the global catalog. */
  patternCount: number;
}

export interface ImePatternHealthCell {
  version: string;
  patternId: string;
  sessions: number;
  sessionsWithHit: number;
  hits: number;
  rate: number;
  /** When drift was suspected for this cell; absent once the pattern matched there (the statistics keep the flag). */
  driftFlaggedAt?: string;
}

export interface ImePatternHealthPattern {
  patternId: string;
  category?: string;
  enabled: boolean;
  /** Hit rate on the baseline version; null without a baseline. */
  baselineRate?: number;
  /** True when the baseline rate is at or above the expected threshold. */
  expected: boolean;
}

/** Response of GET metrics/ime-pattern-health. */
export interface ImePatternHealthResponse {
  baselineVersion?: string;
  minBaselineSessions: number;
  expectedHitRate: number;
  minCandidateSessions: number;
  /** Where the shipped pattern list comes from — the seeded global catalog and the reseed that last wrote it. */
  catalog: ImePatternHealthCatalog;
  versions: ImePatternHealthVersion[];
  patterns: ImePatternHealthPattern[];
  cells: ImePatternHealthCell[];
  /** The open drift alerts: flagged cells that still have no hit. */
  alerts: ImePatternDriftAlert[];
  generatedAt: string;
}

export interface ImePatternHealthVersion {
  version: string;
  /** Sessions that delivered a histogram on this version (not the ImeVersionHistory session count). */
  sessions: number;
  firstSeenAt?: string;
  lastSeenAt?: string;
  /** Total sessions per ImeVersionHistory (includes sessions without a terminal run). */
  fleetSessions?: number;
}

/** A tracked IME version sighting. Permanent archive that survives data retention. */
export interface ImeVersionHistoryEntry {
  version: string;
  firstSeenAt: string;
  firstSeenSessionId: string;
  firstSeenTenantId: string;
  lastSeenAt: string;
  sessionCount: number;
  /** UTC time of the first sighting from a tenant OTHER than FirstSeenTenantId; null while only the first-seen tenant has reported the version. A version is shown to ordinary tenant members only once it is corroborated this way or its installer was archived with a matching ProductVersion — a single tenant's devices (the least trusted principal) cannot publish a version to every other tenant on their own. */
  corroboratedAt?: string;
  /** Outcome of the automatic installer archiving (ImeMsiArchiver): Archived, Queued (re-queued by a later sighting) or a Failed:* status; null for versions sighted before the feature existed or while the first archive job is still queued. Like the FirstSeen* identifiers, the archive fields are only serialized for Global Admin callers. */
  msiArchiveStatus?: string;
  /** UTC time of the last archive-status change (queue/attempt); drives the re-queue backoff. */
  msiArchiveUpdatedAt?: string;
  /** Blob path inside the ime-archive container, e.g. 1.104.102.0/IntuneWindowsAgent.msi. */
  msiArchiveBlobPath?: string;
  /** SHA-256 of the archived installer (hex, lowercase). */
  msiSha256?: string;
  /** Size of the archived installer in bytes. */
  msiBytes?: number;
  /** The URL the installer was downloaded from (CSP-reported or one of the distribution hosts). */
  msiSourceUrl?: string;
}

/** Redacted IME version row served to non-global callers of GET metrics/ime-versions: the platform-wide rollout facts without the first-seen tenant/session identifiers or the archive columns (see GetImeVersionHistoryFunction.BuildResponsePayload). */
export interface ImeVersionHistoryLeanEntry {
  version: string;
  firstSeenAt: string;
  lastSeenAt: string;
  sessionCount: number;
}

/** The build one device address reported about itself in its health body (inside GET health/ingest). */
export interface IngestEndpointBuild {
  /** Which address, whatever the card calls it: one of IngestEndpointKeys. A caller that picks an entry matches on this, never on Endpoint. */
  key: string;
  /** The app behind the address by its name in the build list, e.g. "Device endpoint". Not always the name of the address's row on the card. */
  endpoint: string;
  /** What the app does, for one whose name does not say it. Omitted (WhenWritingNull) otherwise. */
  note?: string;
  version: string;
  /** Omitted (WhenWritingNull) when the health body named none. */
  commitHash?: string;
  /** Omitted (WhenWritingNull) when the health body named none. */
  buildUtc?: string;
}

/** 2xx body of agent/telemetry. The agent reads only the control signals (DeviceBlocked, UnblockAt, DeviceKillSignal, AdminAction, Actions) from it; a 200 with DeviceBlocked = true deliberately carries Success = false. */
export interface IngestEventsResponse {
  success: boolean;
  eventsReceived: number;
  eventsProcessed: number;
  message: string;
  processedAt: string;
  /** Whether the request was rejected due to rate limiting */
  rateLimitExceeded: boolean;
  /** Rate limit details (only populated if RateLimitExceeded is true) */
  rateLimitInfo?: RateLimitInfo;
  /** Whether the device has been temporarily blocked by an admin */
  deviceBlocked: boolean;
  /** When the block expires (only populated if DeviceBlocked is true) */
  unblockAt?: string;
  /** Whether the device has been issued a remote kill signal (graceful self-destruct). The agent should execute its self-destruct routine and exit. */
  deviceKillSignal: boolean;
  /** Non-null when an admin has externally changed the session status. Values: "Succeeded", "Failed". Agent should treat as terminal signal and run cleanup. */
  adminAction?: string;
  /** Generic server→agent action channel. Null/empty when no actions are pending. Delivered at-least-once; agents must handle actions idempotently. Unknown action types should be logged and skipped (forward-compatibility). */
  actions?: ServerAction[];
}

/** Response of GET health/ingest: the addresses enrolling devices report to, probed from the app that answers this call. Builds holds one entry for each address that sent a health body, and is empty when none did. */
export interface IngestHealthCheckResponse {
  timestamp: string;
  check: HealthCheck;
  builds: IngestEndpointBuild[];
}

/** Response of GET auth/is-global-admin: whether the caller holds the Global Admin platform role, echoing the caller's UPN. */
export interface IsGlobalAdminResponse {
  isGlobalAdmin: boolean;
  /** Caller's UPN from the token, or null when the token carries no UPN claim — the key is omitted when null. */
  upn?: string;
}

/** A Kusto column header: name plus the store's scalar type name (string, long, real, datetime, dynamic, bool). */
export interface KqlColumn {
  name: string;
  type: string;
}

/** One Kusto result table: column headers once, then rows as positional cell arrays. */
export interface KqlTable {
  name: string;
  columns: KqlColumn[];
  /** Positional cells, one list per row, aligned with Columns. Cells are forwarded as the JSON the store produced (numbers stay numbers, customDimensions stays the JSON string App Insights emits, nulls stay null) — JsonElement is the honest "unknown" in the wire manifest. */
  rows: unknown[][];
}

/** Response of GET global/backups: every backupId in the critical-table-backups container, newest first. Serialized with SerializerOptions (the backup surface's own options), not the ApiJsonOptions pipeline. */
export interface ListBackupsResponse {
  backupIds: string[];
}

/** Success body of GET /api/global/raw/tables (ListRawTables): the queryable table names. */
export interface ListRawTablesResponse {
  count: number;
  tables: string[];
}

/** Response of GET config/{tenantId}/backups: the tenant's pre-write config snapshots, newest first. */
export interface ListTenantConfigBackupsResponse {
  tenantId: string;
  backups: TenantConfigBackupItem[];
}

/** Performance metrics for a single geographic location. */
export interface LocationMetrics {
  locationKey: string;
  country: string;
  region: string;
  city: string;
  loc: string;
  sessionCount: number;
  succeeded: number;
  failed: number;
  successRate: number;
  avgDurationMinutes: number;
  medianDurationMinutes: number;
  p95DurationMinutes: number;
  /** Average number of apps installed per session at this location */
  avgAppCount: number;
  /** Average minutes per app (AvgDurationMinutes / AvgAppCount) */
  minutesPerApp: number;
  /** Normalized score: 100 = global median, lower is better */
  appLoadScore: number;
  /** Average download throughput in bytes/sec at this location */
  avgThroughputBytesPerSec: number;
  totalDownloadBytes: number;
  /** Percentage difference from global avg duration (negative = faster) */
  durationVsGlobalPct: number;
  /** Percentage difference from global avg throughput (positive = faster) */
  throughputVsGlobalPct: number;
  /** Average agent→backend HTTP round-trip (ms) at this location, weighted per session by its request count. 0 when no session here carries latency data (pre-feature agents). A single corrupt session average (e.g. a request spanning a sleep/hibernate) can dominate this figure — use MedianApiLatencyMs as the display statistic. */
  avgApiLatencyMs: number;
  /** Median of the per-session average agent→backend round-trips (ms) at this location — robust against outlier sessions. 0 when no session here carries latency data. */
  medianApiLatencyMs: number;
  /** Sessions at this location that carry API-latency data */
  apiLatencySessionCount: number;
  /** Percentage difference from global median API latency (positive = slower/farther) */
  apiLatencyVsGlobalPct: number;
  isOutlier: boolean;
  /** "fast", "slow", or null */
  outlierDirection?: string;
  /** Sessions at this location that have DO telemetry data */
  doSessionCount: number;
  /** Weighted percentage of bytes from peers (0-100), computed from total peer/total DO bytes */
  avgDoPercentPeerCaching: number;
  /** Total bytes downloaded from all peer sources */
  totalDoBytesFromPeers: number;
  /** Total bytes downloaded from HTTP/CDN */
  totalDoBytesFromHttp: number;
  /** Bytes from LAN peers */
  totalDoBytesFromLanPeers: number;
  /** Bytes from group peers */
  totalDoBytesFromGroupPeers: number;
  /** Bytes from internet peers */
  totalDoBytesFromInternetPeers: number;
  /** Bytes from link-local peers (same subnet) */
  totalDoBytesFromLinkLocalPeers: number;
  /** Bytes served from a Microsoft Connected Cache (MCC) — separate from BytesFromPeers */
  totalDoBytesFromCacheServer: number;
}

/** Lean projection of LocationSessionRow used as the default drilldown row. Fields chosen to support the typical MCP triage flow (which session, when, where, how big a deal, was DO active). Built by GetGeographicLocationSessionsFunction.ToLeanRow. */
export interface LocationSessionLeanRow {
  sessionId: string;
  tenantId: string;
  serialNumber: string;
  deviceName: string;
  manufacturer: string;
  model: string;
  startedAt: string;
  /** Absent while the session has not completed. */
  completedAt?: string;
  status: SessionStatus;
  failureReason: string;
  /** Absent while the session carries no authoritative duration. */
  durationSeconds?: number;
  enrollmentType: string;
  geoCountry: string;
  geoCity: string;
  /** A Windows 365 Cloud PC: its location is the Azure region it runs in. */
  isCloudPc: boolean;
  totalAppCount: number;
  hasDoTelemetry: boolean;
  /** Weighted peer-caching percentage for this session (0-100, one decimal). */
  doPercentPeerCaching: number;
}

/** Session row returned by the geographic drilldown endpoint. Extends SessionSummary with per-session Delivery Optimization aggregates so the user can troubleshoot DO usage without leaving the drilldown view. */
export interface LocationSessionRow {
  /** True if any app in this session has DO telemetry (DoDownloadMode >= 0). */
  hasDoTelemetry: boolean;
  /** Number of apps in this session that have DO telemetry. */
  doAppCount: number;
  /** Total number of app install summaries recorded for this session. */
  totalAppCount: number;
  /** Weighted peer-caching percentage for this session (0-100). */
  doPercentPeerCaching: number;
  doBytesFromPeers: number;
  doBytesFromHttp: number;
  doTotalBytesDownloaded: number;
  doBytesFromLanPeers: number;
  doBytesFromGroupPeers: number;
  doBytesFromInternetPeers: number;
  doBytesFromLinkLocalPeers: number;
  doBytesFromCacheServer: number;
  sessionId: string;
  tenantId: string;
  serialNumber: string;
  deviceName: string;
  manufacturer: string;
  model: string;
  startedAt: string;
  completedAt?: string;
  currentPhase: number;
  currentPhaseDetail: string;
  status: SessionStatus;
  failureReason: string;
  failureSource: string;
  verdictPath?: string;
  priorStatus?: string;
  priorVerdictPath?: string;
  reconcileReason: string;
  espSoftFailure: boolean;
  completionSource: string;
  adminMarkedAction?: string;
  validatedBy: string;
  deviceEndpoint?: string;
  endpointFallbackReason?: string;
  autopilotGroupTag?: string;
  autopilotPurchaseOrderId?: string;
  autopilotDisplayName?: string;
  autopilotDeviceId?: string;
  autopilotUserAssigned?: boolean;
  eventCount: number;
  durationSeconds?: number;
  avgApiLatencyMs?: number;
  apiRequestCount?: number;
  connectionType?: string;
  enrollmentType: string;
  diagnosticsBlobName: string;
  diagnosticsBlobDestination?: string;
  lastEventAt?: string;
  lastIngestAt?: string;
  isPreProvisioned: boolean;
  resumedAt?: string;
  startedAtServer?: string;
  resumedAtServer?: string;
  completedAtServer?: string;
  stalledAt?: string;
  isHybridJoin: boolean;
  isSelfDeployingProfile: boolean;
  isCloudPc: boolean;
  osName: string;
  osBuild: string;
  osDisplayVersion: string;
  osEdition: string;
  osLanguage: string;
  isUserDriven: boolean;
  agentVersion: string;
  imeAgentVersion: string;
  geoCountry: string;
  geoRegion: string;
  geoCity: string;
  geoLoc: string;
  geoAsn: string;
  geoAsOrg: string;
  platformScriptCount: number;
  remediationScriptCount: number;
  rebootCount: number;
  excessiveEventsAlerted: boolean;
  blockedAt?: string;
  blockAction?: string;
  blockedUntil?: string;
  blockCause?: string;
  blockEventCount?: number;
  blockEventThreshold?: number;
  pendingActionsJson: string;
  pendingActionsQueuedAt?: string;
  failureSnapshotJson: string;
  deletionState: string;
  pendingDeletionManifestId?: string;
}

/** Per-line outcome row of one pattern test. */
export interface LogPatternLineResult {
  lineNumber: number;
  /** matched | no_match | parse_failed | regex_timeout */
  outcome: string;
  /** The named/numbered capture groups exactly as they would land in the emitted event's data (group "0" excluded, unsuccessful groups omitted). */
  groups?: Record<string, string>;
  matchedText?: string;
  /** cmtrace mode only: the parsed component/type/message the regex ran against. */
  component?: string;
  cmTraceType?: number;
  message?: string;
}

/** Aggregate outcome of one pattern test. Serialized camelCase to clients. */
export interface LogPatternTestResult {
  matchCount: number;
  parseFailureCount: number;
  timeoutCount: number;
  /** Set when the test ended before the last sample line was evaluated (EvaluationStopReasons): regex_timeout (the first line that hit the agent's 1 s match timeout ends the test) | time_budget (the whole test exceeded its time budget) | cancelled. Lines after the stop have no row; a note names them. Null when every line was evaluated. */
  stopReason?: string;
  readonly lines: LogPatternLineResult[];
  readonly notes: string[];
}

/** Body of POST global/raw/logs (operator log query). */
export interface LogQueryRequest {
  query: string;
  /** ISO-8601 duration; defaults to PT1H. */
  timespan?: string | null;
  /** One of !:LogQuerySources; defaults to backend. */
  source?: string | null;
  /** Wall-clock budget for the upstream call; clamped to 5..180, default 30. */
  budgetSeconds?: number | null;
}

/** One maintenance run as GET maintenance/tasks shows it. */
export interface MaintenanceRunInfo {
  runId: string;
  triggeredBy: string;
  /** The task names asked for, "all" for every task, "due" for a timer run. */
  requested: string[];
  startedAt: string;
  /** The task the run was on when it was last seen; null once it finished. */
  currentTask?: string;
  finishedAt?: string;
  /** The run has no finish although no run holds the lease: it stopped at CurrentTask (host restart, timeout). */
  interrupted: boolean;
}

/** One task of the maintenance catalog as GET maintenance/tasks shows it. */
export interface MaintenanceTaskInfo {
  /** MaintenanceTaskNames. */
  name: string;
  /** MaintenanceTaskGroups. */
  group: string;
  description: string;
  /** Hours between the timer's runs of the task (2 = every run); null = only on request. */
  periodHours?: number;
  /** The UTC hour the task's periods start at. */
  anchorHourUtc: number;
  /** A requested run may point the task at another day (POST maintenance/trigger, date). */
  acceptsDate: boolean;
  /** When the timer runs the task next; null for an on-request task. */
  nextDueAt?: string;
  /** Null when the task has not run since the catalog exists. */
  lastRun?: MaintenanceTaskLastRun;
  lastSucceededAt?: string;
  /** Runs in a row that ended failed or partial; 3 turn the run's report into an Error. */
  consecutiveFailures: number;
}

/** The last run of one maintenance task. */
export interface MaintenanceTaskLastRun {
  runId: string;
  triggeredBy: string;
  startedAt: string;
  durationMs: number;
  /** MaintenanceTaskOutcomes. */
  outcome: string;
  /** What the task counted, its element failures and its skip reason (at most 512 characters). */
  summary?: string;
  /** The exception of a failed task (at most 1,024 characters). */
  error?: string;
}

/** Response of GET maintenance/tasks (D-460): the maintenance catalog in run order with every task's cadence, next timer run and last run, and the state of the run as a whole. */
export interface MaintenanceTasksResponse {
  /** A run holds the maintenance lease right now. */
  runActive: boolean;
  /** The latest run, timer or requested; null before the first. */
  lastRun?: MaintenanceRunInfo;
  /** The latest requested run the lease turned away, while it is newer than LastRun. */
  lastSkipped?: MaintenanceRunInfo;
  tasks: MaintenanceTaskInfo[];
}

/** One managed tenant as the managing tenant sees it. */
export interface ManagedTenantItem {
  tenantId: string;
  domain?: string;
  /** self-service (joined by invitation, removable here) | operator (provisioned by platform operators). */
  source: string;
  sinceUtc?: string;
  removable: boolean;
}

/** Response of GET delegations/managed. */
export interface ManagedTenantListResponse {
  homeTenantId: string;
  slots: DelegatedSlotUsageResponse;
  tenants: ManagedTenantItem[];
}

/** One MCP client registration of a tenant as the portal lists it. */
export interface McpClientRegistrationItem {
  registrationId: string;
  /** The OAuth client id the registered client is configured with: amc_ + registration id. */
  clientId: string;
  name: string;
  redirectUri: string;
  createdBy: string;
  createdUtc: string;
}

/** Response of GET tenants/{tenantId}/mcp-client-registrations. */
export interface McpClientRegistrationListResponse {
  /** Whether the platform currently accepts client registrations (operator switch). */
  enabled: boolean;
  /** How many registrations a tenant may hold. */
  maxRegistrations: number;
  /** The MCP server URL the registered client connects to. */
  serverUrl: string;
  registrations: McpClientRegistrationItem[];
}

/** Response of the anonymous GET mcp/client-registrations/{registrationId} — the MCP server's OAuth proxy resolves a client id amc_<registrationId> through it. Carries nothing secret: the tenant id and the callback the registration binds the flow to. */
export interface McpClientRegistrationLookupResponse {
  registrationId: string;
  tenantId: string;
  redirectUri: string;
  name: string;
}

/** Response of GET health/mcp: the standalone MCP-server reachability probe. */
export interface McpHealthCheckResponse {
  timestamp: string;
  check: HealthCheck;
}

/** One day of the tenant's organization budget, nested in GetMcpOrganizationUsageResponse. */
export interface McpOrganizationDailyItem {
  /** yyyyMMdd. */
  date: string;
  requests: number;
}

/** The organization-wide windows of the tenant in GetMcpOrganizationUsageResponse: its tenant plan (tenant-wide override, else edition) with the limits (0 = unlimited; purchased-slot growth included) and the counters over every account charged to the tenant. The slot fields carry the breakdown and are absent when the tenant has no purchased delegation slot. */
export interface McpOrganizationQuotaNode {
  tenantPlan: string;
  dailyLimit: number;
  monthlyLimit: number;
  dailyUsed: number;
  monthlyUsed: number;
  /** Delegation slots bought beyond the edition's included ones; absent when zero. */
  purchasedDelegatedSlots?: number;
  /** Organization daily growth per purchased slot; absent when no slot was purchased. */
  slotDailyLimit?: number;
  slotMonthlyLimit?: number;
}

/** One account's share of the organization budget, nested in GetMcpOrganizationUsageResponse. */
export interface McpOrganizationUsageItem {
  userId: string;
  /** Absent for rows written before the UPN was recorded. */
  userPrincipalName?: string;
  requestsToday: number;
  requestsThisMonth: number;
  requestsInRange: number;
  /** Absent for rows written before the timestamp was recorded. */
  lastRequestAt?: string;
}

/** 429 body written by McpQuotaEnforcementMiddleware when the caller's own or their organization's MCP daily/monthly window is exhausted (both windows belong to the caller's HOME tenant — a delegated read never draws on a managed tenant). Carries the error-envelope prefix (error, code=QuotaExceeded, correlationId); quotaExceeded is the discriminator the MCP error handler keys on. */
export interface McpQuotaExceededResponse {
  /** The full quota message (whose window, which plan, when it resets). */
  error: string;
  code: string;
  correlationId: string;
  quotaExceeded: boolean;
  plan: string;
  /** Which window was exceeded ("daily"/"monthly") — always set on the blocked path. */
  scope?: string;
  /** Whose budget was exceeded: "user" (the caller's own plan) or "tenant" (the organization-wide windows). */
  level: string;
  /** Limit of the exceeded window. */
  limit: number;
  /** Used count of the exceeded window. */
  used: number;
  /** Reset time of the exceeded window, pre-formatted "yyyy-MM-ddTHH:mm:ssZ". */
  resetUtc: string;
}

/** One account (person or service principal) of a tenant in the overview. */
export interface McpUsageAccountItem {
  /** Entra object id; absent for an account known only from request telemetry (every request refused). */
  userId?: string;
  /** UPN, or app:<client-id> for a service principal. */
  principal: string;
  /** Role on its latest request (Admin, Operator, Viewer, DelegatedReader, GlobalReader, GlobalAdmin); absent without request telemetry. */
  role?: string;
  /** A Global Admin or Global Reader; listed only when platform admins are included. */
  isPlatformAdmin: boolean;
  /** The account's plan and windows as its next request meets them; absent without an object id. */
  quota?: McpUsageAccountQuotaNode;
  calls: number;
  requests: number;
  /** The day (yyyyMMdd) with the most charged requests in the window; absent without requests. */
  peakDay?: string;
  /** Charged requests on PeakDay; absent without requests. */
  peakDayRequests?: number;
  /** Days on which the account met a quota refusal of its own window. */
  quotaHits: number;
  /** The account's most called tools, at most three, most first. */
  topTools: McpUsageToolCallsItem[];
  /** Absent when neither the counters nor the telemetry carry a timestamp. */
  lastRequestAt?: string;
}

/** The account's own windows (0 = unlimited; purchased-slot growth included). */
export interface McpUsageAccountQuotaNode {
  /** The account's usage plan: its personal override, else the tenant plan. */
  plan: string;
  dailyLimit: number;
  monthlyLimit: number;
  dailyUsed: number;
  monthlyUsed: number;
}

/** One day of the overview trend. */
export interface McpUsageDayItem {
  /** yyyyMMdd. */
  date: string;
  calls: number;
  requests: number;
  /** Accounts with a call or a charged request that day. */
  accounts: number;
  /** The day's calls by the usage plan of the caller's tenant, most first. */
  callsByPlan: McpUsagePlanCallsItem[];
}

/** One account's busiest 60 seconds against both per-minute limits, and its refusals. */
export interface McpUsageMinuteItem {
  tenantId: string;
  principal: string;
  /** How close the account came to a per-minute limit, in whole percent: the higher of its call peak against the MCP server limit and its request peak against its backend limit (the list is ordered by it); 0 when neither limit is known. */
  sharePercent: number;
  /** Most tool calls the account started inside 60 seconds (measured in 10-second steps). */
  peakCalls: number;
  peakCallsAt?: string;
  /** Messages the MCP server refused because of its per-minute limit. */
  mcpRefused: number;
  mcpLastRefusedAt?: string;
  /** Most backend requests the account sent inside 60 seconds (measured in 10-second steps). */
  peakRequests: number;
  peakRequestsAt?: string;
  /** Backend requests per minute the account may send in its home tenant (override, else the default raised to the edition floor). */
  backendLimit: number;
  /** Requests the backend refused because of its per-minute limit. */
  backendRefused: number;
  backendLastRefusedAt?: string;
}

/** The two per-minute limits an MCP account meets and how close the accounts came to them. */
export interface McpUsageMinuteLimits {
  /** MCP messages per minute the MCP server admits per account, from its newest start line; absent until a server reported it. */
  mcpServerLimit?: number;
  /** Every account with request telemetry in the window, closest to a limit first. */
  accounts: McpUsageMinuteItem[];
}

/** Calls of one usage plan on one day. */
export interface McpUsagePlanCallsItem {
  plan: string;
  calls: number;
}

/** Quota refusals of one account (level user) or organization (level tenant) on one day and window. */
export interface McpUsageQuotaHitItem {
  /** yyyyMMdd. */
  date: string;
  tenantId: string;
  /** The refused account; absent when the request row carried no principal. */
  principal?: string;
  /** user (the account's window) or tenant (the organization's). */
  level: string;
  /** daily or monthly. */
  scope: string;
  plan: string;
  /** The window's limit; absent when the refusal line carried none. */
  limit?: number;
  /** The window's count at the first refusal of the day; absent when the refusal line carried none. */
  used?: number;
  refused: number;
  firstAt: string;
  lastAt: string;
}

/** Effective quota state nested in GetMyMcpUsageResponse: the caller's own windows and the organization-wide windows of their HOME tenant (shared by every member; 0 = unlimited). Every MCP request the caller makes — reads into managed tenants included — draws on these windows. The limits already contain the growth from purchased delegation slots; the slot fields let a client show the breakdown (base = limit − slots × slot value) and are absent when the tenant has no purchased slot. */
export interface McpUsageQuotaNode {
  dailyLimit: number;
  monthlyLimit: number;
  dailyUsed: number;
  monthlyUsed: number;
  resetUtc: string;
  tenantPlan: string;
  tenantDailyLimit: number;
  tenantMonthlyLimit: number;
  tenantDailyUsed: number;
  tenantMonthlyUsed: number;
  /** Delegation slots bought beyond the edition's included ones; absent when zero. */
  purchasedDelegatedSlots?: number;
  /** Per-user daily growth per purchased slot; absent when no slot was purchased. */
  slotDailyLimit?: number;
  slotMonthlyLimit?: number;
  /** Organization daily growth per purchased slot; absent when no slot was purchased. */
  slotTenantDailyLimit?: number;
  slotTenantMonthlyLimit?: number;
}

/** One backend route of a tool: method plus path with ids as {id}. */
export interface McpUsageRouteItem {
  route: string;
  requests: number;
}

/** Which telemetry store answered, nested in GetGlobalMcpUsageOverviewResponse. */
export interface McpUsageTelemetryStatus {
  /** The backend's request telemetry answered: calls, reach, routes, refusals and per-minute peaks are filled. */
  requestsAvailable: boolean;
  /** The MCP server's log answered: tool quality, MCP-only tools, the MCP limit and its refusals are filled. */
  mcpLogAvailable: boolean;
  /** First day (yyyyMMdd) the MCP log covers when that lies after the window start; absent when it covers the window. */
  mcpLogFrom?: string;
  /** True when a store cut a result (size cap, shard timeout), so its numbers are a lower bound; absent otherwise. */
  partial?: boolean;
}

/** One tenant of the overview with its organization windows and its accounts. */
export interface McpUsageTenantItem {
  tenantId: string;
  /** The tenant's domain from its configuration; absent when it has none or the configuration was unreadable. */
  domainName?: string;
  /** The organization windows (tenant plan, limits, today / this month) from the tenant's quota counters. */
  quota: McpOrganizationQuotaNode;
  calls: number;
  requests: number;
  /** Quota refusals of the tenant's accounts and of the organization window in the window. */
  quotaHits: number;
  /** Absent when no counter row carries a timestamp. */
  lastRequestAt?: string;
  /** Accounts with MCP use in the window, most calls first. */
  accounts: McpUsageAccountItem[];
}

/** Calls of one tool by one account. */
export interface McpUsageToolCallsItem {
  tool: string;
  calls: number;
}

/** One MCP tool in the overview ranking. */
export interface McpUsageToolItem {
  tool: string;
  calls: number;
  /** Accounts that called it; absent for a tool that never reaches the backend. */
  accounts?: number;
  /** Tenants whose accounts called it; absent for a tool that never reaches the backend. */
  tenants?: number;
  /** Backend requests one served call costs the quota on average; 0 for a tool that runs in the MCP server alone. */
  requestsPerCall: number;
  /** Share of calls (0–1) that ended as an error, soft errors included; absent without the MCP log. */
  errorRate?: number;
  /** 95th-percentile duration of a call; absent without the MCP log. */
  p95DurationMs?: number;
  /** Mean size of the answer in characters; absent without the MCP log. */
  avgResultChars?: number;
  /** Calls whose page exceeded the tool's size cap; absent without the MCP log. */
  overCapCalls?: number;
  /** The backend routes its calls requested, most requests first. */
  routes: McpUsageRouteItem[];
}

/** The overview's totals, nested in GetGlobalMcpUsageOverviewResponse. "Calls" are tool calls, "requests" are backend requests charged to the quota; an account is a person or a service principal of one tenant. */
export interface McpUsageTotalsNode {
  /** Tool calls in the window, MCP-only tools included; absent when the request telemetry did not answer. */
  calls?: number;
  /** Calls of tools that run in the MCP server alone (part of Calls, attributed to no account); absent without the MCP log. */
  mcpOnlyCalls?: number;
  /** Tools called in the window. */
  tools: number;
  requests: number;
  tenants: number;
  accounts: number;
  /** Accounts that are service principals (app:<client-id>). */
  servicePrincipals: number;
  /** Accounts with at least one quota refusal in the window (daily or monthly, own or organization window). */
  quotaHitAccounts: number;
  /** Accounts with at least one per-minute refusal in the window (MCP server or backend). */
  minuteRefusedAccounts: number;
  /** Accounts that met any limit in the window — the union of the two above. */
  limitAccounts: number;
}

export interface McpUserEntry {
  upn: string;
  isEnabled: boolean;
  addedAt: string;
  addedBy: string;
  usagePlan?: string;
}

/** Message-only acknowledgement: { "message": ... } — the 200 shape of the member, group, binding and MCP-user mutations (no success key: adding one would change the wire these sites have always written). */
export interface MessageResponse {
  message: string;
}

/** Per-tenant session-status tally envelope shared by MetricsSummary and MetricsSummaryGlobal. */
export interface MetricsSummaryResponse {
  success: boolean;
  summary: MetricsSummaryTenantItem[];
  windowDays: number;
}

/** One per-tenant status tally in MetricsSummaryResponse. WindowDays is repeated per item (envelope carries it too — historical wire shape, kept for parity). */
export interface MetricsSummaryTenantItem {
  tenantId: string;
  totalSessions: number;
  succeeded: number;
  failed: number;
  inProgress: number;
  pending: number;
  stalled: number;
  awaitingUser: number;
  incomplete: number;
  other: number;
  /** Failed over the TERMINAL outcomes only (Succeeded + Failed), percent rounded to one decimal; 0 without terminal sessions. */
  failureRate: number;
  windowDays: number;
}

/** Delivery status of one notification channel. */
export interface NotificationChannelHealthDto {
  channelId: string;
  status: NotificationChannelHealthStatus;
  /** Sends among the most recent outcomes kept (at most 20). */
  recentAttempts: number;
  /** Failed sends among RecentAttempts. */
  recentFailures: number;
  consecutiveFailures: number;
  lastAttemptUtc?: string;
  lastSuccessUtc?: string;
  lastFailureUtc?: string;
  /** First failure of the current run of consecutive failures. */
  failingSinceUtc?: string;
  lastStatusCode?: number;
  /** Short classified reason of the last failure, e.g. "HTTP 401 Unauthorized" (never a response body). */
  lastError?: string;
}

/** Response of GET config/{tenantId}/notification-channel-health AND GET global/config/ops-channel-health: the delivery status of every channel in the stored configuration (Push excluded — its health is per paired device), in channel order. */
export interface NotificationChannelHealthResponse {
  channels: NotificationChannelHealthDto[];
}

/** Delivery status of a notification channel, derived from its NotificationChannelHealth row. */
export type NotificationChannelHealthStatus = "Unknown" | "Ok" | "Degraded" | "Failing";

/** Shared response of GET global/notifications and GET notifications: the active (non-dismissed) notifications visible to the caller, newest first. */
export interface NotificationListResponse {
  success: boolean;
  notifications: GlobalNotificationDto[];
}

/** Outcome of the last NVD stale-cache refresh walk on THIS instance (in-memory). */
export interface NvdRefreshRunWire {
  stale: number;
  refreshed: number;
  failed: number;
  /** Stale entries left untouched because NVD opened its throttle cooldown mid-run. */
  skippedThrottled: number;
  /** Stale entries left untouched because NVD stopped answering or the walk ran out of time. */
  skippedUnavailable: number;
  error?: string;
  /** Preformatted ISO-8601 start timestamp. */
  startedUtc: string;
  /** Preformatted ISO-8601 finish timestamp, or null (key omitted) while still running. */
  finishedUtc?: string;
}

/** 202/200 response body for the offboarding endpoint. Fields point the caller at the History row so subsequent reporting / status polling can resolve back to the audit trail. EarliestProcessingAt drives the "data deletion starts in mm ss" countdown in the Web UI's drain-barrier state. */
export interface OffboardResponse {
  tenantId: string;
  status: string;
  historyPartitionKey: string;
  historyRowKey: string;
  message: string;
  /** UTC timestamp before which the worker MUST NOT start Phase 2. Drives the cache-drain-barrier countdown UI. Absent on the idempotent-Completed/Failed branches. */
  earliestProcessingAt?: string;
}

/** One completed offboarding. */
export interface OffboardedTenantItem {
  tenantId: string;
  /** The tenant's domain when it left; empty when its configuration held none. */
  domainName: string;
  /** When the offboarding was started (UTC). */
  offboardedAt: string;
  /** Sessions the tenant still had when it left. Sessions its retention had deleted before are not counted. */
  sessions: number;
  /** Whether the tenant ever enrolled a device; true with 0 sessions when all of them had aged out. */
  enrolled: boolean;
}

export interface OpsEventEntry {
  id: string;
  category: string;
  eventType: string;
  severity: string;
  tenantId?: string;
  userId?: string;
  message: string;
  details?: string;
  timestamp: string;
}

/** Response of GET global/ops-events, paged and non-paged: the non-paged variant leaves NextLink null so the key is absent, exactly like the old literal. */
export interface OpsEventListResponse {
  success: boolean;
  count: number;
  events: OpsEventEntry[];
  /** Absolute-path link to the next page, or null on the last page / non-paged variant — the key is omitted when null. */
  nextLink?: string;
}

/** One OOBE quality update behind an OsUpdate span (D-310) — the interval and what the evidence names. Annotation like RebootSpan; the partition itself is in Segments. */
export interface OsUpdateSpan {
  startUtc: string;
  endUtc: string;
  /** In-window seconds of the interval. */
  seconds: number;
  /** KB numbers of the packages that reached "Installed" in the interval ("KB5129195"), in order of first appearance; empty when none did or no package named one. */
  kbs: string[];
  /** KB numbers of the packages Windows serviced in the interval without reaching "Installed" (for example only staged before a failed download). */
  notInstalledKbs: string[];
  /** How the update ended — one of OsUpdateOutcomes; the latest outcome evidence in the interval decides. */
  outcome: string;
  /** Restarts that began inside the interval. */
  rebootCount: number;
}

export interface PairingDeviceDto {
  deviceId: string;
  label: string;
  platform: string;
  redeemedUtc: string;
}

/** GET push/pairings/{pairingId} — what the receiver has done with the code so far. */
export interface PairingStatusResponse {
  /** Pending · Redeemed (a device waits for confirmation) · Confirmed · Rejected · Expired. */
  status: string;
  /** The redeeming device, present from Redeemed on. */
  device?: PairingDeviceDto;
}

/** Body of PATCH global/config: { "fields": { <fieldName>: <value>, ... } } with at least one field, keyed by the AdminConfiguration wire name. Only the fields sent are written; values take the field's own JSON type. */
export interface PatchAdminConfigurationRequest {
  fields?: Record<string, unknown>;
}

/** Body of PATCH config/{tenantId}/fields: { "fields": { <fieldName>: <value>, ... }, "reason"?: "..." } with at least one field. Values take the field's own JSON type (TenantConfiguration). */
export interface PatchTenantConfigurationFieldsRequest {
  fields?: Record<string, unknown>;
  reason?: string | null;
}

/** Body of PATCH config/{tenantId}/plan. Presence matters: an absent key leaves the value unchanged, an explicit null clears the override (trial end, delegated-slot cap, MCP plan). The endpoint reads the keys by name from this type. */
export interface PatchTenantPlanRequest {
  /** community or pro. */
  planTier?: string | null;
  /** ISO-8601 UTC; null ends the trial. */
  trialExpiresUtc?: string | null;
  /** Non-negative; null clears the per-tenant override. */
  maxDelegatedTenants?: number | null;
  /** Usage-plan name; null clears the override. */
  mcpUsagePlan?: string | null;
  payingCustomer?: boolean | null;
}

/** One app next to the organizations that install it. */
export interface PeerBenchmarkAppComparison {
  /** The app's name as this organization's own enrollments report it. */
  appName: string;
  /** Median install time of the final attempt, seconds, next to the organizations that install the app. */
  installDuration: PeerBenchmarkMetric;
}

/** Where the time differs and what stands out, next to the other organizations of the group. */
export interface PeerBenchmarkDetails {
  /** Median seconds per segment; only segments with at least 10 other organizations. RealmJoin is compared only among organizations whose enrollments use it, the wait for RealmJoin never. */
  segments: PeerBenchmarkSegmentComparison[];
  /** Median number of ESP-blocking apps per enrollment. */
  blockingAppsPerEnrollment?: PeerBenchmarkMetric;
  /** Share of enrollments that installed a Windows quality update during OOBE, in percent. */
  osUpdateSharePct?: PeerBenchmarkMetric;
  /** Apps that at least 10 other organizations install in this group, matched by normalized name. */
  apps: PeerBenchmarkAppComparison[];
}

/** One compared group: the organization next to the other organizations of the same group. */
export interface PeerBenchmarkGroupResult {
  /** Group key (PeerBenchmarkGroups). */
  group: string;
  /** Fixed window of the group in days: 30 for Entra-joined user-driven and pre-provisioning, 60 for every other group. */
  windowDays: number;
  /** Succeeded enrollments an organization needs in the window to take part: 20 with a 30-day window, 10 with a 60-day window. */
  minEnrollments: number;
  ownSucceeded: number;
  ownFailed: number;
  /** Few organizations take part in this group so far, so the typical value can still shift as more join. How many is never sent: the count would tell how many organizations use the platform. */
  smallGroup: boolean;
  /** Median duration of succeeded enrollments in seconds, each without its wait for RealmJoin to begin; pre-provisioning without the pause between the technician and the user phase. */
  duration: PeerBenchmarkMetric;
  /** Succeeded / (Succeeded + Failed) in percent; incomplete enrollments do not count. */
  successRate: PeerBenchmarkMetric;
  /** Device journeys that finished on the first attempt, in percent. Absent when the organization has no finished journey in this group or fewer than 10 other organizations have one. */
  firstTimeRight?: PeerBenchmarkMetric;
  /** The organization's own durations of succeeded enrollments in this group: seconds at 5, 10, …, 95 % (19 values), so a page can place one enrollment among the organization's own enrollments. */
  ownDurationPercentiles: number[];
  /** The organization's own median per time-attribution segment; its own data, so every edition gets it. The two RealmJoin segments come from its enrollments with RealmJoin and appear only when at least MinEnrollments of them had it. */
  ownSegments: PeerBenchmarkOwnSegment[];
  /** Segments, standouts and apps next to the other organizations; only with DetailsIncluded. */
  details?: PeerBenchmarkDetails;
  /** The comparison month by month, oldest first, at most 12 points: up to 11 finished months, each as it stood at its end, then the current month as it stands now (SoFar). Only with DetailsIncluded; never part of the stored comparison. */
  months?: PeerBenchmarkMonth[];
}

/** One figure next to the same figure of the other organizations. Lower is better for durations, counts and the share with an OOBE update; higher is better for rates. */
export interface PeerBenchmarkMetric {
  /** The organization's own value. */
  own: number;
  /** Median of the other organizations' values: the typical organization. */
  typical: number;
  /** 25th percentile of the other organizations' values (one edge of the middle half). */
  p25: number;
  /** 75th percentile of the other organizations' values (the other edge of the middle half). */
  p75: number;
  /** Share of the other organizations, 0–100, whose value the own value beats; ties count half. In steps of PeerBenchmarkRules.PositionStepPct percent when that is above 1, so the size of the group cannot be read back from the steps: exactly 0 and 100 stay, a share between them stays at least one step away from both. */
  betterThanPct: number;
}

/** One group's comparison as it stood at the end of one month (UTC): the same windows, minimums and steps as the tiles, with the month's end as the day of the comparison. The other organizations' values are there whenever at least 10 of them are; the organization's own values only when it had enough enrollments of its own in the window and its data from then is still kept. */
export interface PeerBenchmarkMonth {
  /** The month, "yyyy-MM" (UTC). */
  month: string;
  /** The current month as it stands now, with the values of the tiles; every other month is final. */
  soFar: boolean;
  /** The organization's succeeded enrollments in the group's window at the month's end; absent without own values. */
  ownSucceeded?: number;
  /** Median duration of succeeded enrollments in seconds, each without its wait for RealmJoin to begin, as on the tile. */
  duration: PeerBenchmarkTrendMetric;
  /** Succeeded / (Succeeded + Failed) in percent; incomplete enrollments do not count. */
  successRate: PeerBenchmarkTrendMetric;
  /** Device journeys that finished on the first attempt, in percent. Absent when fewer than 10 other organizations have one; in the current month also when the organization has none, as on the tile. */
  firstTimeRight?: PeerBenchmarkTrendMetric;
}

/** A group the organization enrolls in that has no comparison. */
export interface PeerBenchmarkNotCompared {
  /** Group key (PeerBenchmarkGroups). */
  group: string;
  /** Reason (PeerBenchmarkNotComparedReasons); too few organizations wins when both apply. */
  reason: string;
  windowDays: number;
  minEnrollments: number;
  ownSucceeded: number;
}

/** The organization's own median of one time-attribution segment. */
export interface PeerBenchmarkOwnSegment {
  /** Segment key (TimeAttributionSegments). */
  segmentKey: string;
  medianSeconds: number;
}

/** Response of GET metrics/peer-benchmark: how the organization compares with the other organizations of each group it enrolls in. Computed once a day from per-organization figures; every value about other organizations combines at least 10 of them, and the organization itself is never part of its own comparison. */
export interface PeerBenchmarkResponse {
  success: boolean;
  /** When the daily run computed this organization's comparison; absent before the first run. */
  computedAtUtc?: string;
  /** The edition includes Details; false means the details are absent on every group. */
  detailsIncluded: boolean;
  /** Compared groups, own succeeded enrollments descending; the first one is the default selection. */
  groups: PeerBenchmarkGroupResult[];
  /** Groups the organization enrolled in within their window that have no comparison, with the reason. */
  notCompared: PeerBenchmarkNotCompared[];
  /** The organization's virtual-machine enrollments of the last 60 days, which no group includes; 0 with ViewOnly. */
  virtualMachineEnrollments: number;
  /** The organization is view only: its own figures include its virtual machines and every group covers the last 60 days with at least 10 succeeded enrollments, and it counts in no other organization's comparison. */
  viewOnly: boolean;
  /** The organization's data retention in days, 0 = never deleted; only with Months. Its own month values are deleted with its data; the other organizations' values stay 12 months. */
  retentionDays?: number;
}

/** One time-attribution segment next to the other organizations. */
export interface PeerBenchmarkSegmentComparison {
  /** Segment key (TimeAttributionSegments). */
  segmentKey: string;
  /** Median seconds in this segment per enrollment. */
  duration: PeerBenchmarkMetric;
}

/** One figure of a month next to the same figure of the other organizations, in the units of PeerBenchmarkMetric. Lower is better for durations, higher for rates. */
export interface PeerBenchmarkTrendMetric {
  /** The organization's own value; absent when it had too few enrollments of its own in the window or its data from that month is deleted. */
  own?: number;
  /** Median of the other organizations' values: the typical organization. */
  typical: number;
  /** 25th percentile of the other organizations' values (one edge of the middle half). */
  p25: number;
  /** 75th percentile of the other organizations' values (the other edge of the middle half). */
  p75: number;
  /** Share of the other organizations, 0–100, whose value the own value beats, in the steps of the tiles; absent with Own. */
  betterThanPct?: number;
}

/** Distribution of a per-session statistic across a version bucket. */
export interface PercentileStats {
  p50: number;
  p95: number;
  max: number;
  avg: number;
  sampleCount: number;
}

export interface PerformanceMetrics {
  avgDurationMinutes: number;
  medianDurationMinutes: number;
  p95DurationMinutes: number;
  p99DurationMinutes: number;
  /** Number of sessions contributing to the duration distribution (after the >0 filter). */
  sampleCount: number;
  /** Number of sessions whose raw duration exceeded the clamp ceiling and were capped before aggregation. A non-zero value flags stuck/non-terminal sessions skewing the window — the percentiles above are computed on the clamped values, not the runaway wall-clock duration. */
  clampedSessionCount: number;
}

/** Defines a usage plan tier with request limits: the per-USER windows every account on the plan gets, the organization-wide TENANT windows all members of a tenant on this plan share, and the per-SLOT growth of both — what every purchased delegation slot beyond the edition's included ones adds. Stored as JSON array in AdminConfiguration.PlanTierDefinitionsJson. 0 = unlimited for a window, 0 = no growth for a slot value; null (not set) = the edition's catalog value. */
export interface PlanTierDefinition {
  name: string;
  dailyRequestLimit: number;
  monthlyRequestLimit: number;
  description: string;
  /** Tenant-wide daily limit; null (not set) = the edition's catalog tenant limit, 0 = unlimited. */
  tenantDailyRequestLimit?: number;
  /** Tenant-wide monthly limit; null (not set) = the edition's catalog tenant limit, 0 = unlimited. */
  tenantMonthlyRequestLimit?: number;
  /** Per-user daily requests added per purchased delegation slot; null = catalog value, 0 = none. */
  slotDailyRequestLimit?: number;
  /** Per-user monthly requests added per purchased delegation slot; null = catalog value, 0 = none. */
  slotMonthlyRequestLimit?: number;
  /** Tenant-wide daily requests added per purchased delegation slot; null = catalog value, 0 = none. */
  slotTenantDailyRequestLimit?: number;
  /** Tenant-wide monthly requests added per purchased delegation slot; null = catalog value, 0 = none. */
  slotTenantMonthlyRequestLimit?: number;
}

/** Response of GET and PUT global/config/plan-tiers: the global usage-plan tier definitions plus the built-in catalog values every unset definition field falls back to. */
export interface PlanTierDefinitionsResponse {
  tiers: PlanTierDefinition[];
  /** One entry per edition (community, pro): the fallback for every blank definition field. */
  catalog: UsagePlanCatalogDefaults[];
}

/** Response of GET global/metrics/platform (GetGlobalPlatformMetrics). */
export interface PlatformAgentMetricsResponse {
  sessions: SessionAgentMetric[];
  deliveryLatency?: DeliveryLatencyMetrics;
  crashRate?: CrashRateMetrics;
  computedAt: string;
  computeDurationMs: number;
  fromCache: boolean;
  windowDays: number;
  sessionLimit: number;
  /** Sessions the scan actually covered in the window (before the has-snapshots filter that shapes Sessions). Callers must compare THIS against SessionLimit to decide whether the window was truncated — Sessions.Count understates truncation on fleets where many sessions emit no agent_metrics_snapshot. */
  sessionsScanned: number;
}

/** Pre-computed platform-wide statistics for the public landing page. Stored as a single row (PartitionKey: "global", RowKey: "current"). "Since release" counters: the maintenance run adds the growth of the per-tenant counters (TenantStats) since its previous run and never derives a total from live data — the scanned tables are retention-pruned. Only TotalSignedUpTenants is current-state (its source table is not retention-pruned). See MaintenanceService.BuildPlatformStatsRollup. */
export interface PlatformStats {
  /** Total enrollment sessions monitored since launch */
  totalEnrollments: number;
  /** Total unique users who logged in */
  totalUsers: number;
  /** Total unique tenants using the platform (have at least one session) */
  totalTenants: number;
  /** Total tenants signed up (have a tenant configuration entry) */
  totalSignedUpTenants: number;
  /** Total unique device models seen (manufacturer + model) */
  uniqueDeviceModels: number;
  /** Total events processed across all tenants */
  totalEventsProcessed: number;
  /** Total successful enrollments */
  successfulEnrollments: number;
  /** Total analysis issues detected */
  issuesDetected: number;
  /** When these stats were last fully recomputed */
  lastFullCompute: string;
  /** When these stats were last updated (including incremental) */
  lastUpdated: string;
}

/** Platform usage metrics response */
export interface PlatformUsageMetrics {
  /** Session metrics */
  sessions: SessionMetrics;
  /** Tenant metrics */
  tenants: TenantMetrics;
  /** User metrics (requires Entra ID authentication) */
  users: UserMetrics;
  /** Performance metrics */
  performance: PerformanceMetrics;
  /** Hardware metrics */
  hardware: HardwareMetrics;
  /** Sessions in the window by enrollment type, join type and Autopilot deployment mode */
  deploymentTypes: DeploymentTypeMetrics;
  /** App and script count metrics */
  appScripts: AppScriptMetrics;
  /** Platform statistics (cumulative since release) */
  platformStats?: PlatformStats;
  /** When these metrics were computed */
  computedAt: string;
  /** How long it took to compute (milliseconds) */
  computeDurationMs: number;
  /** Whether result is from cache */
  fromCache: boolean;
  /** Time window (in days) the metrics were computed over. */
  windowDays: number;
}

/** Acknowledgement of the preview-whitelist mutations (approve 201/200, revoke, save notification email, send welcome email): a message plus the echoed subject — each site sets only the keys its old anonymous body wrote (null keys vanish). */
export interface PreviewWhitelistActionResponse {
  message: string;
  tenantId?: string;
  /** Approve only: true when the tenant was already on the whitelist (idempotent success). */
  alreadyApproved?: boolean;
  email?: string;
  /** Save-notification-email only: whether the once-only welcome mail went out with this save. */
  welcomeEmailSent?: boolean;
}

/** One approved tenant on the wire. Deliberately NOT the storage entity: the pre-2026-08-31 wire carried synthetic PreviewWhitelistEntity rows whose only real datum was the tenant id in partitionKey (plus garbage defaults) — the contract is now just the id. */
export interface PreviewWhitelistTenantEntry {
  tenantId: string;
}

/** Distinct-CVE counts grouped by their highest remediation priority (act/attend/track). Rows written before priorities existed carry no band and are counted in none - the three add up to at most DistinctCves. act equals the KEV set by construction (CvePriority.Compute: KEV ⇒ act). */
export interface PriorityBreakdown {
  act: number;
  attend: number;
  track: number;
}

/** Response of GET /api/progress/sessions/{sessionId}/events — the session's event stream after the serial knowledge proof passed. */
export interface ProgressGetSessionEventsResponse {
  success: boolean;
  sessionId: string;
  count: number;
  events: EnrollmentEvent[];
}

/** Response of GET /api/progress/sessions/lookup — resolves at most ONE session from the serial/device-name search term (Progress Portal knowledge-proof lookup). */
export interface ProgressLookupSessionResponse {
  success: boolean;
  /** True when a session matched the search term. */
  found: boolean;
  /** The matched session; null (key omitted on the wire) when nothing matched. */
  session?: SessionSummary;
}

/** Response of GET /api/progress/tenant-status — whether the caller's own organization looks unused, so the Progress Portal can tell a member without a role whom to ask for access. */
export interface ProgressTenantStatusResponse {
  success: boolean;
  /** True when the organization holds no session and signed up more than 14 days ago. */
  unused: boolean;
  /** When the organization signed up; null (key omitted on the wire) when unknown. */
  signedUpAt?: string;
}

export interface PushDeviceDto {
  deviceId: string;
  label: string;
  platform: string;
  status: string;
  kid: string;
  pairedUtc: string;
  confirmedUtc?: string;
  lastDeliveredUtc?: string;
  lastOpenedUtc?: string;
  ownerUpn: string;
  /** True for the caller's own devices. */
  isOwn: boolean;
  /** "tenant": paired in this scope. "platform": a Global Administrator's platform device, listed in their home tenant because it receives this tenant's alerts without a second pairing (D-334); the tenant routes do not act on it — it is managed under the platform's device list. */
  scope: string;
}

/** GET push/devices · GET global/push/devices — own devices (everyone) plus every device of the scope (admins). */
export interface PushDeviceListResponse {
  devices: PushDeviceDto[];
}

/** GET/PUT push/device — the receiver's own view of its registration. */
export interface PushDeviceStatusResponse {
  deviceId: string;
  /** Pending · Active · Paused · Stale (a revoked device is gone: the token answers 401). */
  status: string;
  label: string;
  platform: string;
  kid: string;
  pairedUtc: string;
  confirmedUtc?: string;
  lastDeliveredUtc?: string;
  /** The owner's UPN — this is the owner's own device. */
  ownerUpn: string;
  /** Tenant display name, or "Platform operator" for the platform scope. */
  scopeName: string;
  /** The platform's current VAPID key id. Differs from Kid after a key rotation: the receiver then subscribes again with ActiveVapidPublicKey and PUTs the new subscription with this kid — no re-pairing. Empty while the channel is unconfigured. */
  activeKid: string;
  /** Uncompressed P-256 point, base64url, of the current key (what to subscribe with). */
  activeVapidPublicKey: string;
}

/** Error body of POST /api/global/raw/logs when the telemetry store rejected or failed the query (400 for a caller-side KQL error, 502 for store/grant failures): the envelope prefix plus the store's own error code, HTTP status and — capped — its full response, so nothing the CLI would print is lost. hint tells the caller how to fix the query. */
export interface QueryBackendLogsErrorResponse {
  error: string;
  code: string;
  correlationId: string;
  /** The store's error code (e.g. Kusto SyntaxError); absent when the store sent none. */
  upstreamCode?: string;
  /** The store's HTTP status. */
  statusCode: number;
  /** Which telemetry store answered (the request's source). */
  source: string;
  hint?: string;
  /** The store's response body, capped; absent when empty. */
  upstream?: string;
}

/** Success body of POST /api/global/raw/logs (QueryBackendLogs): the KQL result of one telemetry store in the Kusto REST shape (tables[].columns/rows), wrapped with the source it came from and the proxy's own observations. The table shape is kept verbatim so every consumer that parsed the raw App Insights body keeps working. */
export interface QueryBackendLogsResponse {
  success: boolean;
  /** The store the query ran against — one of LogQuerySources.All. */
  source: string;
  /** ISO 8601 duration the query was bounded to (echo of the request, defaulted). */
  timespan: string;
  /** Server-side budget the upstream call ran under (clamped request value). */
  budgetSeconds: number;
  /** Wall-clock time of the upstream call. */
  elapsedMs: number;
  /** True when the store answered 200 but flagged the result as incomplete (Kusto PartialError: result-size cap, shard timeout). Absent on a complete result — never silent, because a truncated aggregate reads like a smaller number. */
  partial?: boolean;
  /** The store's own explanation when Partial is true. */
  partialReason?: string;
  tables: KqlTable[];
}

/** Success body of GET /api/raw/events and /api/global/raw/events (QueryRawEvents / QueryRawEventsGlobal): raw event rows, PascalCase-verbatim stored columns. */
export interface QueryRawEventsResponse {
  /** Null on the global scope when no tenantId filter was given (cross-tenant query). */
  tenantId?: string;
  count: number;
  events: (Record<string, unknown>)[];
  /** Absent on the last page. */
  nextLink?: string;
  /** True when the server ended this page early because its scan budget was spent before pageSize index rows were walked. Nothing is lost: every event up to the cursor is on this page and NextLink resumes exactly after the last fully processed chunk. Absent on a page that filled or drained normally. */
  partial?: boolean;
}

/** Success body of GET /api/raw/sessions and /api/global/raw/sessions (QueryRawSessions / QueryRawSessionsGlobal): raw SessionsIndex rows, PascalCase-verbatim stored columns. */
export interface QueryRawSessionsResponse {
  /** Null on the global scope when no tenantId filter was given (cross-tenant query). */
  tenantId?: string;
  count: number;
  sessions: (Record<string, unknown>)[];
  /** Absent on the last page. */
  nextLink?: string;
  /** True when the server ended this page early because its scan budget was spent before pageSize matches were found. Nothing is lost: every match up to the cursor is on this page and NextLink resumes exactly where the scan stopped. Absent on a page that filled or drained normally. */
  partial?: boolean;
}

/** Success body of GET /api/global/raw/tables/{tableName} (QueryRawTable): raw table rows, PascalCase-verbatim stored columns. */
export interface QueryRawTableResponse {
  table: string;
  count: number;
  entities: (Record<string, unknown>)[];
  /** Absent on the last page. */
  nextLink?: string;
}

/** Request to ingest events (batched) */
export interface QueueSessionActionRequest {
  /** One of ServerActionTypes. */
  type: string;
  /** Optional operator note; defaults to "Manual action queued by {user}". */
  reason?: string | null;
  /** Action-specific parameters, see Params. */
  params?: Record<string, string>;
}

/** Server-action queue acknowledgement (QueueSessionAction, 202 Accepted). */
export interface QueueSessionActionResponse {
  success: boolean;
  message: string;
  /** Server-stamped enqueue time (UTC). */
  queuedAt: string;
}

/** Lightweight result for the global quick-search typeahead. */
export interface QuickSearchResult {
  sessionId: string;
  serialNumber: string;
  deviceName: string;
  status: SessionStatus;
  startedAt: string;
  /** Which field matched the query: "sessionId", "serialNumber", or "deviceName". */
  matchedField: string;
}

/** Typeahead quick-search envelope (QuickSearchSessions). */
export interface QuickSearchSessionsResponse {
  success: boolean;
  count: number;
  results: QuickSearchResult[];
}

/** Rate limit information for UI display */
export interface RateLimitInfo {
  /** Number of requests in current window */
  requestsInWindow: number;
  /** Maximum allowed requests */
  maxRequests: number;
  /** Window duration in seconds */
  windowDurationSeconds: number;
  /** Seconds to wait before retrying */
  retryAfterSeconds: number;
}

/** RealmJoin in one session (v6, D-512): what the WaitingForRealmJoin and RealmJoin spans hold and how RealmJoin ended. Annotation like OsUpdateSpan; the partition itself is in Segments. */
export interface RealmJoinAttribution {
  /** How RealmJoin ended — one of RealmJoinOutcomes. */
  outcome: string;
  /** Seconds of the WaitingForRealmJoin spans; 0 without a wait. */
  waitSeconds: number;
  /** Seconds of the RealmJoin spans; 0 when RealmJoin was done before everything else or never began. */
  runSeconds: number;
  /** When the agent first found RealmJoin on the device. */
  detectedUtc?: string;
  /** When everything else was done and only RealmJoin kept the enrollment open; null when the agent never reported that moment (RealmJoin was done first, ended first, or the agent predates the report) — the partition is then the phase partition unchanged. */
  everythingElseDoneUtc?: string;
  /** RealmJoin's first deployment phase of 100 or above; null when it never began. */
  startedUtc?: string;
  /** RealmJoin's end (phase 110, the aborted first deployment, or the timeout); null when the session ended first. */
  endedUtc?: string;
  /** Packages RealmJoin reported finished (installed or failed), each scope and package once. */
  completedPackages: number;
}

/** One observed reboot outage: the gap between the last pre-reboot event and the first post-reboot event, located via the lastBootUtc payload (audit Q7: the system_reboot_detected event itself is detection-time-stamped by the NEXT agent run and is never used as the reboot moment). */
export interface RebootSpan {
  startUtc: string;
  endUtc: string;
  seconds: number;
  /** Segment the reboot started in (TimeAttributionSegments key, or "unattributed" when it began in an unattributed hole). */
  segmentKey: string;
}

/** Run report of the legacy-session reclassification job (POST maintenance/reclassify-legacy). */
export interface ReclassificationResult {
  mode: string;
  dryRun: boolean;
  tenantsExamined: number;
  sessionsExamined: number;
  wouldChange: number;
  changed: number;
  toSucceeded: number;
  toIncomplete: number;
  keptFailed: number;
  skipped: number;
  errors: number;
  /** True when the maxSessions cap stopped the run before the backlog was exhausted — re-run to continue. */
  capReached: boolean;
  readonly samples: ReclassificationSample[];
}

export interface ReclassificationSample {
  tenantId: string;
  sessionId: string;
  oldStatus: string;
  newStatus: string;
  reason: string;
}

/** Response of POST maintenance/reclassify-legacy: the reclassification run report plus trigger attribution. See BackfillJobRunResponse for the shared key layout. */
export interface ReclassifyJobRunResponse {
  success: boolean;
  result: ReclassificationResult;
  triggeredBy: string;
  triggeredAt: string;
}

/** POST push/pair — the receiver hands over its subscription; the device is created Pending. */
export interface RedeemPairRequest {
  code: string;
  kid: string;
  endpoint: string;
  p256dh: string;
  auth: string;
  label?: string | null;
  platform?: string | null;
  appVersion?: string | null;
}

export interface RedeemPairResponse {
  /** "{scope}.{deviceId}.{secret}" — the receiver's only credential; header X-Push-Device-Token. */
  deviceToken: string;
  deviceId: string;
  /** Always Pending here; the PC confirms. */
  status: string;
  /** Suggested interval for the receiver's status poll while Pending. */
  pollSeconds: number;
}

/** Request to register a new session */
export interface RegisterSessionRequest {
  registration: SessionRegistration;
}

/** Response from session registration. Also the body of the 403 (session owner mismatch) and 409/410 refusals — the agent reads ErrorCode from it, so the error envelope is NOT used on this route. */
export interface RegisterSessionResponse {
  sessionId: string;
  success: boolean;
  message: string;
  registeredAt: string;
  /** Non-null when the session was already marked as terminal by an admin before agent restart. Values: "Succeeded", "Failed". Agent should run cleanup instead of starting monitoring. */
  adminAction?: string;
  /** Which validator accepted this device. The agent only logs it and forwards it on the SessionStarted signal; its enrollment flow comes from its own registry detection. */
  validatedBy: ValidatorType;
  /** Machine-readable reason on a failure response (see AgentErrorCodes). Null on success and on failures that carry no agent-actionable code. */
  errorCode?: string;
}

/** A link to related documentation */
export interface RelatedDoc {
  /** Display title for the link */
  title: string;
  /** URL to the documentation */
  url: string;
}

export interface ReleaseDelegatedSlotHoldRequest {
  invitationId?: string | null;
  all: boolean;
}

/** Response of POST global/delegated-slots/{tenantId}/release-hold: how many holds ended now. */
export interface ReleaseDelegatedSlotHoldResponse {
  homeTenantId: string;
  released: number;
}

/** A remediation step with title and sub-steps */
export interface RemediationStep {
  /** Title of the remediation approach */
  title: string;
  /** Ordered steps to execute */
  steps: string[];
}

export interface RemoveManagedTenantRequest {
  tenantId: string;
}

/** PATCH push/devices/{deviceId} · PATCH global/push/devices/{deviceId} — rename (owner or scope admin); 204. */
export interface RenamePushDeviceRequest {
  label: string;
}

/** Response of POST rules/reseed-from-github: per-catalog reseed counters. */
export interface ReseedFromGitHubResponse {
  success: boolean;
  message: string;
  gather: ReseedRuleCountsNode;
  analyze: ReseedRuleCountsNode;
  ime: ReseedTableCountsNode;
  cpeCommunityMappings: ReseedTableCountsNode;
  cpeSeedMappings: ReseedTableCountsNode;
  /** What the reseed changed on the software inventory rows; null (key omitted) when no CPE list was part of it. */
  cpeInventory?: ReseedInventoryNode;
  /** Why a CPE mapping list was refused; null (key omitted) when both were imported. A refused list leaves the mappings in service untouched, and Success is false. */
  cpeProblems?: string[];
}

/** Response of POST rules/ime-log-patterns/reseed (Global Admin only). */
export interface ReseedImeLogPatternsResponse {
  success: boolean;
  message: string;
  deleted: number;
  written: number;
}

/** Software inventory rows brought in line with the mappings after a reseed. */
export interface ReseedInventoryNode {
  rows: number;
  /** Rows that got a CPE or a different one. */
  set: number;
  /** Rows whose CPE was taken away because no mapping names them any more. */
  cleared: number;
  failed: number;
  /** Products in use without CVE data yet, noted for the next refresh. */
  productsNoted: number;
}

/** Reseed counters for a rule table with sunset handling (gather / analyze). */
export interface ReseedRuleCountsNode {
  deleted: number;
  written: number;
  /** Orphan per-tenant RuleState rows cleaned while sunsetting rules missing from the new catalog. */
  orphanStatesGcd: number;
  /** Sunset rules skipped on failure (retried on the next reseed). */
  sunsetSkipped: number;
}

/** Reseed counters for a plain delete-and-rewrite table (IME patterns, CPE mappings). */
export interface ReseedTableCountsNode {
  deleted: number;
  written: number;
}

export type RestoreRowCommitOutcome = "Inserted" | "Replaced";

/** Successful response body of mode=commit. Echoes the write outcome. */
export interface RestoreRowCommitResponse {
  backupId: string;
  tableName: string;
  partitionKey: string;
  rowKey: string;
  /** Inserted when the live row was absent, Replaced when it existed. */
  outcome: RestoreRowCommitOutcome;
}

export type RestoreRowDiffKind = "Added" | "Removed" | "Changed" | "Unchanged";

/** Operating mode for POST /api/global/backups/{backupId}/restore-row. Preview is a read-only diff; Commit is the conditional write under maintenance lease + ETag-CAS. */
export type RestoreRowMode = "Preview" | "Commit";

/** Response body of mode=preview. Contains the backup-row dump, the live row (or null), a per-property diff, the row-hash to echo on commit, and the live ETag (or null) to echo on commit. */
export interface RestoreRowPreviewResponse {
  backupId: string;
  tableName: string;
  partitionKey: string;
  rowKey: string;
  /** EDM-tagged property snapshot from the backup NDJSON line. Keys are case-faithful original Azure Table column names. */
  backupProperties: Record<string, RestoreRowPropertySnapshot>;
  /** EDM-tagged property snapshot of the live row, or null if the live row does not currently exist. */
  currentProperties?: Record<string, RestoreRowPropertySnapshot>;
  diff: RestoreRowPropertyDiff[];
  /** SHA-256 (hex, lowercase) of the raw NDJSON line bytes. Echo this on Commit. */
  rowSha256: string;
  /** Live-row ETag at preview time, or null if the live row did not exist. */
  currentETag?: string;
  /** True for tables whose IsEnabled column carries security semantics (AuthTablesFullRestoreForbidden). UI must render the warning banner. */
  isAuthTable: boolean;
}

/** Per-property diff entry — exactly one property name with a change kind. */
export interface RestoreRowPropertyDiff {
  name: string;
  kind: RestoreRowDiffKind;
  backup?: RestoreRowPropertySnapshot;
  current?: RestoreRowPropertySnapshot;
}

/** Single EDM-tagged property value carried over the wire. Matches the shape of DeletionPropValue but is a separate DTO so we can serialize JsonElement snapshots from both backup and live rows without leaking a Deletion-namespaced type. */
export interface RestoreRowPropertySnapshot {
  edmType: string;
  value: unknown;
}

/** Body of POST /api/global/backups/{backupId}/restore-row. PartitionKey + RowKey are carried in the body (never the URL) because Azure Tables permits /, +, % in PK/RK; URL-encoding them on the route would interact poorly with the Functions router. */
export interface RestoreRowRequest {
  tableName: string;
  partitionKey: string;
  rowKey: string;
  mode: RestoreRowMode;
  /** SHA-256 (hex, lowercase) of the raw NDJSON line bytes echoed from the matching Preview response. Required on Commit. The server re-computes the hash on the fresh NDJSON line and rejects with 409 on mismatch (tamper / blob churn after the preview). */
  ifSha256?: string | null;
  /** Live-row ETag echoed from the matching Preview response. null means "Preview saw no live row" → Commit uses AddEntity. A non-null value means "Preview saw a live row with this ETag" → Commit uses UpdateEntity(ifMatch=etag, Replace). Mismatch (412) or existence change → 409 CurrentRowChanged. */
  ifCurrentETag?: string | null;
}

/** Body of POST global/sessions/{sessionId}/restore. */
export interface RestoreSessionRequest {
  manifestId: string;
  dryRun: boolean;
  /** Optional: when the Sessions row is already gone (full-restore case after a completed cascade), there is no SessionsIndex entry to look up the tenant from — provide it explicitly. */
  tenantId?: string | null;
  /** Optional free-text justification, persisted into the deletion_restored audit row's reason detail. Trimmed and capped at 1024 chars by the endpoint. */
  reason?: string | null;
}

/** PUT push/device — a changed or re-created subscription (same device, same owner). */
export interface ResubscribeRequest {
  endpoint: string;
  p256dh: string;
  auth: string;
  kid: string;
}

/** Body of POST config/{tenantId}/revert. */
export interface RevertTenantConfigurationRequest {
  backupId?: string | null;
  includeProtectedFields: boolean;
  reason?: string | null;
}

/** Body of PATCH global/rule-submissions/{id}. */
export interface ReviewRuleSubmissionRequest {
  /** One of All. */
  decision: string;
  /** Shown to the submitter. Required for decline. */
  reviewComment?: string | null;
  willBeAdapted?: boolean | null;
  /** Reserved-namespace id the rule ships under. Required for approve. */
  publishedRuleId?: string | null;
}

/** Success body of PATCH global/rule-submissions/{id}. */
export interface ReviewRuleSubmissionResponse {
  success: boolean;
  message: string;
  submission: RuleSubmissionItem;
}

export interface RevokeTenantManagerRequest {
  homeTenantId: string;
}

/** A condition that is evaluated against the event stream */
export interface RuleCondition {
  /** Descriptive name for this signal (e.g., "proxy_407_error") */
  signal: string;
  /** Source of the signal: "event_type", "event_data", "event_data_array", "phase_duration", "event_count", "app_install_duration", "event_correlation", "clock_skew". Must stay in sync with DryRunAnalyzeRuleFunction.KnownSources and the RuleEngine switch. */
  source: string;
  /** For "clock_skew" only: which device-clock metric to evaluate — "clock_jump" (persistent step in the device's clock frame mid-session) or "sustained_offset" (whole session ran on a clock off by ≥ Value). Value is the threshold in seconds; Operator is limited to gt/gte on the magnitude. */
  skewMetric?: string;
  /** Event type to match on. For "event_type"/"event_data": the event type to match. For "event_correlation": the FIRST event type (Event A). */
  eventType: string;
  /** Data field to match on. For "event_data": field to check with Operator/Value. For "event_data_array": the ARRAY field to iterate (e.g. "artifacts"). For "event_correlation": optional filter field on Event B (the second event). Uses dot notation for nested fields (e.g., "data.errorCode"). */
  dataField: string;
  /** For "event_data_array" only: the sub-field on each array element to test with Operator/Value (e.g. "identity"). When empty, each element is treated as a scalar. The condition matches when ANY element satisfies the operator (e.g. one artifact whose identity does not match an allow-list regex). */
  itemField: string;
  /** Comparison operator: "equals", "not_equals", "contains", "not_contains", "regex", "not_regex", "gt", "lt", "gte", "lte", "exists", "not_exists", "count_gte", "count_per_group_gte", "in", "not_in". For "event_correlation": operator for the Event B filter (applied to DataField). Must stay in sync with DryRunAnalyzeRuleFunction.KnownOperators. */
  operator: string;
  /** Value to compare against. For "event_correlation": value for the Event B filter. */
  value: string;
  /** Whether this condition must match for the rule to fire If false, it only contributes to confidence scoring */
  required: boolean;
  /** Optional same-event value filter: only events whose FilterField satisfies FilterOperator/FilterValue are considered by the condition. For "event_count": applies before counting (both count_gte and count_per_group_gte), e.g. count only performance_snapshot events with memory_used_percent > 90. For "event_data"/"event_data_array": the filter and the main DataField/Operator test are evaluated on the SAME event instance — the only way to pin two fields of one event together, since separate conditions each scan all events independently (e.g. system_sleep_episode with durationSeconds >= 300 AND backfilled = false). */
  filterField: string;
  /** Operator for the same-event filter. Uses the same operators as the main Operator field. */
  filterOperator: string;
  /** Value for the same-event filter. */
  filterValue: string;
  /** The second event type to correlate with (Event B). Example: "app_install_failed" */
  correlateEventType: string;
  /** The data field to join on — must have the same value in both Event A and Event B. Example: "appId" means both events must share the same appId value. */
  joinField: string;
  /** Maximum time in seconds between Event A and Event B. Null or 0 means no time limit. */
  timeWindowSeconds?: number;
  /** Optional suppression: if an event of SuppressByEvent.EventType exists with the same SuppressByEvent.JoinField value as the matched event, the match is skipped (the "resolving" event suppresses the finding). Used to prevent rules from firing when a subsequent event resolved the issue. */
  suppressByEvent?: SuppressByEventConfig;
  /** Optional filter field on Event A (the first event). Combined with EventAFilterOperator and EventAFilterValue. */
  eventAFilterField: string;
  /** Operator for the Event A filter. Uses same operators as the main Operator field. */
  eventAFilterOperator: string;
  /** Value for the Event A filter. */
  eventAFilterValue: string;
}

/** Full diagnostic trace of one dry-run evaluation. Serialized camelCase to clients. */
export interface RuleDryRun {
  verdict: string;
  /** Number of events in the session the rule was evaluated against. */
  eventCount: number;
  readonly preconditions: RuleDryRunPrecondition[];
  readonly conditions: RuleDryRunCondition[];
  /** Empty unless all required conditions were met (mirrors the production path, which never reaches factor evaluation otherwise). */
  readonly confidenceFactors: RuleDryRunFactor[];
  baseConfidence: number;
  /** base + matched factor weights, capped at 100. Null when the evaluation ended before the confidence stage (precondition skip / required miss / nothing matched). */
  finalConfidence?: number;
  confidenceThreshold: number;
  /** True only for verdict "fired" AND the rule's effective MarkSessionAsFailed flag. The dry-run itself never touches the session. */
  wouldMarkSessionAsFailed: boolean;
  /** The evidence map exactly as the production path would persist it on a RuleResult — keys are condition signals (plus factor_* markers). Clients use it to preview {{token}} interpolation of explanation/remediation. Values are heterogeneous evidence objects by design. */
  matchedConditions?: Record<string, unknown>;
  /** Set with verdict "stopped": regex_timeout | time_budget | cancelled. The trace then holds only the entries evaluated before the stop. Null otherwise. */
  stopReason?: string;
  /** Set with verdict "stopped": which precondition or condition the evaluation stopped at, and what to change. */
  stopNote?: string;
}

export interface RuleDryRunCondition {
  signal: string;
  source: string;
  eventType?: string;
  required: boolean;
  matched: boolean;
  /** Matched: the evidence dictionary (eventId, timestamp, field, value, …). Not matched: the evaluator's reason string (e.g. "no matching events"). */
  evidence?: unknown;
  /** How many session events have this condition's eventType at all — the first thing an author checks when a condition unexpectedly doesn't match. Null when the condition has no eventType. */
  matchingEventCount?: number;
}

export interface RuleDryRunFactor {
  signal: string;
  condition: string;
  weight: number;
  matched: boolean;
}

export interface RuleDryRunPrecondition {
  source: string;
  eventType: string;
  dataField?: string;
  operator?: string;
  value?: string;
  passed: boolean;
}

/** One key fact of a finding. */
export interface RuleFact {
  /** Short label, for example "Install starts". */
  label: string;
  /** Template of the value, for example {{install_retry_loop.count}}. */
  value: string;
  /** How the value is shown (RuleFactFormats); text when absent. */
  format?: string;
}

/** A device-fact gate evaluated before a rule's conditions. Pure boolean filter — does not contribute to evidence or confidence. When any precondition on a rule fails, the rule is silently skipped (no result emitted). Currently only event_data source is supported. */
export interface RulePrecondition {
  /** Source of the fact. Currently only event_data. */
  source: string;
  /** Event type carrying the field to test (e.g., hardware_spec, os_info). */
  eventType: string;
  /** Data field to test (dot notation supported for nested fields). */
  dataField: string;
  /** Comparison operator. Same vocabulary as Operator minus the count_/correlation-specific operators. */
  operator: string;
  /** Value to compare against. Boolean values are stringified ("true"/"false"). */
  value: string;
  /** Optional human-readable note explaining the intent (e.g., "skip on virtual machines"). Not evaluated. */
  description?: string;
}

/** How a finding of an analyze rule is shown: its role, a one-line summary, what it is about and its key facts. Every string is a {{token}} template; like the explanation it is stored raw and resolved against the finding's evidence where it is rendered. A fact whose value was not recorded is left out. */
export interface RulePresentation {
  /** What the finding means for the session outcome (RulePresentationRoles). */
  role: string;
  /** One-line template for the finding row; the first sentence of the explanation stands in when a token was not recorded. */
  summary?: string;
  /** What the finding is about, so findings about the same app or policy group together. */
  subject?: RuleSubject;
  /** Key facts shown as label/value pairs, in order (at most six). */
  facts?: RuleFact[];
}

/** One ACTIVE rule-frequency regression (F3, insights spec §F3): an analyze rule whose 7-day hit rate rose ≥2× over its 28-day baseline with disjoint Wilson intervals. Persisted as the ruleregression|{ruleId} keyspace of the notification tracker table — the row IS the dedup (one bell per episode), the badge state (rules page) and the regressions[] payload (rule-stats response). Deleted when the rate re-arms (falls under 1.5× baseline or stops firing) or by the tracker's 30-day retention sweep (spec: retention cleanup re-arms). Numbers are refreshed on every radar pass while the episode stays active; FirstNotifiedAt never moves. */
export interface RuleRegressionAlert {
  tenantId: string;
  ruleId: string;
  ruleTitle: string;
  windowFireCount: number;
  windowSessionCount: number;
  baselineFireCount: number;
  baselineSessionCount: number;
  windowRatePct: number;
  baselineRatePct: number;
  /** Window rate ÷ baseline rate. Null when the baseline rate is 0 (a NEW signal has no finite lift — never invented). */
  lift?: number;
  /** Trailing 7-day window ("yyyy-MM-dd", inclusive) the current numbers describe. */
  windowStartDate: string;
  windowEndDate: string;
  /** Dimension concentration captured when the alert FIRST fired (stable story); null = no clear concentration. */
  dimension?: RuleRegressionDimension;
  /** When the episode first fired (bell + ops event moment). Never moves on refresh; drives the 30d retention re-arm. */
  firstNotifiedAt: string;
  /** Last radar pass that re-confirmed/refreshed this episode. */
  lastEvaluatedAt: string;
}

/** The dominant dimension value among a regression's hit sessions — CORRELATION only, and every consumer's wording must say so ("correlated — not necessarily causal", insights spec §F3 / truthfulness rule 6). Null on an alert means "no clear dimension concentration" — the radar never stretches for one. */
export interface RuleRegressionDimension {
  /** "osBuild", "model", "agentVersion" or "imeVersion". */
  dimension: string;
  value: string;
  /** Hit sessions carrying this value (gate: ≥5). */
  hitCount: number;
  hitSharePct: number;
  allSharePct: number;
  /** HitShare ÷ AllShare (gate: ≥2.0). */
  lift: number;
}

/** Result of an analyze rule evaluation against a session's events Stored in the RuleResults table and displayed in the session detail UI */
export interface RuleResult {
  /** Unique identifier for this result */
  resultId: string;
  /** Session this result belongs to */
  sessionId: string;
  /** Tenant this result belongs to */
  tenantId: string;
  /** The rule that produced this result */
  ruleId: string;
  /** Human-readable title of the rule */
  ruleTitle: string;
  /** Version of the rule that produced this result. Null on rows written before the field existed. */
  ruleVersion?: string;
  /** Severity level: "info", "warning", "high", "critical" */
  severity: string;
  /** Rule category: network, identity, enrollment, apps, esp, device */
  category: string;
  /** Confidence score (0-100) Higher = more confident this issue is the root cause */
  confidenceScore: number;
  /** Detailed explanation of the detected issue */
  explanation: string;
  /** Remediation steps for the detected issue */
  remediation: RemediationStep[];
  /** Links to relevant documentation */
  relatedDocs: RelatedDoc[];
  /** The rule's presentation (role, summary, subject, key facts) as raw templates, resolved against MatchedConditions where rendered. Rows stored without one get the current rule's presentation when read; null when the rule has none. */
  presentation?: RulePresentation;
  /** Evidence: which conditions matched and their values */
  matchedConditions: Record<string, unknown>;
  /** When this issue was detected */
  detectedAt: string;
  /** When this finding FIRST fired for the session (stable across interim refreshes and the terminal finalization pass). Null on legacy rows — treat DetectedAt as the anchor. */
  firstDetectedAt?: string;
  /** When the rule was last (re-)evaluated for this session. Null on legacy rows. */
  lastEvaluatedAt?: string;
  /** True while the finding comes from an interim run (whiteglove_sealed / on_event trigger) and has not yet been confirmed by the terminal finalization pass. UI renders these with a "preliminary" badge. */
  isInterim: boolean;
  /** Set when a later evaluation no longer fired the rule (the session healed). Resolved rows are kept for audit but excluded from issue counts and hidden by default. */
  resolvedAt?: string;
  /** Set once the finding's channel notification was sent. The notification dedupe anchors here (one notification per session+rule), decoupled from row existence so interim refreshes and the manual reanalyze rebuild can never re-arm a duplicate send. */
  notifiedAt?: string;
}

/** Echo of the effective date window ("yyyy-MM-dd"). */
export interface RuleStatsPeriod {
  start: string;
  end: string;
}

/** Response of GET metrics/rule-stats and GET global/metrics/rule-stats: per-rule firing aggregates over the requested window, the active rule-frequency regression episodes (tenant scope only — empty on the cross-tenant aggregate), and window totals. */
export interface RuleStatsResponse {
  rules: RuleStatsRuleAggregate[];
  regressions: RuleRegressionAlert[];
  summary: RuleStatsSummary;
}

/** One rule's aggregate across all dates in the window (fires descending). */
export interface RuleStatsRuleAggregate {
  ruleId: string;
  ruleType: string;
  ruleTitle: string;
  category: string;
  severity: string;
  fireCount: number;
  evaluationCount: number;
  sessionsEvaluated: number;
  /** Fires per evaluation as a percentage (one decimal); 0 with no evaluations. */
  hitRate: number;
  /** Average confidence score across fires (one decimal); 0 with no fires. */
  avgConfidenceScore: number;
  /** Per-day trend rows, oldest first (one row per stored date). */
  trend: RuleTrendPoint[];
}

/** Window totals of a rule-stats response. */
export interface RuleStatsSummary {
  totalEvaluations: number;
  totalFires: number;
  overallHitRate: number;
  /** Rule id with the most fires; absent when the window holds no rules. */
  topRuleByFireCount?: string;
  /** Distinct rule count — set on the global route only (the key is absent on the tenant route, preserving its historical shape). */
  uniqueRules?: number;
  period: RuleStatsPeriod;
}

/** What a finding is about. Findings with the same kind and resolved key are grouped. Key and name use qualified tokens of one signal ({{failed_app.appId}}, {{failed_app.appName}}) so both come from the same event. */
export interface RuleSubject {
  /** The kind of thing the key identifies (RuleSubjectKinds). */
  kind: string;
  /** Template of the grouping key. */
  key: string;
  /** Template of the display name; the key is shown when it is missing. */
  name?: string;
}

/** Success body of GET global/rule-submissions/{id}: the submission, the frozen rule typed by kind (exactly one of the two rule properties is set), live fire stats, the suggested reserved id and the repo file built from the assigned (or suggested) id. */
export interface RuleSubmissionDetailResponse {
  success: boolean;
  submission: RuleSubmissionItem;
  analyzeRule?: AnalyzeRule;
  gatherRule?: GatherRule;
  liveFireStats?: RuleSubmissionFireStats;
  suggestedPublishedRuleId?: string;
  repoFile?: RuleSubmissionRepoFile;
}

/** A pre-flight finding recorded at submit time. Errors block the submission and are never stored. */
export interface RuleSubmissionFinding {
  /** "error" | "warning" | "info". */
  level: string;
  message: string;
}

/** Fire telemetry of the submitted rule in the submitting tenant over the trailing window. */
export interface RuleSubmissionFireStats {
  days: number;
  fireCount: number;
  sessionsEvaluated: number;
  evaluationCount: number;
}

/** Wire shape of one submission (list rows, submit response, detail head). The frozen rule document is not part of it — the detail response carries it typed. */
export interface RuleSubmissionItem {
  submissionId: string;
  batchId: string;
  tenantId: string;
  ruleKind: string;
  sourceRuleId: string;
  title: string;
  category: string;
  comment?: string;
  submittedBy: string;
  submittedByName: string;
  contactEmail?: string;
  attributionMode: string;
  attributionName: string;
  submittedAt: string;
  /** One of All — the effective status, published included. */
  status: string;
  validationFindings: RuleSubmissionFinding[];
  sourceFireStats?: RuleSubmissionFireStats;
  reviewedBy?: string;
  reviewedAt?: string;
  reviewComment?: string;
  willBeAdapted: boolean;
  publishedRuleId?: string;
  derivedFromTemplateRuleId?: string;
}

/** One rule reference in a submit request; the server freezes the rule itself. */
export interface RuleSubmissionItemRef {
  /** One of All. */
  kind: string;
  ruleId: string;
}

/** Success body of GET rules/submissions and GET global/rule-submissions. */
export interface RuleSubmissionListResponse {
  success: boolean;
  count: number;
  submissions: RuleSubmissionItem[];
  /** Absolute-path link to the next page; null/absent on the last page and in non-paged responses. */
  nextLink?: string;
}

/** The repo-ready file for a submission: where it goes and what it contains. */
export interface RuleSubmissionRepoFile {
  /** Repository-relative path, e.g. rules/analyze/ANALYZE-NET-002.json. */
  path: string;
  content: string;
}

/** One day of a rule's trend ("yyyy-MM-dd"). */
export interface RuleTrendPoint {
  date: string;
  fireCount: number;
  evaluationCount: number;
}

/** Body of POST vulnerability/cpe-mapping; normalizedProduct and cpeUri are required, the rest default server-side. */
export interface SaveCustomCpeMappingRequest {
  /** Defaults to "unknown". */
  normalizedVendor?: string | null;
  normalizedProduct: string;
  cpeVendor?: string | null;
  cpeProduct?: string | null;
  cpeUri: string;
  /** Defaults to "custom". */
  category?: string | null;
  displayNamePatterns?: string[];
  publisherPatterns?: string[];
  excludePatterns?: string[];
}

/** Response of POST vulnerability/cpe-mapping on a successful save. */
export interface SaveCustomCpeMappingResponse {
  success: boolean;
  message: string;
  /** Sanitized Table Storage row key the mapping was stored under. */
  rowKey: string;
  /** Inventory rows whose CPE changed through this mapping; null (key omitted) when the rows could not be brought in line right away and follow with the nightly run. */
  inventoryRowsChanged?: number;
}

/** Body of PUT preview/notification-email and POST preview/send-welcome-email/{tenantId}. */
export interface SaveNotificationEmailRequest {
  email: string;
}

/** Body of POST tenants/{tenantId}/scripts/display-names: Graph script references to resolve. */
export interface ScriptDisplayNamesRequest {
  refs?: string[];
  /** True on the one follow-up lookup a client sends after a response with timedOut. The lookup itself runs the same; the flag only labels the request. */
  retry?: boolean | null;
}

/** SearchSessions and SearchSessionsByEvent envelope. Sessions carries full SessionSummary items, or dictionary projections of them when the caller passed a fields= subset. */
export interface SearchSessionsResponse {
  success: boolean;
  count: number;
  sessions: Partial<SessionSummary>[];
  /** Absent when there is no further page. */
  nextLink?: string;
  /** True when the server ended this page early because its scan budget was spent before pageSize matches were found. Nothing is lost: every match up to the cursor is on this page and NextLink resumes exactly where the scan stopped. Absent on a page that filled or drained normally. */
  partial?: boolean;
}

/** Server-issued action that the agent should execute. Delivered piggy-backed on ingest responses — no extra polling required. Actions are queued on the session row (Sessions.PendingActionsJson) by server-side writers (admin endpoints, rule engine, maintenance) and picked up on the agent's next ingest call. Delivery is best-effort at-least-once: the agent must be idempotent for its intended operation. */
export interface ServerAction {
  /** Action type — one of ServerActionTypes. Unknown types are logged and skipped by the agent so rolling out a new type doesn't require a synchronous agent update. */
  type: string;
  /** Human-readable reason for this action. Surfaced in logs and agent telemetry. Do not include secrets — values flow through Application Insights. */
  reason: string;
  /** Optional rule that triggered this action. Set when queued from the RuleEngine, null for admin/manual triggers. */
  ruleId?: string;
  /** Free-form string parameters for the action. Each action type defines its own keys. Using string values (not nested objects) keeps the on-wire shape flat and predictable and sidesteps JSON deserialization quirks in the net48 agent. Conventions: terminate_session: gracePeriodSeconds — (optional) seconds the agent keeps collecting before shutdown; default 30 uploadDiagnostics — (optional) "true"/"false"; attempt a best-effort diagnostics upload pre-shutdown rotate_config: (no parameters) request_diagnostics: (no parameters) */
  params?: Record<string, string>;
  /** When this action was queued. Used for TTL / staleness detection and telemetry. */
  queuedAt: string;
}

export interface SessionAgentMetric {
  sessionId: string;
  tenantId: string;
  deviceName?: string;
  manufacturer?: string;
  model?: string;
  startedAt?: string;
  status?: string;
  agentVersion?: string;
  snapshotCount: number;
  totalBytesUp: number;
  totalBytesDown: number;
  totalRequests: number;
  avgCpu: number;
  maxCpu: number;
  avgWorkingSet: number;
  maxWorkingSet: number;
  avgPrivateBytes: number;
  avgLatency: number;
  avgSpoolDepth: number;
  maxSpoolDepth: number;
  peakSpoolDepth: number;
  maxSpoolFileBytes: number;
  totalEventsEmitted: number;
  spoolPressureDetected: boolean;
}

/** Wire shape of one session annotation as returned by the session-scoped annotation endpoints (lane implied by context, tenant/session implied by the route). Built by AnnotationWire.ToWire. */
export interface SessionAnnotationItem {
  lane: string;
  /** One of the annotation verdict vocabulary values, or null (note-only annotation) — the key is omitted when null. */
  verdict?: string;
  /** Free-text note, or null (verdict-only annotation) — the key is omitted when null. */
  note?: string;
  authorUpn: string;
  authorDisplayName: string;
  createdByUpn: string;
  createdAtUtc: string;
  updatedAtUtc: string;
  /** Snapshot of the rule ids that had fired for the session at write time. */
  ruleIds: string[];
}

/** Shared response of the annotation list endpoints (global/session-annotations and sessions/annotations/list): one page of scoped annotations with an optional continuation link. */
export interface SessionAnnotationListResponse {
  success: boolean;
  count: number;
  annotations: SessionAnnotationScopedItem[];
  /** Absolute-path link to the next page, or null on the last page — the key is omitted when null. */
  nextLink?: string;
  /** True when the server ended this page early because its scan budget was spent before pageSize matches were found. Nothing is lost: every match up to the cursor is on this page and NextLink resumes exactly where the scan stopped. Absent on a page that filled or drained normally. */
  partial?: boolean;
}

/** Wire shape of one session annotation in the cross-session list endpoints, where each row carries its own tenant/session scope. Built by AnnotationWire.ToWireWithScope. */
export interface SessionAnnotationScopedItem {
  tenantId: string;
  sessionId: string;
  lane: string;
  /** One of the annotation verdict vocabulary values, or null (note-only annotation) — the key is omitted when null. */
  verdict?: string;
  /** Free-text note, or null (verdict-only annotation) — the key is omitted when null. */
  note?: string;
  authorUpn: string;
  authorDisplayName: string;
  createdByUpn: string;
  createdAtUtc: string;
  updatedAtUtc: string;
  /** Snapshot of the rule ids that had fired for the session at write time. */
  ruleIds: string[];
}

/** An identity the copy found but has no replacement for. */
export interface SessionCopyFinding {
  /** SessionCopyReplacementKinds. */
  kind: string;
  value: string;
}

/** Free text of the copy that no replacement touched, as it would be written. */
export interface SessionCopyFreeStrings {
  eventSources: string[];
  appNames: string[];
  /** The software inventory names the copy adds to the target tenant. */
  softwareNames: string[];
  failureReason?: string;
  /** The first message per event type. */
  sampleMessages: Record<string, string>;
  /** The notes of the source session ("lane: note"); they are not copied. */
  sourceNotes: string[];
}

/** The location a copy shows in place of the source's. */
export interface SessionCopyGeo {
  city: string;
  region: string;
  /** Two-letter country code. */
  country: string;
  latitude: number;
  longitude: number;
}

/** A source value that would remain in the copy. */
export interface SessionCopyLeak {
  table: string;
  partitionKey: string;
  rowKey: string;
  column: string;
  /** The source value found. */
  value: string;
  /** The text around it. */
  context: string;
}

/** One replacement: From becomes To in every value and key, ignoring case; a From of only letters and digits only as a whole word. */
export interface SessionCopyReplacement {
  from: string;
  to: string;
  /** Answers only: why the value is replaced (SessionCopyReplacementKinds). */
  kind?: string;
}

/** Body of POST global/sessions/{sessionId}/copy. One shape for the dry run and the copy: a call without PlanToken writes nothing and answers with the plan; the same body plus the token of a clean plan writes the copy. */
export interface SessionCopyRequest {
  /** The tenant that receives the copy. */
  targetTenantId?: string | null;
  /** The tenant of the source session, for a session the lookup table does not know. */
  sourceTenantId?: string | null;
  /** Replacements added to the suggested ones or overriding them; a to equal to from keeps the value. */
  replacements?: SessionCopyReplacement[];
  /** Replace identities (people, device, domains, addresses). Always on across tenants, off by default within one. */
  scrub?: boolean | null;
  /** Names for people (first.last) in place of the built-in pool. */
  namePool?: string[];
  /** Move the whole session by whole days (negative = earlier); not together with StartDate. */
  timeShiftDays?: number | null;
  /** yyyy-MM-dd: move the session by whole days so it starts on this UTC day. */
  startDate?: string | null;
  /** Accept a time shift that puts the end of the session after now. */
  allowFuture?: boolean | null;
  /** Replaces the location of the session and of its device_location event. */
  geo?: SessionCopyGeo | null;
  /** Demo story, written as the operator note of the copy. */
  note?: string | null;
  /** The token of a clean dry run with the same body; only with it is anything written. */
  planToken?: string | null;
}

/** Answer of POST global/sessions/{sessionId}/copy, for the dry run and the copy. */
export interface SessionCopyResponse {
  /** SessionCopyOutcomes: planned, blocked, copied or alreadyCopied. */
  outcome: string;
  /** What happened and what to do next. */
  message: string;
  /** Planned only: send it with the same body to write the copy. */
  planToken?: string;
  newSessionId: string;
  sourceTenantId: string;
  sourceSessionId: string;
  targetTenantId: string;
  /** The domain name of the target tenant, the name it is known by. */
  targetDomain?: string;
  scrub: boolean;
  timeShiftDays: number;
  /** The time columns of the session row before and after the shift. */
  timeChanges?: SessionCopyTimeChange[];
  /** Rows the copy writes (or wrote) per table. */
  rowsByTable?: Record<string, number>;
  /** Software inventory counters of the target the copy adds one to. */
  inventoryCounters: number;
  /** Every replacement, longest first. */
  replacements?: SessionCopyReplacement[];
  /** Identities found without a replacement; each needs one in replacements before a copy. */
  unresolved?: SessionCopyFinding[];
  /** Places where a source value would remain after the replacements. */
  leaks?: SessionCopyLeak[];
  /** Other reasons the plan cannot be written. */
  blockers?: string[];
  /** Free text that stays as it is, for review. */
  freeStrings?: SessionCopyFreeStrings;
  /** The session row as the copy writes it (values cut to 120 characters). */
  sessionRow?: Record<string, string>;
  /** Copied only: the read-back of the new session. */
  verification?: SessionCopyVerification;
  /** Entries left out of the lists above to keep the answer small, by list. */
  omitted?: Record<string, number>;
  durationMs: number;
}

/** One time column of the session row, before and after the shift (ISO 8601, UTC). */
export interface SessionCopyTimeChange {
  column: string;
  from: string;
  to: string;
}

/** The read-back of a written copy. */
export interface SessionCopyVerification {
  ok: boolean;
  /** Rows found under the new session id per table, as the deletion of the session would find them. */
  rowsByTable: Record<string, number>;
  problems: string[];
}

/** One session row in a cascade-deletion state (GetSessionDeletionsList). */
export interface SessionDeletionListItem {
  tenantId: string;
  sessionId: string;
  deletionState: string;
  manifestId: string;
  /** Row timestamp, pre-formatted round-trip ("o"). */
  timestamp: string;
  ageMinutes: number;
}

/** Response of POST global/session-deletions/maintenance/trigger (202 Accepted): the run is queued, not done. Its progress surfaces as SessionDeletionMaintenance* ops events. */
export interface SessionDeletionMaintenanceTriggerResponse {
  message: string;
  triggeredBy: string;
}

/** Worker progress projection nested in GetSessionDeletionManifestResponse. */
export interface SessionDeletionProgressWire {
  snapshotSha256: string;
  completedStepOrders: number[];
  verificationDone: boolean;
  tombstoneStarted: boolean;
  completedAt?: string;
  aggregateDecrementsApplied: number;
  restoreReIncrementsApplied: number;
  lastFailureType?: string;
  lastFailureMessage?: string;
  /** The verifier's OBSERVED residual count, capped at the sample size (lower bound at the cap). */
  lastObservedResidualCount?: number;
  lastResidualSampleJson?: string;
}

/** Success body (202 Accepted) of the V2 cascade-delete enqueue; the rejected arms are SessionDeletionRejectedResponse. */
export interface SessionDeletionQueuedResponse {
  success: boolean;
  /** Always "queued". */
  status: string;
  manifestId?: string;
  message: string;
}

/** Error body of DELETE sessions/{id} when the cascade could not be enqueued (409 lock states, 503 kill-switch / CAS exhaustion, 404). Error-envelope prefix plus the lock diagnostics the portal renders; manifestId is absent when no manifest exists (kill-switch refusal). */
export interface SessionDeletionRejectedResponse {
  error: string;
  /** Constants.ApiErrorCodes: CascadeAlreadyInFlight, CascadePoisonedUseRestore, KillSwitchActive, CasExhaustedRetryLater, NotFound, InternalError. */
  code: string;
  correlationId: string;
  /** The in-flight cascade's state on the 409 arms; absent otherwise. */
  deletionState?: string;
  /** The in-flight cascade's manifest on the 409 arms; absent otherwise. */
  manifestId?: string;
}

/** Response of POST global/sessions/{sessionId}/export-ticket: a short-lived, self-authenticating download URL for every stored row of one session of the caller's own tenant (HMAC ticket in the query string). */
export interface SessionExportTicketResponse {
  success: boolean;
  /** Relative download URL ("/api/global/session-exports/download?t=..."). */
  url: string;
  expiresAt: string;
  tenantId: string;
  sessionId: string;
  /** Name of the gzip-compressed JSON file the URL returns. */
  fileName: string;
}

/** Paged session listing envelope shared by GetSessions and GetAllSessions (identical wire shape). */
export interface SessionListResponse {
  success: boolean;
  count: number;
  sessions: SessionSummary[];
  /** Absent when there is no further page. */
  nextLink?: string;
}

export interface SessionMetrics {
  total: number;
  /** Cumulative enrollment sessions since the tenant signed up (retention-independent per-tenant counter, see TenantStats). Null on the platform-wide (all-tenants) metrics, which carry the cumulative figure in PlatformStats instead. */
  totalAllTime?: number;
  today: number;
  last7Days: number;
  last30Days: number;
  succeeded: number;
  failed: number;
  inProgress: number;
  /** Terminal, non-failure sessions (timeout reclassification): the sweep classified them as Incomplete instead of Failed. Surfaced as its own count and deliberately excluded from SuccessRate (denominator = Succeeded + Failed only), mirroring SessionStats and FleetHealthStats. See tasks/enrollment-status-reclassification.md §5. */
  incomplete: number;
  /** Pre-provisioned sessions that wait for their user. */
  pending: number;
  stalled: number;
  awaitingUser: number;
  /** Sessions without a known status. The status counts add up to Total. */
  other: number;
  successRate: number;
}

/** Registration payload for a new enrollment session */
export interface SessionRegistration {
  /** Unique session identifier (GUID) */
  sessionId: string;
  /** Tenant identifier */
  tenantId: string;
  /** Device serial number */
  serialNumber: string;
  /** Device manufacturer */
  manufacturer: string;
  /** Device model */
  model: string;
  /** Device name */
  deviceName: string;
  /** OS product name, e.g. "Microsoft Windows 11 Pro" */
  osName: string;
  /** Real OS build number, e.g. "26220.7934" (CurrentBuild.UBR from registry) */
  osBuild: string;
  /** OS display version, e.g. "25H2", "24H2" */
  osDisplayVersion: string;
  /** OS edition (e.g., "Pro", "Enterprise") */
  osEdition: string;
  /** OS language */
  osLanguage: string;
  /** Whether this is user-driven enrollment */
  isUserDriven: boolean;
  /** Whether this is pre-provisioned */
  isPreProvisioned: boolean;
  /** Timestamp when enrollment started (UTC) */
  startedAt: string;
  /** Agent version */
  agentVersion: string;
  /** Enrollment type detected by the agent: "v1" (Autopilot Classic/ESP) or "v2" (Windows Device Preparation) */
  enrollmentType: string;
  /** Whether the Autopilot profile indicates Hybrid Azure AD Join (CloudAssignedDomainJoinMethod == 1). Derived from the profile at registration time. */
  isHybridJoin: boolean;
  /** Whether the Autopilot profile carries the self-deploying/kiosk OOBE marker (CloudAssignedOobeConfig bits 0x20|0x40; validated platform-wide 2026-07-02 as exclusive to self-deploying profiles). Display/filter metadata only — the DecisionCore behavioural gate consumes the EnrollmentFactsObserved signal, not this flag. */
  isSelfDeployingProfile: boolean;
  /** Whether the agent identified the device as a Windows 365 Cloud PC (marker AND: HKLM\SOFTWARE\Microsoft\Windows365 key + installed CloudManagedDesktopExtension service — the evidence set field-verified by bootstrap v2.3-dev.2). Display/filter metadata only, agent-reported and NOT server-verified; the authoritative Cloud PC auth signal is ValidatedBy == CloudPc (cert-CN-bound Graph lookup). The two can legitimately disagree, e.g. when a Cloud PC is admitted via Autopilot validation. */
  isCloudPc: boolean;
  /** Why the agent sends this registration to its fallback backend address instead of the preferred one: one of the reasons listed in the EndpointFallbackReason class (dns, connect, timeout, ...). Null when the agent uses the preferred address or has a single address. Agent-reported; which address the registration arrived at is a fact the server derives itself. */
  endpointFallbackReason?: string;
}

/** Success body of GET global/session-reports/download-url: short-lived SAS download URL for a session report blob. */
export interface SessionReportDownloadUrlResponse {
  success: boolean;
  downloadUrl: string;
}

/** Success body of GET global/session-reports — both the non-paged and the paged variant (the non-paged variant simply carries no nextLink; WhenWritingNull keeps the wire identical to the historical shape). */
export interface SessionReportListResponse {
  success: boolean;
  count: number;
  reports: SessionReportMetadata[];
  /** Absolute-path link to the next page; null/absent on the last page and in non-paged responses. */
  nextLink?: string;
}

/** Session report metadata for the admin-config reports table. Both Session-context reports and Diag-Files-only reports share this row schema — the ReportType discriminator distinguishes the two, and SessionId is empty for diag-files submissions. */
export interface SessionReportMetadata {
  reportId: string;
  tenantId: string;
  sessionId: string;
  comment?: string;
  email?: string;
  blobName: string;
  submittedBy: string;
  submittedAt: string;
  adminNote: string;
  /** One of ReportTypes. Defaults to "session" so legacy rows map cleanly. */
  reportType: string;
  /** Flat name of the session diagnostics archive copied into the session-reports container at submit time. Null when the copy was never requested or failed. */
  diagnosticsBlobName?: string;
  /** Outcome of the diagnostics copy: "Copied" or one of the "Failed:*" reasons. Null when the submitter did not request the copy. */
  diagnosticsCopyStatus?: string;
}

/** Body of POST global/sessions/{id}/restore for every outcome (success AND reject — the outcome/status mapping decides the HTTP code, the shape stays one). */
export interface SessionRestoreResponse {
  success: boolean;
  /** SessionRestoreOutcome name (e.g. "Restored", "DryRunOk", "RejectManifestNotFound"). */
  outcome: string;
  /** "full" | "partial" | "dryRun"; absent on early rejects. */
  mode?: string;
  /** Operator-readable reason; absent on clean successes. */
  message?: string;
  /** Reject diagnostics; absent otherwise. */
  currentState?: string;
  /** Reject diagnostics; absent otherwise. */
  pendingManifestId?: string;
  rowsRestoredByTable: Record<string, number>;
  rowsSkippedByTable: Record<string, number>;
  wouldRestoreByTable: Record<string, number>;
  inventoryReIncrements: number;
  durationMs: number;
}

/** Aggregated session counters for the dashboard stats cards. Computed server-side over a windowed scan of the SessionsIndex so the numbers don't drift with whatever the client happens to have paginated into memory. */
export interface SessionStats {
  /** Window the windowed counters were computed over (matches request). */
  days: number;
  /** InProgress sessions inside the window. Used for the "Active Sessions" card. */
  activeCount: number;
  /** Total sessions started inside the window. */
  totalLastNDays: number;
  succeededLastNDays: number;
  failedLastNDays: number;
  /** Terminal, non-failure sessions in the window (tasks/enrollment-status-reclassification.md): the sweep saw no completion or explicit failure. Reported as the third headline bucket and deliberately excluded from SuccessRatePct (which is over Succeeded + Failed only). */
  incompleteLastNDays: number;
  /** Pre-provisioned sessions in the window that wait for their user. */
  pendingLastNDays: number;
  stalledLastNDays: number;
  awaitingUserLastNDays: number;
  /** Sessions without a known status. ActiveCount and the status counts add up to TotalLastNDays. */
  otherLastNDays: number;
  /** Succeeded / (Succeeded + Failed) * 100, rounded. Zero when no terminal sessions are in the window (the card renders "0%" rather than NaN). */
  successRatePct: number;
  /** Average duration of Succeeded sessions in the window, in minutes (rounded). Kept for API compatibility; the dashboard card leads with the median, which multi-hour outliers cannot drag around. */
  avgDurationMinutes: number;
  /** Median duration in minutes over the same Succeeded population. */
  medianDurationMinutes: number;
  /** 90th-percentile duration in minutes over the same population — the tail signal. */
  p90DurationMinutes: number;
  /** Sessions whose StartedAt is on or after UTC midnight of the current day. */
  totalToday: number;
  failedToday: number;
  /** UTC timestamp of when the snapshot was produced (server clock). */
  computedAt: string;
}

/** Dashboard stats envelope shared by GetSessionStats and GetAllSessionStats. */
export interface SessionStatsResponse {
  success: boolean;
  stats: SessionStats;
}

/** Status of an enrollment session */
export type SessionStatus = "InProgress" | "Pending" | "Stalled" | "Succeeded" | "Failed" | "Unknown" | "AwaitingUser" | "Incomplete";

/** Session summary for UI display */
export interface SessionSummary {
  sessionId: string;
  tenantId: string;
  serialNumber: string;
  deviceName: string;
  manufacturer: string;
  model: string;
  startedAt: string;
  completedAt?: string;
  currentPhase: number;
  currentPhaseDetail: string;
  status: SessionStatus;
  failureReason: string;
  /** Origin of a Failed status — persisted ONLY on a Failed write (a non-Failed verdict discards it; see VerdictPath for the status-independent attribution). Values: - "" / null: agent-reported (default; terminal enrollment_failed event) - "rule:<RuleId>": session failed because an analyze rule with MarkSessionAsFailed fired - "manual": operator flipped the session via the portal - "max_lifetime_watchdog": the agent's max-lifetime shutdown verdict was Failed Consumers use this to render rule-based failures distinctly (badge + link to rule). */
  failureSource: string;
  /** Machine-readable origin of the CURRENT Status — which code path wrote it (VerdictPaths vocabulary, e.g. agent:complete, sweep:r5_incomplete, manual:failed). Stamped on every status write regardless of status, so the verdict calibration aggregate can count each path. Null on rows written before instrumentation (read-side derivation covers those). */
  verdictPath?: string;
  /** The verdict this session carried BEFORE the current status overrode it — set only when a write replaces a prior Succeeded/Failed/Incomplete/AwaitingUser (admin mark, late agent completion upgrading a sweep verdict, retro-reclassification). Together with PriorVerdictPath this is the correction stream: "path X was overridden". Null when the status never overrode a verdict. */
  priorStatus?: string;
  /** The VerdictPath of the overridden prior verdict; see PriorStatus. */
  priorVerdictPath?: string;
  /** Non-empty only when the BACKEND (not the agent) declared this session Succeeded: either the maintenance timeout sweep reconciled it (e.g. "user completed setup — desktop + Windows Hello observed") or a late completion report upgraded a prior Failed/Incomplete/AwaitingUser verdict. Carries the human-readable justification so operators can always tell a backend-declared success from an agent-reported one. Admin-marked successes are attributed via AdminMarkedAction instead and leave this empty. */
  reconcileReason: string;
  /** True only on a Succeeded session that completed while an ESP-failure advisory was still unresolved: the ESP demonstrably gave up on at least one blocking item (typically the 30-min timeout wall) and the user most likely pressed "Continue anyway" — the device reached a working desktop, but not everything the ESP tracked finished inside its window. Rendered as the amber "completed with issues" badge. False/absent = clean success. */
  espSoftFailure: boolean;
  /** How a soft-failure completion was detected. Values: - "continue_anyway_observation": Device-phase ESP failure, tenant opted into the Continue-Anyway observation window, real-user desktop arrived inside it - "continue_anyway_post_accountsetup": classic advisory defang (AccountSetup had already been entered when the ESP failure fired) Empty on clean successes. */
  completionSource: string;
  /** Non-null only when an administrator explicitly flipped the session via the portal (MarkSessionSucceeded / MarkSessionFailed). Values: null (default, agent-driven), "Succeeded", "Failed". This is the authoritative source for the backend's AdminAction response field sent to agents. Previously the backend inferred admin-override from "status is terminal + current event is not a completion marker", which fired falsely on every post-completion event the agent sent (agent_shutting_down, diagnostics_uploaded, enrollment_summary_shown). The dedicated field eliminates that false-positive. */
  adminMarkedAction?: string;
  /** Which backend device-validation path accepted this device at session registration — ValidatorType name as string: "AutopilotV1" (Autopilot S/N lookup), "CorporateIdentifier", "DeviceAssociation" (device preparation), "CloudPc", "IntuneEnrollment" (enrolled Intune device, no pre-registration) or "Bootstrap" (pre-MDM token). Latest non-Unknown validation wins (a Bootstrap session re-registering under cert auth upgrades to the cert-path validator). Empty for sessions that predate this field or tenants with device validation off. */
  validatedBy: string;
  /** Host name of the backend address the device registered this session through, as the backend saw it on the request (never taken from the agent's body). The latest registration wins: an agent that restarts and reaches the backend through another address moves the value. Absent for sessions that predate the field — the key is omitted when null. */
  deviceEndpoint?: string;
  /** Why the device registered this session through its fallback backend address instead of the preferred one, in the agent's word for it ("dns", "timeout", "tls", ...; the set is open). It belongs to the registration that set DeviceEndpoint and moves with it: a later registration through the preferred address removes it. Absent when the device used its preferred address or its agent names no reason — the key is omitted when null. */
  endpointFallbackReason?: string;
  /** Group tag of the device's Windows Autopilot registration in Intune, as the Autopilot device validation read it from Microsoft Graph at session registration. Absent when that validation did not admit the device, the tag is empty, or the session predates the field — the key is omitted when null. */
  autopilotGroupTag?: string;
  /** Purchase order identifier of the Autopilot registration — same source and absence rules as AutopilotGroupTag. */
  autopilotPurchaseOrderId?: string;
  /** Device name set on the Autopilot registration in Intune — same source and absence rules as AutopilotGroupTag. */
  autopilotDisplayName?: string;
  /** Object id of the Autopilot registration in Intune — same source and absence rules as AutopilotGroupTag. */
  autopilotDeviceId?: string;
  /** Whether a user is assigned to the Autopilot registration — only yes or no, never the user's name. Null when the registration was not read (same rules as AutopilotGroupTag). */
  autopilotUserAssigned?: boolean;
  eventCount: number;
  durationSeconds?: number;
  /** Session-wide average HTTP round-trip latency (ms) of the agent's calls to the backend API, as measured on the device (includes network RTT + TLS + server processing). Projected at ingest from the cumulative counters of the latest agent_metrics_snapshot (net_total_latency_ms / net_total_requests). Null for V1 sessions and sessions from agents that predate the field. Aggregate across sessions weighted by ApiRequestCount — e.g. per GeoCountry to compare regional backend reachability. */
  avgApiLatencyMs?: number;
  /** Number of HTTP requests behind AvgApiLatencyMs (the cumulative net_total_requests at the latest snapshot). Needed as the weight when averaging latency across sessions. Null whenever AvgApiLatencyMs is. */
  apiRequestCount?: number;
  /** Active network connection type during enrollment: "WiFi" or "Ethernet". Projected at ingest from the latest network_interface_info event (last emission wins — a device that switches media mid-enrollment reports the most recent state). Null for sessions that predate the projection. */
  connectionType?: string;
  /** Enrollment type: "v1" (Autopilot Classic/ESP) or "v2" (Windows Device Preparation). Defaults to "v1" for sessions that predate this field. */
  enrollmentType: string;
  /** Blob name of the uploaded diagnostics archive (null if not uploaded). Used to construct a download URL. Path semantics depend on : CustomerSas: blob name only (e.g. AgentDiagnostics-...zip); download builds the URL from the tenant's container SAS.Hosted: full path including the {tenantId}/ prefix (e.g. {tenantId}/AgentDiagnostics-...zip); download streams directly via the backend connection string. */
  diagnosticsBlobName: string;
  /** Where the diagnostics archive for THIS session was uploaded. Frozen at upload time so the download path can route correctly even if the tenant later switches DiagnosticsUploadDestination. "CustomerSas" — blob lives in the customer's storage; download uses the tenant's SAS URL (current behaviour)."Hosted" — blob lives in the backend's storage under {tenantId}/; download streams via the Functions connection string.null (legacy rows that predate this field) — treated as "CustomerSas" by the download path for back-compat. */
  diagnosticsBlobDestination?: string;
  /** Timestamp of the most recently received event for this session. Updated on every event batch ingestion. Used by maintenance to detect sessions that are still actively sending data beyond the configured window. Null for sessions that predate this field. */
  lastEventAt?: string;
  /** SERVER-side time of the most recent event ingest for this session. lives in the DEVICE clock frame (it is the maximum agent-supplied event timestamp). Comparing it against a server-derived cutoff mixes two clock frames: a device whose clock runs slow — or one whose IME-derived events carry a timezone skew — is judged silent far too early or not at all (measured in the field: skews from -17 h to +1 h, see tasks/todo.md). This field is stamped from the server clock on every ingest, so silence detection can compare like with like. Null for sessions that predate this field — callers MUST fall back to LastEventAt so rollout has no blind window. */
  lastIngestAt?: string;
  /** Whether this session used WhiteGlove (Pre-Provisioning). Set when a whiteglove_complete event is processed. */
  isPreProvisioned: boolean;
  /** Timestamp when the WhiteGlove session resumed for user enrollment (Part 2). Set when the agent sends a whiteglove_resumed event or re-registers from Pending state. Used to compute the user enrollment duration (Duration 2) for Teams notifications. */
  resumedAt?: string;
  /** The session start on the SERVER clock. StartedAt and the other event times are device times; a device clock can be off by hours or change during the session. Every upload carries the device send time next to the server receive time, and this is the start minus the device clock offset they measure. While the session runs it follows the uploads; when the session completes it is computed over all of its events. Null for agents without the send time, and while running also for a session not followed from its first upload. */
  startedAtServer?: string;
  /** The WhiteGlove Part 2 start (the counterpart of ResumedAt) on the server clock. Null for sessions without a Part 2 and for agents without the send time, and while running also for a session not followed from its first upload. */
  resumedAtServer?: string;
  /** The session end on the server clock: the activity event CompletedAt points at, minus the device clock offset. Set when the session completes; null while it runs and for agents without the send time. */
  completedAtServer?: string;
  /** Timestamp when the session was marked as Stalled. Set when the agent sends a session_stalled event (after 60 min without progress) or when the backend's hourly session sweep detects agent silence. Cleared (null) when the session heals back to InProgress via a new real event. */
  stalledAt?: string;
  /** Whether the Autopilot profile indicates Hybrid Azure AD Join. Derived from CloudAssignedDomainJoinMethod == 1 in the Autopilot profile. */
  isHybridJoin: boolean;
  /** Whether the Autopilot profile carries the self-deploying/kiosk OOBE marker (CloudAssignedOobeConfig bits 0x20|0x40). Sent by the agent at registration; sticky-true across re-registrations. */
  isSelfDeployingProfile: boolean;
  /** Whether the agent identified the device as a Windows 365 Cloud PC (Windows365 registry key + CloudManagedDesktopExtension service, marker AND). Sent by the agent at registration; sticky-true across re-registrations. Agent-reported context — independent of ValidatedBy == CloudPc, which is the server-derived cert-CN-bound Graph verification. */
  isCloudPc: boolean;
  osName: string;
  osBuild: string;
  osDisplayVersion: string;
  osEdition: string;
  osLanguage: string;
  isUserDriven: boolean;
  agentVersion: string;
  imeAgentVersion: string;
  geoCountry: string;
  geoRegion: string;
  geoCity: string;
  geoLoc: string;
  /** Network the device reached the geo provider through, from the same device_location event: AS number ("AS8075") and operator name ("Microsoft Corporation"). Empty for agents that predate it and for country-only locations. */
  geoAsn: string;
  geoAsOrg: string;
  platformScriptCount: number;
  remediationScriptCount: number;
  /** Number of system reboots observed during the enrollment. Counts the agent's system_reboot_detected events (V2 only — one per reboot, detected via the System event-log boot time on the next agent start). Maintained incrementally per ingest batch for a live value, then overwritten with an authoritative distinct count from the Events table when the session reaches a terminal status (self-corrects any at-least-once batch double-count). 0 for V1 sessions and sessions that predate this field. */
  rebootCount: number;
  /** True once maintenance has emitted an ExcessiveSessionEvents ops alert for this session. Prevents duplicate alerts on subsequent maintenance runs for the same runaway session. */
  excessiveEventsAlerted: boolean;
  /** When the platform blocked this session's device (server clock). Null when the session was never blocked. The Block* fields are a record written when the block is placed, not the live block state: the agent stays paused until BlockedUntil even when the block is lifted earlier. */
  blockedAt?: string;
  /** The block action (DeviceBlockActions): Block pauses uploads, Kill ends monitoring. */
  blockAction?: string;
  /** When the block ends. A Block covers only this session (a new enrollment lifts it); a Kill covers the whole device until then, new enrollments included. */
  blockedUntil?: string;
  /** Why the session was blocked (SessionBlockCauses). */
  blockCause?: string;
  /** The session's event count when the event limit blocked it. Null for other causes. */
  blockEventCount?: number;
  /** The event limit the session exceeded. Null for other causes. */
  blockEventThreshold?: number;
  /** JSON-serialized List`1 of ServerAction pending delivery to the agent. Empty string when no actions are queued. The Ingest function reads this alongside the session's status fields (no extra I/O), attaches the actions to the response, and clears the column via a merge. */
  pendingActionsJson: string;
  /** When the first pending action was queued. Used for TTL and staleness detection — maintenance can purge actions older than a threshold to prevent zombie signals on long-dead sessions. */
  pendingActionsQueuedAt?: string;
  /** Compact JSON snapshot of "last known session state" written by the maintenance 5h-timeout sweep when a session graduates to terminal Failed (Hybrid User-Driven completion-gap fix, 2026-05-01). Captures the canonical lifecycle anchors — last ESP phase, desktop arrival, Hello policy, AAD-join state, missing signals — so operators don't have to scroll through hundreds of events to reconstruct where a stuck session was when the watchdog fired. Empty / null on healthy-completion paths and on sessions that predate the field. Built by FailureSnapshotBuilder. */
  failureSnapshotJson: string;
  /** Cascade-delete state-machine value (Plan §1 P7 / PR3). One of SessionDeletionState constants. Empty / null means no cascade in flight (legacy rows; treated as None). Written to the primary Sessions table only — the deletion CAS path does not sync SessionsIndex, so this is NOT part of the index mirror today and is read on the truth-served detail/guard paths. Mirroring it into SessionsIndex (so list/search can flag locked sessions) is a deferred follow-up. */
  deletionState: string;
  /** ULID of the in-flight cascade manifest when DeletionState is non-None. Used by the producer to detect concurrent re-enqueues (same ManifestId → resume, different ManifestId → 409 Conflict). Null otherwise. */
  pendingDeletionManifestId?: string;
}

/** Per-session enrollment time attribution (F1, insights spec) — an exact partition of the session's authoritative wall clock into named segments plus an explicit unattributed remainder. Invariant (unit-enforced): sum of all span seconds + UnattributedSeconds == WallClockSeconds == the session's DurationSeconds (which excludes the WhiteGlove pause by design — never CompletedAt − StartedAt, which diverges in 25 % of terminal sessions). Computed once at session-terminal processing by TimeAttributionCalculator; persisted in SessionTimeBreakdowns (F1 PR2). */
export interface SessionTimeBreakdown {
  tenantId: string;
  sessionId: string;
  /** Attribution algorithm version — a definition change bumps this so aggregates never silently mix semantics (truthfulness rule 8). */
  attributionVersion: number;
  /** The session's EventCount when this breakdown was computed — the maintenance sweep's change signal: late or replayed event batches move the session's count, so a mismatch means the row was computed from an incomplete stream and gets recomputed (Codex review: the inline terminal compute is one-shot). 0 = row written before this column existed → recomputed once by the next sweep. */
  eventCountAtCompute: number;
  /** The session's authoritative DurationSeconds at compute time. */
  wallClockSeconds: number;
  /** Attributed spans, ordered by StartUtc. Multiple spans may share a segment key. */
  segments: TimeAttributionSpan[];
  /** Exact remainder: WallClockSeconds − sum of span seconds. */
  unattributedSeconds: number;
  /** Total observed reboot outage seconds. Cross-cutting annotation — reboots overlap the segments they occur in and are NOT part of the wall-clock partition. */
  rebootSeconds: number;
  rebootSpans: RebootSpan[];
  /** Total observed in-window sleep seconds. Cross-cutting annotation like RebootSeconds — the wall clock keeps the pause; this discloses it. */
  sleepSeconds: number;
  sleepSpans: SleepSpan[];
  /** The OOBE quality updates behind the OsUpdate spans (at most one per observation window). */
  osUpdates: OsUpdateSpan[];
  /** RealmJoin in this session, behind the WaitingForRealmJoin and RealmJoin spans; null when the agent never found RealmJoin. */
  realmJoin?: RealmJoinAttribution;
  /** Install intervals of ESP-blocking apps (positive-evidence join against the latest esp_config_detected lists), top 20 by duration. BlockingAppCount carries the uncapped count of matched blocking apps (including those without a measurable interval, e.g. unobserved start). */
  blockingApps: BlockingAppInterval[];
  /** Uncapped count of apps matched against the blocking set (see BlockingApps). */
  blockingAppCount: number;
  /** Overlap-merged union of the blocking-app intervals clipped to the esp_apps spans — the critical-path occupancy. esp_apps total − occupancy = in-phase wait (provider stalls, settle, IME idle). Null when the blocking set is unknown (no lists observed): unknown, not zero. */
  espAppsOccupancySeconds?: number;
  qualityFlags: TimeAttributionFlags;
}

/** GET/PUT/DELETE sessions/{sessionId}/watch — "notify my devices when this session ends". */
export interface SessionWatchResponse {
  watching: boolean;
  expiresUtc?: string;
  /** Whether this caller can watch at all: an enabled Push channel in one of the caller's own scopes (home tenant; the platform for a Global Admin) where the caller holds an Admin or Operator role. False hides the portal's button instead of letting a click fail. */
  available: boolean;
}

/** Body of POST vulnerability/cpe-product-flags. */
export interface SetCpeProductFlagsRequest {
  /** The product as vendor:product, e.g. google:chrome. */
  product: string;
  selfUpdating?: boolean | null;
}

/** Response of POST vulnerability/cpe-product-flags: the product's flag after the change. */
export interface SetCpeProductFlagsResponse {
  success: boolean;
  /** The product as vendor:product. */
  product: string;
  selfUpdating: boolean;
  /** The value the seed list ships for the product. */
  selfUpdatingDefault: boolean;
}

/** Response of PATCH global/mcp-users/{upn}/usage-plan: the UPN and the plan now in effect ("(inherit)" when cleared to the tenant default). */
export interface SetMcpUserUsagePlanResponse {
  upn: string;
  usagePlan: string;
}

/** Body of PUT global/config/plan-tiers. */
export interface SetPlanTierDefinitionsRequest {
  tiers: PlanTierDefinition[];
}

/** Response of PATCH config/{tenantId}/plan: the resulting plan/trial state. */
export interface SetTenantPlanTierResponse {
  tenantId: string;
  planTier: string;
  trialExpiresUtc?: string;
  trialConsumed: boolean;
  /** Effective edition after the change, lowercase ("community" | "pro"). */
  effectiveEdition: string;
  /** Source of the effective edition: "community" | "plan" | "trial" | "msp" (conferred by the managing tenant). */
  editionSource: string;
  /** End of the retention downgrade grace window, or null — the key is omitted when null. */
  retentionGraceEndsUtc?: string;
  /** Effective delegated (MSP) tenant slot limit after the change (override or plan entitlement). */
  maxDelegatedTenants: number;
  /** The Global Admin override; omitted when the plan entitlement applies. */
  maxDelegatedTenantsOverride?: number;
  /** Effective MCP usage plan name of the tenant after the change (override or edition default). */
  mcpUsagePlan: string;
  /** The Global Admin MCP usage-plan override (a SectionUsagePlans plan name); omitted when the edition default applies. */
  mcpUsagePlanOverride?: string;
  /** Sales bookkeeping: whether the tenant pays for its plan. No entitlement effect. */
  payingCustomer: boolean;
}

/** Body of PATCH global/mcp-users/{upn}/usage-plan; null clears the override. */
export interface SetUsagePlanRequest {
  usagePlan?: string | null;
}

/** Response of POST config/{tenantId}/setup-guide: the tenant's setup-guide markers after the write. */
export interface SetupGuideStateResponse {
  success: boolean;
  settingsReviewedAt?: string;
  hardwareReviewedAt?: string;
  dismissedAt?: string;
  dismissedBy?: string;
}

/** Body of POST config/{tenantId}/setup-guide: the setup-guide step a tenant admin finished. */
export interface SetupGuideStepRequest {
  /** One of settings, hardware, dismiss (hide the guide for the tenant) or restore (show it again). */
  step?: string | null;
}

/** Distinct-CVE counts grouped by their highest CVSS severity band. */
export interface SeverityBreakdown {
  critical: number;
  high: number;
  medium: number;
  low: number;
}

/** Body of POST realtime/groups/join. */
export interface SignalRJoinGroupRequest {
  connectionId?: string | null;
  groupName?: string | null;
  /** Serial-number knowledge proof for session-group joins. Required only for roleless same-tenant callers (Progress Portal end users); member, Global Admin and delegated callers never need to send it. */
  serialNumber?: string | null;
}

/** Body of POST realtime/groups/leave. */
export interface SignalRLeaveGroupRequest {
  connectionId?: string | null;
  groupName?: string | null;
}

/** Response of POST realtime/negotiate: exactly the shape the @microsoft/signalr client's negotiate protocol expects. */
export interface SignalRNegotiateResponse {
  url: string;
  accessToken: string;
}

/** SLA metrics response for a given tenant and time window. */
export interface SlaMetricsResponse {
  targetSuccessRate?: number;
  targetMaxDurationMinutes?: number;
  targetAppInstallSuccessRate?: number;
  /** SLA snapshot of the rolling window the success-rate and duration breach notifications evaluate (EvaluationWindowDays), so the dashboard headline and the alert show the same number. */
  evaluationPeriod: SlaSnapshot;
  /** Length of the rolling evaluation window in days. */
  evaluationWindowDays: number;
  /** Current ISO week SLA snapshot. */
  currentWeek: SlaSnapshot;
  /** Weekly trend (newest first). */
  weeklyTrend: SlaWeeklyTrend[];
  /** Sessions that breached SLA targets (failed or exceeded duration). */
  violators: SlaViolatorSession[];
  /** App install SLA snapshot (null if no app install target configured). */
  appInstallSla?: AppInstallSlaSnapshot;
  computedAt: string;
  fromCache: boolean;
  computeDurationMs: number;
}

/** SLA compliance snapshot for a single period (ISO week or the rolling evaluation window). */
export interface SlaSnapshot {
  /** Period identifier: ISO week "2026-W15", or "last-30-days" for the rolling evaluation window. */
  period: string;
  /** ISO week identifier, e.g. "2026-W15". Empty on the evaluation-window snapshot. */
  week: string;
  /** False when no enrollment finished in the period. The rates are 0 then and both target flags are true — an empty period breaches nothing; clients render "no data". */
  hasData: boolean;
  totalCompleted: number;
  succeeded: number;
  failed: number;
  successRate: number;
  avgDurationMinutes: number;
  p95DurationMinutes: number;
  /** Number of sessions that exceeded the duration target. */
  durationViolationCount: number;
  /** Whether the success rate target is met. */
  successRateMet: boolean;
  /** Whether the P95 duration target is met. */
  durationTargetMet: boolean;
}

/** A session that violated SLA targets. */
export interface SlaViolatorSession {
  sessionId: string;
  tenantId: string;
  deviceName: string;
  serialNumber: string;
  startedAt: string;
  completedAt?: string;
  durationSeconds?: number;
  status: number;
  failureReason?: string;
  /** "Failed", "DurationExceeded", or "Both". */
  violationType: string;
}

/** SLA compliance trend entry for one ISO week. */
export interface SlaWeeklyTrend {
  /** ISO week identifier, e.g. "2026-W15". */
  week: string;
  successRate: number;
  p95DurationMinutes: number;
  appInstallSuccessRate: number;
  totalCompleted: number;
  successRateMet: boolean;
  durationTargetMet: boolean;
  appInstallTargetMet: boolean;
}

/** One completed sleep episode observed during the session (system_sleep_episode payload — enteredAt/exitedAt are the authoritative instants, never the event's own timestamp, which is stamped at wake and may be clamped). Cross-cutting annotation like RebootSpan: sleep overlaps the segment it started in and is NOT part of the wall-clock partition — the session really took that long; the span explains where the time went. */
export interface SleepSpan {
  startUtc: string;
  endUtc: string;
  seconds: number;
  /** Segment the episode started in (TimeAttributionSegments key, or "unattributed"). */
  segmentKey: string;
  /** Episode kind from the agent payload: "sleep", "hibernate" or "modern_standby". */
  kind: string;
}

/** One CVE of a TopSoftware entry; AffectedSessions counts that product's sessions only. */
export interface SoftwareCve {
  cveId: string;
  cvssSeverity: string;
  cvssScore: number;
  isKev: boolean;
  epssScore?: number;
  priority: string;
  affectedSessions: number;
}

/** Shared response of GET vulnerability/software-inventory (Global Admin, ?tenantId=) and GET metrics/software-inventory (caller's own tenant): the raw SoftwareInventory rows plus matched/unmatched counts. Consumed by the MCP get_metrics(metric="software") tool — key names are part of that contract. */
export interface SoftwareInventoryResponse {
  success: boolean;
  tenantId: string;
  total: number;
  matched: number;
  unmatched: number;
  /** Raw SoftwareInventory table rows, serialized verbatim under their storage column keys. */
  inventory: (Record<string, unknown>)[];
}

/** Response of POST config/{tenantId}/trial: the started self-service trial. */
export interface StartTenantTrialResponse {
  tenantId: string;
  trialStartedUtc?: string;
  trialExpiresUtc?: string;
  /** Always the Pro tier name — starting a trial makes the tenant effectively Pro. */
  effectiveEdition: string;
}

/** Request to submit diagnostic files for analysis without a session context. Used from /settings/tenant/support when an admin needs to ship logs/state files to the Autopilot Monitor team without binding them to a specific enrollment session. */
export interface SubmitDiagFilesReportRequest {
  tenantId: string;
  comment?: string | null;
  email?: string | null;
  /** Base64-encoded screenshot image, or a zip of several (optional) */
  screenshotBase64?: string | null;
  /** Original screenshot file name for extension detection */
  screenshotFileName?: string | null;
  /** Base64-encoded log/state payload (single file or zip of many; the request body cap bounds all attachments together) */
  agentLogBase64?: string | null;
  /** Original file name (e.g. "agent.log", "state.json", "diag-files.zip") */
  agentLogFileName?: string | null;
}

/** Body of POST tenants/{tenantId}/offboard/feedback. */
export interface SubmitOffboardingFeedbackRequest {
  comment?: string | null;
}

/** Body of POST rules/submissions: up to MaxItems of the caller's own custom rules. */
export interface SubmitRuleSubmissionsRequest {
  tenantId: string;
  items: RuleSubmissionItemRef[];
  comment?: string | null;
  /** Optional reply address; stored for the reviewer, never published. */
  email?: string | null;
  /** One of All. */
  attributionMode: string;
  /** Credit text for the person mode; ignored for the other modes. */
  attributionName?: string | null;
}

/** Success body of POST rules/submissions. */
export interface SubmitRuleSubmissionsResponse {
  success: boolean;
  message: string;
  batchId: string;
  submissions: RuleSubmissionItem[];
}

/** Request to submit a session report for analysis by the Autopilot Monitor team. Sent as JSON from the frontend; the backend creates the ZIP and uploads to central storage. */
export interface SubmitSessionReportRequest {
  tenantId: string;
  sessionId: string;
  comment?: string | null;
  email?: string | null;
  /** Session row as CSV (single data row with header) */
  sessionCsv?: string | null;
  /** Pre-generated UI timeline export (TXT) */
  timelineExportTxt?: string | null;
  /** Pre-generated raw events table export (CSV) */
  eventsCsv?: string | null;
  /** Pre-generated analysis rule results export (CSV) */
  ruleResultsCsv?: string | null;
  /** Base64-encoded screenshot image, or a zip of several (optional) */
  screenshotBase64?: string | null;
  /** Original screenshot file name for extension detection */
  screenshotFileName?: string | null;
  /** Base64-encoded agent log file or zip of logs (optional; the request body cap bounds all attachments together) */
  agentLogBase64?: string | null;
  /** Original agent log file name */
  agentLogFileName?: string | null;
  /** When true and the session has an uploaded diagnostics archive, the backend copies that archive server-side into the durable session-reports container so it survives session deletion and retention cleanup. */
  includeDiagnostics: boolean;
  /** Number of events the client had loaded when it generated the exports. */
  exportedEventCount?: number | null;
  /** The session's EventCount as the client saw it — compared against ExportedEventCount this flags a partial export. */
  sessionEventCount?: number | null;
  /** True when the client was still streaming event pages at submit time. */
  eventStreamActive?: boolean | null;
}

/** Response from session report submission */
export interface SubmitSessionReportResponse {
  success: boolean;
  message: string;
  reportId: string;
}

/** Canonical mutation acknowledgement: { "success": ..., "message": ... }. No property defaults on purpose — every call site sets both, and a default would add a key the anonymous site never wrote. */
export interface SuccessMessageResponse {
  success: boolean;
  message: string;
}

/** Canonical minimal acknowledgement: { "success": ... }. */
export interface SuccessOnlyResponse {
  success: boolean;
}

/** Configuration for suppressing a condition match when a "resolving" event exists. Example: suppress an app_install_failed match when app_install_completed exists for the same appId. */
export interface SuppressByEventConfig {
  /** The event type that resolves/suppresses the matched event (e.g., "app_install_completed"). */
  eventType: string;
  /** The data field to join on — must have the same value in both the matched event and the suppressing event (e.g., "appId"). */
  joinField: string;
}

/** The wire shape of one telemetry item sent by the V2 agent to POST /api/agent/telemetry (Plan §2.7a / §M5). This class IS the contract on both ends: the agent maps its ctor-validated, immutable TelemetryItem through TelemetryItem.ToWire() and serialises a list of these; the ingest deserialises the same class. Two tests pin it — the agent's TelemetryWireContractTests (round trip plus the frozen body under tests/fixtures/telemetry-wire/) and the backend's TelemetryWireFixtureTests (every frozen body must dispatch with zero rejections). Serialisation: Newtonsoft.Json defaults on both sides — PascalCase member names, ISO-8601 UTC dates, as the name. A value the ingest cannot route or parse is answered with 422 + a poison body naming the RowKeys (), never dropped silently. */
export interface TelemetryItemDto {
  /** TelemetryItemKind name — routes to the destination table. Kept as a string on the wire so an unknown value fails ONE item (poison), not the whole batch. */
  kind: string;
  /** Azure-Table PartitionKey, typically {tenantId}_{sessionId}. */
  partitionKey: string;
  rowKey: string;
  /** Transport-cursor — monotonic per session across all item kinds. */
  telemetryItemId: number;
  /** Null for agent-global items (no session). */
  sessionTraceOrdinal?: number;
  /** Already-serialised JSON of the wrapped payload (EnrollmentEvent / DecisionSignal / DecisionTransition). */
  payloadJson: string;
  requiresImmediateFlush: boolean;
  enqueuedAtUtc: string;
  retryCount: number;
}

/** Kind of a telemetry item on the agent → backend wire (POST /api/agent/telemetry). One vocabulary for both ends: the agent's spool and TelemetryItem.ToWire() write the enum NAME ("Event", "Signal", "DecisionTransition"), the ingest routes by TelemetryItemKind@). Names are the contract — never the ordinal — so a future member can be appended without touching the routing of existing agents (L.14). Three destination tables: → Events (full event pipeline), → Signals, → DecisionTransitions. */
export type TelemetryItemKind = "Event" | "Signal" | "DecisionTransition";

/** 422 body of agent/telemetry when one or more items of a batch cannot be routed (unknown Kind) or parsed (unusable payload). This is the backend end of the agent's poison protocol: Poison plus a non-empty RejectedRowKeys authorise the agent to drop exactly those items and re-upload the rest of the batch; NOTHING of the batch was stored. Without this body the agent retains the batch forever (a bare 4xx never infers poison) — and before it existed the ingest answered 200 and the items were lost when the agent cleared its spool. */
export interface TelemetryItemsRejectedResponse {
  error: string;
  code: string;
  correlationId: string;
  /** Always true — the flag the agent's poison parser requires. */
  poison: boolean;
  /** RowKeys of the rejected items, batch order; the agent drops exactly these. */
  rejectedRowKeys: string[];
  /** Compact per-cause summary for the agent's poison report, e.g. unknown_kind=1;unparseable=2. */
  reason: string;
  /** Items in the batch. */
  received: number;
  /** Items named in RejectedRowKeys. */
  rejected: number;
}

/** Defines a template variable in a rule condition that must be customized per-tenant. Points at a specific condition field (by index) and describes what value the user needs to provide. */
export interface TemplateVariable {
  /** Machine name for this variable (e.g., "cert_subject") */
  name: string;
  /** Human-readable label shown in the configuration UI (e.g., "Certificate Subject") */
  label: string;
  /** Help text explaining what value the user should provide */
  description?: string;
  /** Zero-based index into the rule's Conditions array where this variable lives */
  conditionIndex: number;
  /** Which field on the condition to customize: "value", "eventType", "dataField", "eventAFilterValue" */
  field: string;
  /** The placeholder value that ships with the template (e.g., "CN=YOUR-CERTIFICATE-SUBJECT") */
  placeholder: string;
  /** Optional regex pattern to validate user input */
  validation?: string;
}

/** One UTC day of the window, summed over the signed-up tenants. */
export interface TenantActivityDailyItem {
  /** UTC day ("yyyy-MM-dd"). */
  day: string;
  enrollments: number;
  /** Succeeded when the day was aggregated. */
  succeeded: number;
  /** Failed when the day was aggregated; the rest was still running or ended incomplete. */
  failed: number;
  /** Tenants with enrollments that day. */
  activeTenants: number;
}

/** Tenants per lifecycle stage (TenantActivityStages). */
export interface TenantActivityStageCounts {
  neverEnrolled: number;
  dormant: number;
  new: number;
  declining: number;
  active: number;
  quiet: number;
}

/** One signed-up tenant. */
export interface TenantActivityTenantItem {
  tenantId: string;
  domainName: string;
  companyName?: string;
  /** Effective edition (TenantEditionNames). */
  edition: string;
  /** Lifecycle stage (TenantActivityStages). */
  stage: string;
  /** When the configuration row was created (the signup); absent on rows without the field. */
  onboardedAt?: string;
  /** Enrollment sessions started in the window. */
  enrollments: number;
  /** Enrollment sessions started in the previous window. */
  enrollmentsPrevious: number;
  /** Change against the previous window, whole percent; absent when the previous window had none. */
  trendPercent?: number;
  /** Of the window's enrollments, Succeeded when their day was aggregated. */
  succeeded: number;
  /** Of the window's enrollments, Failed when their day was aggregated. */
  failed: number;
  /** Succeeded / (Succeeded + Failed), whole percent; absent without a finished session. */
  successPercent?: number;
  /** Window days with enrollments. */
  activeDays: number;
  /** Enrollments per window day, oldest first; absent without enrollments in the window. */
  dailyEnrollments?: number[];
  /** First UTC day with sessions since signup ("yyyy-MM-dd"); absent when unknown — a signup before RowsFrom, or first sessions that only the counters have seen yet. */
  firstEnrollmentDay?: string;
  /** Latest UTC day with sessions ("yyyy-MM-dd"; a day after UsageDaysThrough when only the counters moved since); absent without any. */
  lastActiveDay?: string;
  /** When the tenant's counters last moved: an agent registration, a first success or an ingest batch — rarely a maintenance repair of the counter floors. Absent without counters. */
  lastCounterUpdateAt?: string;
  /** Enrollment sessions since signup (retention-independent counter). */
  lifetimeEnrollments: number;
  /** Sessions since signup that reached Succeeded. */
  lifetimeSucceeded: number;
  /** Events stored since signup. */
  lifetimeEvents: number;
  /** People with a portal visit in the window (counted in the home tenant of their token); absent without the sign-in history. */
  portalUsers?: number;
  /** Latest portal visit in the sign-in history (kept 90 days); absent without one or without the history. */
  lastPortalVisitAt?: string;
}

/** Platform totals of the window; the tenant rows add up to them. */
export interface TenantActivityTotals {
  /** Configuration rows with a domain: the signups that exist today. */
  signedUpTenants: number;
  /** Tenants with enrollments in the window. */
  activeTenants: number;
  /** Tenants with enrollments in the previous window. */
  activeTenantsPrevious: number;
  /** Change of the active tenants against the previous window, whole percent; absent when the previous window had none. */
  activeTenantsTrendPercent?: number;
  /** Enrollment sessions started in the window. */
  enrollments: number;
  /** Enrollment sessions started in the previous window. */
  enrollmentsPrevious: number;
  /** Change of the enrollments against the previous window, whole percent; absent when the previous window had none. */
  enrollmentsTrendPercent?: number;
  /** Of the window's enrollments, Succeeded when their day was aggregated. */
  succeeded: number;
  /** Of the window's enrollments, Failed when their day was aggregated. */
  failed: number;
  /** Succeeded / (Succeeded + Failed), whole percent; absent without a finished session. */
  successPercent?: number;
  /** Share of the window's enrollments that the 10 tenants with the most hold, whole percent; absent without enrollments. */
  top10SharePercent?: number;
  /** Tenants per lifecycle stage; every signed-up tenant is in exactly one. */
  stages: TenantActivityStageCounts;
  /** People with a portal visit in the window, summed over the tenants; absent without the sign-in history. */
  portalUsers?: number;
  /** Tenants with at least one such person; absent without the sign-in history. */
  portalTenants?: number;
}

/** Response of POST tenants/{tenantId}/admins: the created tenant member. */
export interface TenantAdminCreatedResponse {
  admin: TenantAdminRow;
}

/** One tenant member (Admin / Operator / Viewer) on the wire — the item of the bare-array GET tenants/{tenantId}/admins and the created member of the POST. Deliberately NOT the storage entity: the ITableEntity keys (partitionKey/rowKey/eTag/timestamp) that the pre-2026-08-31 wire carried are storage internals and were dropped from the contract (no consumer read them). */
export interface TenantAdminRow {
  /** Tenant ID (lowercase). */
  tenantId: string;
  /** User Principal Name (lowercase). */
  upn: string;
  isEnabled: boolean;
  addedDate: string;
  addedBy: string;
  /** Role: "Admin", "Operator", "Viewer". A null (legacy pre-role row) omits the key and means Admin. */
  role?: string;
  /** Whether this Operator can manage bootstrap tokens (only relevant for Operator). */
  canManageBootstrapTokens: boolean;
}

/** One pre-write config snapshot in GET config/{tenantId}/backups — metadata only, the raw EntityJson (clear-text secrets) is never returned. */
export interface TenantConfigBackupItem {
  /** The snapshot's RowKey (reverse-ticks + short guid) — the public backup id. */
  backupId: string;
  backupTakenAt: string;
  changedBy: string;
  /** Write path that triggered the snapshot (portal-put | plan | mcp-patch | ...). */
  source: string;
  /** Caller-provided intent, or null — the key is omitted when null. */
  reason?: string;
  /** Masked "old → new" change summary, or null when unparseable — the key is omitted when null. */
  diff?: Record<string, string>;
}

/** One entry of the tenant-config field schema (built by TenantConfigPatchService.BuildFieldsSchema). Serialized camelCase; null Format/Reason keys are omitted (WhenWritingNull) — the null and set cases are pinned by ConfigWireParityTests. */
export interface TenantConfigFieldSchema {
  name: string;
  type: string;
  format?: string;
  nullable: boolean;
  writable: boolean;
  reason?: string;
  gaOnly: boolean;
  revertProtected: boolean;
}

/** Error body of PATCH config/{tenantId}/fields when the patch was not applied (400/404/409/503/500): envelope prefix plus the pre-write backup id and, on a rolled-back write, the fields that drifted. */
export interface TenantConfigPatchFailedResponse {
  error: string;
  code: string;
  correlationId: string;
  /** Pre-write snapshot id when a backup was taken before the failure; absent otherwise. */
  backupId?: string;
  /** Fields whose post-write read-back differed from the intent (rolled back); absent otherwise. */
  drift?: string[];
}

export interface TenantConfigPatchOutcomeResponse {
  success: boolean;
  appliedFields: string[];
  /** Masked "old → new" summary, or null — the key is omitted when null. */
  diff?: Record<string, string>;
  /** Pre-write snapshot id, or null (no-op writes take no backup) — the key is omitted when null. */
  backupId?: string;
  /** True when the patch changed nothing (zero applied fields). */
  noOp: boolean;
}

/** Tenant-specific configuration stored in Azure Table Storage PartitionKey = TenantId RowKey = "config" */
export interface TenantConfiguration {
  /** Tenant ID (PartitionKey in Table Storage) */
  tenantId: string;
  /** Domain of the onboarding member's UPN (e.g. contoso.com), seeded once by the first member login and never from an external identity. The name the tenant is shown under and that transactional mails render. It decides nothing about identity: which tenant a sign-in name belongs to is asked of Microsoft Entra. */
  domainName: string;
  /** When the configuration was last updated */
  lastUpdated: string;
  /** Updated by (user email or system) */
  updatedBy: string;
  /** UPN of the member whose first login onboarded this tenant. Set once in HandleNewTenantDomainAsync alongside DomainName and never overwritten; an external identity (guest) never sets it. Activation promotes this UPN, and only this one, to Tenant Admin, so background jobs that mutate UpdatedBy (e.g. global rate-limit sync) cannot leak a sentinel or a last writer into the TenantAdmins table. Null on rows that pre-date the field: such a tenant gets no promotion on activation. */
  onboardedBy?: string | null;
  /** Version of the data processing agreement this tenant accepted — CurrentDpaVersion at that moment. Written once: with the onboarding when the first sign-in came through the get-started tick, otherwise when the portal's acceptance dialog is confirmed (DpaAcceptancePending). Never client-writable. Null on tenants onboarded before the field existed. */
  dpaVersion?: string | null;
  /** True while a tenant whose first sign-in skipped the get-started Terms + DPA tick has not confirmed them in the portal yet; the portal asks before anything else. Set only by the onboarding write, cleared by the acceptance endpoint. Tenants onboarded before the field existed never carry it, so they are never asked. */
  dpaAcceptancePending: boolean;
  /** UPN of the user who accepted the Terms + DPA for this tenant; null when DpaVersion is null. */
  dpaAcceptedBy?: string | null;
  /** When the Terms + DPA were accepted for this tenant; null when DpaVersion is null. */
  dpaAcceptedAt?: string | null;
  /** When a tenant admin finished the setup guide's recommended-settings step, applied or skipped. Written only by the setup-guide endpoint, never through the field patch. */
  setupGuideSettingsReviewedAt?: string | null;
  /** When a tenant admin finished the setup guide's hardware step; written like SetupGuideSettingsReviewedAt. */
  setupGuideHardwareReviewedAt?: string | null;
  /** When a tenant admin hid the setup guide from the dashboard for the whole tenant; null while it shows. The guide stays reachable from the help menu, which can bring it back. */
  setupGuideDismissedAt?: string | null;
  /** UPN of the admin who hid the setup guide; null when SetupGuideDismissedAt is null. */
  setupGuideDismissedBy?: string | null;
  /** Address used to reach this tenant about the service itself — a technical problem, a security matter, or a change that needs an administrator's attention. Editable by the tenant's own admins under Settings → Tenant → Contact. Seeded once at onboarding from the tenant's notification address if one was given, and never re-synced afterwards: from that point the value belongs to the tenant, and a later edit must not be overwritten by the onboarding source. Purpose-limited by design — service communication only. It is never used for marketing and never disclosed. Null means we have no way to reach this tenant, which is why enforcement actions cannot promise prior warning. */
  contactEmail?: string | null;
  /** Organization name behind this tenant, as the tenant's admins want it read by a support engineer — the counterpart of ContactEmail in the tenant's contact profile. Editable under Settings → Tenant → Contact. Optional on Community. Together with it is required at the self-service Pro entry point (trial start) so a paying tenant is reachable and identifiable for support; it is never a runtime gate on Pro features, and a GA plan assignment does not require it (the admin UI warns instead). Never derived from : the domain is a technical label, the company name is what the tenant tells us. Null means not provided. */
  companyName?: string | null;
  /** When this tenant was first onboarded: set to UtcNow when the tenant is created. Used for feedback eligibility checks (tenant must be old enough before prompting). */
  onboardedAt?: string | null;
  /** Client id of the Entra app registration this tenant is homed on. Drives which app mints Graph client-credential tokens and admin-consent URLs for the tenant, and which app the portal signs the tenant's users in with (via the auth/me "homedApp" field). Null = the legacy (pre-migration) app registration — the invariant for every tenant onboarded before the C4A8 move. Set to the primary client id at onboarding when the first login arrived via the primary app; flipped by a Global Admin after a tenant re-consents to the new app. Written only by onboarding and the app-homing flow; never writable through the field patch (TenantConfigPatchService.BaseDeniedFields). */
  homedAppClientId?: string | null;
  /** Client id observed in the most recent portal login token's audience — pure observability for the app-reg migration (which app a tenant's users actually arrive through), never used for routing decisions. Written on change only. */
  lastAuthClientId?: string | null;
  /** When LastAuthClientId last changed (i.e. logins arrive via that app since this instant). Null on rows that pre-date the field. */
  lastAuthClientIdSince?: string | null;
  /** The region Microsoft Entra ID publishes for this tenant in its sign-in metadata (tenant_region_scope, for example EU, NA or OC). Microsoft documents no fixed list of values, so the raw code is stored and nothing routes or gates on it. System-owned: written by the first login and the maintenance fill, never through the field patch. Null until looked up. */
  tenantRegionScope?: string | null;
  /** Microsoft's tenant_region_sub_scope next to TenantRegionScope: set only for US government community tenants (for example GCC), null otherwise. System-owned. */
  tenantRegionSubScope?: string | null;
  /** When Microsoft Entra ID first answered that it knows no tenant with this id (AADSTS90002 on the sign-in metadata), UTC. Operator metadata like the region: nothing gates on it. System-owned: set by the maintenance fill and the Global Admin tenant check, cleared by the next answer with metadata or a portal sign-in of the tenant's own users. Null while Entra knows the tenant. */
  entraTenantNotFoundSince?: string | null;
  /** When Microsoft Entra first refused this tenant's app token on an agent request, in the current episode. Only a suspicion: nothing is shown until GraphAccessRejectionConfirmedAt is set. System-owned, cleared by the next freshly issued token that carries an application permission. */
  graphAccessRejectedSince?: string | null;
  /** The Entra error of the rejection (for example AADSTS7000229), or NoApplicationRole for a token without any application permission; null when the response carried no code. System-owned. */
  graphAccessRejectedCode?: string | null;
  /** When a later rejection confirmed the suspicion: the tenant's agents get no validation and the portal shows its notice. System-owned, cleared by the next freshly issued token that carries an application permission. */
  graphAccessRejectionConfirmedAt?: string | null;
  /** When Intune Enrollment Validation first held back a device in the current episode because the optional DeviceManagementManagedDevices.Read.All permission is not granted. Only a suspicion: nothing is shown until IntuneDeviceBindingPermissionMissingConfirmedAt is set. System-owned, cleared by the next freshly issued token that carries the permission. */
  intuneDeviceBindingPermissionMissingSince?: string | null;
  /** When the missing DeviceManagementManagedDevices.Read.All permission was confirmed at least 15 minutes after the first held device: the portal shows its notice. System-owned, cleared by the next freshly issued token that carries the permission or once the validation is off. */
  intuneDeviceBindingPermissionMissingConfirmedAt?: string | null;
  /** When Cloud PC validation first rejected a device in the current episode because the optional CloudPC.Read.All permission is not granted. Only a suspicion: nothing is shown until CloudPcPermissionMissingConfirmedAt is set. System-owned, cleared by the next freshly issued token that carries the permission. */
  cloudPcPermissionMissingSince?: string | null;
  /** When the missing CloudPC.Read.All permission was confirmed at least 15 minutes after the first rejected device: the portal shows its notice. System-owned, cleared by the next freshly issued token that carries the permission or once the validation is off. */
  cloudPcPermissionMissingConfirmedAt?: string | null;
  /** Whether this tenant is disabled/suspended If true, users from this tenant cannot log in Default: false */
  disabled: boolean;
  /** Optional reason why the tenant was disabled Displayed to users attempting to log in */
  disabledReason?: string | null;
  /** Optional date/time until which the tenant is disabled If set and in the past, the tenant can be automatically re-enabled If null, the tenant remains disabled until manually re-enabled */
  disabledUntil?: string | null;
  /** Operator control: when true, the MCP (AI assistant) surface is closed for this tenant — its members cannot open an MCP session and no MCP call may read it as a target, delegated (MSP) reads included. Platform roles bypass it. Blocks only requests marked X-Client-Source: mcp; portal and direct API use with a personal token are unaffected. Global Admin only. Default: false */
  mcpDisabled: boolean;
  /** Optional reason why MCP access was disabled. Shown to the caller in the 403 response. */
  mcpDisabledReason?: string | null;
  /** How many MCP client registrations this tenant may hold. Null = the platform default (one); set by a Global Admin on request, 1-10. Global-Admin-only (TenantConfigPatchService.GaOnlyFields). */
  mcpClientRegistrationLimit?: number | null;
  /** Operator control: the tenant withdrew its instruction for detection-improvement analysis (DPA purpose 4). Platform-role reads without a tenant filter leave its sessions out (DetectionOptOutService); a read that names the tenant or one of its sessions still works and is marked support-only. Aggregates, retention and maintenance are unaffected. Global Admin only. Default: false */
  detectionImprovementOptOut: boolean;
  /** Optional operator note for DetectionImprovementOptOut, e.g. the support ticket and its date. */
  detectionImprovementOptOutReason?: string | null;
  /** Operator control: the tenant is out of the peer benchmark. It sees no comparison, Global Admins included, and contributes no values to the comparisons of other organizations; the next computation removes its stored figures. For a contract that requires it and for operator, demo and test tenants. Global Admin only. Default: false */
  peerBenchmarkExcluded: boolean;
  /** Operator control: the tenant sees its own peer benchmark but contributes no values to the comparisons of other organizations. Its own figures include its virtual machines, and every group uses the 60-day window with at least 10 succeeded enrollments. For a demo tenant whose enrollments run on virtual machines. PeerBenchmarkExcluded wins when both are set. Global Admin only. Default: false */
  peerBenchmarkViewOnly: boolean;
  /** Optional operator note for PeerBenchmarkExcluded or PeerBenchmarkViewOnly, e.g. the contract, the ticket or the demo. */
  peerBenchmarkExcludedReason?: string | null;
  /** Optional per-tenant override for the device (agent/cert) API rate limit. If null, the effective limit is the global AdminConfiguration.GlobalRateLimitRequestsPerMinute. If set, this value takes precedence. Global-Admin-only (TenantConfigPatchService.GaOnlyFields). */
  customRateLimitRequestsPerMinute?: number | null;
  /** Optional per-tenant override for the user (portal/JWT) API rate limit applied to standard users (Tenant Admins, Operators, Viewers). If null, the effective limit is the global AdminConfiguration.UserRateLimitRequestsPerMinute. Global-Admin-only. Note: Global Admins are rate-limited by the global GlobalAdminRateLimitRequestsPerMinute (cross-tenant), so this override does not apply to them. */
  customUserRateLimitRequestsPerMinute?: number | null;
  /** Tenant plan tier. Determines default API rate limits and feature gates. Write-side values: "community", "pro". The legacy stored values "enterprise" (resolves to Pro) and "free" (resolves to Community) remain readable — see FeatureEntitlementCatalog. Managed by Global Admins. */
  planTier: string;
  /** End of the tenant's Pro trial (UTC). While this is in the future the tenant's effective edition is Pro regardless of PlanTier. Null = no trial. Expiry degrades the tenant to Community at read time — no timer involved. */
  trialExpiresUtc?: string | null;
  /** When the tenant's Pro trial was started (UTC). Informational/audit only. */
  trialStartedUtc?: string | null;
  /** Whether the tenant has used its one self-service trial. Once true, further trials can only be granted by a Global Admin via the plan management endpoint (which does not reset this flag). */
  trialConsumed: boolean;
  /** Who granted/started the trial (UPN of the self-service caller or the Global Admin). */
  trialGrantedBy?: string | null;
  /** When the tenant's EFFECTIVE edition last dropped Pro → Community via the plan endpoint (UTC). Anchors the retention downgrade grace period: for RetentionDowngradeGraceDays after losing Pro the retention cap stays at the Pro value so a downgrade (e.g. non-payment) does not immediately hard-delete data older than the Community cap. Trial expiry needs no write — TrialExpiresUtc itself is the anchor there. Cleared whenever the tenant becomes effectively Pro again. Backend-only: not delivered to the agent (no ConfigVersion impact). */
  proDowngradedUtc?: string | null;
  /** Global-Admin override of the delegated ("MSP") tenant slot limit — how many distinct customer tenants users homed in this tenant may manage. Null = the plan entitlement applies (Community 0, Pro 2); a value applies regardless of edition (pre-provisioning a package), while USING delegation still requires Pro. Mutable only via the plan endpoint. Backend-only: not delivered to the agent (no ConfigVersion impact). */
  maxDelegatedTenantsOverride?: number | null;
  /** Global-Admin override of the tenant's MCP usage plan — the NAME of a SectionUsagePlans plan (AdminConfiguration.PlanTierDefinitionsJson), e.g. "msp". Applies to the WHOLE tenant: every member's default user plan (a per-user McpUsers override still wins) AND the organization-wide windows. Null/blank = the edition default (community/pro). Does NOT change the edition — Pro feature gates stay on PlanTier. Mutable only via the plan endpoint (validated against the plan definitions there). Backend-only: not delivered to the agent (no ConfigVersion impact). */
  mcpUsagePlanOverride?: string | null;
  /** Sales/support bookkeeping: whether this tenant PAYS for its plan (as opposed to a Pro tier assigned by support, a trial, or Pro conferred by a managing tenant). Carries NO entitlement — the effective edition is resolved from PlanTier/TrialExpiresUtc/ManagedByProTenantId only. Mutable only via the plan endpoint (Global Admin); shown in the operator tenant list, never in feature flags or any customer-facing surface. Backend-only: not delivered to the agent (no ConfigVersion impact). */
  payingCustomer: boolean;
  /** READ-TIME PROJECTION, NEVER STORED: the permanent-Pro tenant that currently manages this tenant through a self-service delegation (member of that tenant's owned msp-{tid} Tenant Group), or null. Populated by the backend's configuration loader on every read path from the Tenant Groups index; the table repository has no column for it and the patch endpoint denies it. While set, the tenant's effective edition is Pro with source "msp" (no delegation right of its own) — the delegation ending, the managing tenant losing its permanent Pro tier, or its offboarding all revert this automatically because nothing is written here. Not delivered to the agent (no ConfigVersion impact). */
  managedByProTenantId?: string | null;
  /** Hardware whitelist: Allowed manufacturers (supports wildcards like "Dell*") Comma-separated list */
  manufacturerWhitelist: string;
  /** Hardware whitelist: Allowed models (supports wildcards like "Latitude*") Comma-separated list Default: "*" (all models allowed) */
  modelWhitelist: string;
  /** Whether to validate devices against Intune Autopilot device registration Requires Graph API integration (admin consent for DeviceManagementServiceConfig.Read.All) */
  validateAutopilotDevice: boolean;
  /** Whether to validate devices against Intune Corporate Device Identifiers (manufacturer + model + serial number, read from importedDeviceIdentities). Requires Graph API integration (admin consent for DeviceManagementServiceConfig.Read.All) */
  validateCorporateIdentifier: boolean;
  /** Whether to validate devices against the Windows Autopilot device preparation "Device association" catalog via Graph (tenantAssociatedDevices, serial number match). One of the accepting methods of the device-validation gate, evaluated after the Autopilot and Corporate Identifier lookups (see SecurityValidator). Device association is GA since 2026-08-25; associated devices are marked corporate-owned by Intune itself, so no corporate identifier exists for them. Requires the same Graph permission as the other validators (DeviceManagementServiceConfig.Read.All). */
  validateDeviceAssociation: boolean;
  /** Whether to validate Windows 365 Cloud PCs as a fallback when the Autopilot / Corporate Identifier lookups miss. Cloud PCs are provisioned by the Windows 365 service and are structurally never Autopilot-registered; this validator instead resolves the Intune device id from the (chain-validated) MDM client certificate's Subject CN and requires a matching cloudPC object (virtualEndpoint/cloudPCs, managedDeviceId eq CN) in the tenant. Only service-provisioned Cloud PCs have such an object, so no other enrolled device can pass this stage. Requires the optional Graph permission CloudPC.Read.All (feature "W365CloudPcValidation" in the grant script). */
  validateCloudPcDevice: boolean;
  /** Intune Enrollment Validation: the last accepting method of the device-validation gate. Resolves the Intune managedDevice id carried in the agent client certificate's Subject CN against this tenant's own managedDevices inventory and admits the device when it is an enrolled device of the tenant, without any pre-registration (Autopilot hash, corporate identifier, device association). Evaluated only when no earlier validator admitted the device. Requires the optional Graph permission DeviceManagementManagedDevices.Read.All (feature "IntuneDeviceBinding" in the grant script). */
  validateIntuneDeviceBinding: boolean;
  /** Emergency bypass for agent security gate (Global Admin use only). If true, agent requests are accepted even when no device validation is enabled (see HasAnyDeviceValidation). Default: false */
  allowInsecureAgentRequests: boolean;
  /** Data retention period in days Sessions and events older than this will be deleted by the daily maintenance job Default: 90 days */
  dataRetentionDays: number;
  /** Session inactivity timeout in hours. Once an "InProgress" session is idle past this, the maintenance sweep reclassifies it out of "InProgress" (see tasks/enrollment-status-reclassification.md): if Device Setup already finished it becomes AwaitingUser (non-terminal), otherwise it eventually settles as the terminal, non-failure Incomplete state once SessionGraceHours elapses — it is NOT counted as a failure. This prevents stalled sessions from running indefinitely and skewing statistics. Recommended: Use the same value as your ESP (Enrollment Status Page) timeout Default: 5 hours */
  sessionTimeoutHours: number;
  /** Grace window in hours for a session that reached the inactivity timeout with Device Setup already provisioned but no completion signal yet (tasks/enrollment-status-reclassification.md). At SessionTimeoutHours such a session becomes AwaitingUser (non-terminal) instead of Failed; only after this window elapses without a completion does it graduate to the terminal, non-failure Incomplete state. 0 (default) = auto-derive: AbsoluteMaxSessionHours + buffer (= 48h + 3h = 51h with defaults). The grace is always floored at the agent's absolute session-age cap plus buffer — until that cap fires the agent may still be legitimately enrolling, and because the cap is silent to the backend anything still quiet past cap+buffer is provably dead. A non-zero value acts as an override but can only raise the effective grace above that floor, never below it (see EnrollmentTimeoutClassifier.ResolveGraceHours). */
  sessionGraceHours: number;
  /** Maximum decompressed ingest-batch payload size in MB, enforced on the JSON-array ingest path (/api/agent/telemetry) — DoS/memory-exhaustion protection. The property name is historical (from the removed V1 NDJSON path); scope is shape-agnostic. Default: 5 MB. Table-only setting (not editable via the tenant-config public API). */
  maxNdjsonPayloadSizeMB: number;
  /** Enable Performance Collector (CPU, memory, disk, network monitoring) Generates ~1 event per interval - can create significant traffic Default: true */
  enablePerformanceCollector: boolean;
  /** Performance collector interval in seconds Default: 30 seconds */
  performanceCollectorIntervalSeconds: number;
  /** Seconds to wait for the Windows Hello wizard after ESP exit (range 30..3600). Values up to 300 keep the built-in 300 s Hello window; larger values extend it. Default: 300 seconds */
  helloWaitTimeoutSeconds: number;
  /** Maximum consecutive authentication failures (401/403) before the agent shuts down. null = use default (5). 0 = disabled (retry forever). */
  maxAuthFailures?: number | null;
  /** Maximum time in minutes the agent keeps retrying after the first auth failure. null = use default (0 = disabled, only MaxAuthFailures applies). */
  authFailureTimeoutMinutes?: number | null;
  /** Maximum agent lifetime in minutes. Safety net to prevent zombie agents. null = use default (360 = 6 hours). 0 = disabled (no lifetime limit). */
  agentMaxLifetimeMinutes?: number | null;
  /** Absolute per-session age cap in hours enforced by the agent's emergency break (Program.Guards.CheckSessionAgeEmergencyBreak → AgentConfiguration.AbsoluteMaxSessionHours). null = agent default (48). Mirrored here so the backend can derive the session-grace floor from the same value: the timeout grace is never shorter than this cap + buffer. NOTE: the agent still reads its own AbsoluteMaxSessionHours today; wiring this override down to the agent config response is a follow-up so the two stay in lockstep. */
  absoluteMaxSessionHours?: number | null;
  /** Whether to self-destruct after enrollment completion (remove Scheduled Task and all files). null = use agent default (true). */
  selfDestructOnComplete?: boolean | null;
  /** Preserve logs during self-destruct. null = use agent default (false). */
  keepLogFile?: boolean | null;
  /** Whether to reboot the device after enrollment completes. null = use agent default (false). */
  rebootOnComplete?: boolean | null;
  /** Delay in seconds before the reboot is initiated (shutdown.exe /r /t X). null = use agent default (10 seconds). */
  rebootDelaySeconds?: number | null;
  /** Whether to enable geo-location detection (queries external IP service). null = use agent default (true). */
  enableGeoLocation?: boolean | null;
  /** NTP server address for time check during enrollment. The initializer is the same value the table read maps a blank cell to and the agent falls back to, so a fresh configuration, a stored one and the manifest default agree (D-216). */
  ntpServer: string;
  /** Whether to automatically set the device timezone based on IP geolocation. Requires EnableGeoLocation to be true. Uses tzutil /s to apply. null = use agent default (false). */
  enableTimezoneAutoSet?: boolean | null;
  /** Whether to set the Delivery Optimization group ID (DOGroupId policy value) from a network fingerprint: a deterministic GUID derived from the default gateway's IP and MAC address, so devices on the same local network peer with each other (byte layout is RealmJoin-compatible). Only takes effect with DO Download Mode = Group (2); existing DOGroupId/DOGroupIdSource policies (Intune/GPO) are never overwritten. null = use agent default (false). */
  enableDoGroupIdAutoSet?: boolean | null;
  /** Whether to write a match log for every IME log line matched by a pattern. When true, the agent writes to the default path Constants.ImeMatchLogPath. null = use agent default (false). */
  enableImeMatchLog?: boolean | null;
  /** Whether the agent writes a local gather-rule evaluation trace file so customers can diagnose rules that produce no timeline events (scope skips, on_change suppression, empty collector results, logparser details). When true, the agent writes to Constants.GatherRuleDebugLogPath. The trace never leaves the device. null = use agent default (false). */
  enableGatherRuleDebugLog?: boolean | null;
  /** Continue-Anyway observation mode: when true AND the ESP profile allows "Continue anyway", a Device-phase ESP terminal failure (AccountSetup never entered) does not fail the session immediately — the agent keeps monitoring for up to 60 minutes and completes with an esp-soft-failure marker once the DAD-validated real-user desktop (plus the Hello gate) proves the user continued; an expired window fails with the original esp_terminal_failure. Operator-set only (not exposed in the tenant admin UI). null = use agent default (false). */
  enableEspContinueAnywayObservation?: boolean | null;
  /** Log verbosity level override for this tenant's agents. null = use agent default ("Info"). Values: "Info", "Debug", "Verbose", "Trace". */
  logLevel: string;
  /** Maximum events per upload batch. null = use agent default (100). */
  maxBatchSize?: number | null;
  /** Whether to show a visual enrollment summary dialog to the end user after enrollment completes (success or failure). null = use agent default (false). */
  showEnrollmentSummary?: boolean | null;
  /** Auto-close timeout in seconds for the enrollment summary dialog. null = use agent default (60). 0 = no auto-close. */
  enrollmentSummaryTimeoutSeconds?: number | null;
  /** Optional URL to a branding image displayed as a banner at the top of the enrollment summary dialog. Expected size: 540 x 80 px. Larger images will be center-cropped. */
  enrollmentSummaryBrandingImageUrl: string;
  /** Maximum time in seconds the agent retries launching the enrollment summary dialog when the user's desktop is locked by a credential UI (e.g. Windows Hello). null = use agent default (120). 0 = no retry (single attempt). */
  enrollmentSummaryLaunchRetrySeconds?: number | null;
  /** Whether to show PowerShell script stdout in the web UI. When false, only stderr (error output) is visible for troubleshooting. stdout may contain sensitive data (credentials, tokens). Default true (show stdout). Data is always collected regardless of this setting. */
  showScriptOutput?: boolean | null;
  /** Whether the LocalAdminAnalyzer is enabled for this tenant's devices. null = use agent default (true). */
  enableLocalAdminAnalyzer?: boolean | null;
  /** Whether the SoftwareInventoryAnalyzer is enabled for this tenant's devices. null = off (the agent config and the feature flags both read null as false). */
  enableSoftwareInventoryAnalyzer?: boolean | null;
  /** Whether the IntegrityBypassAnalyzer is enabled for this tenant's devices. null = use agent default (true). */
  enableIntegrityBypassAnalyzer?: boolean | null;
  /** Whether the RealmJoin watcher is enabled for this tenant's devices. RealmJoin enrollment-package tracking is off by default; enable only for tenants that deploy via RealmJoin. null = use agent default (false). */
  enableRealmJoinWatcher?: boolean | null;
  /** Whether the ConfigMgr watcher is enabled for this tenant's devices: the agent reports whether the Configuration Manager client is installed (service state, version, site code). Off by default; enable for tenants that co-manage with ConfigMgr. null = use agent default (false). */
  enableConfigMgrWatcher?: boolean | null;
  /** Whether to keep the device awake during the User-ESP (AccountSetup) phase for this tenant's devices. Prevents idle standby/sleep from stalling app installs / account provisioning; reboots are unaffected. Off by default. null = use agent default (false). */
  keepAwakeDuringUserEsp?: boolean | null;
  /** Whether to detect a SYSTEM console opened during enrollment (Shift+F10 OOBE bypass) for this tenant's devices. Gates the live ConsoleBypass watcher + the startup prefetch scanner. On by default (opt-out); tenants that knowingly use Shift+F10 for support can disable it. null = use agent default (true). */
  enableConsoleBypassDetection?: boolean | null;
  /** JSON-serialized list of additional local accounts that are expected on a newly enrolled device (merged with the built-in entries on the agent). An entry is an account name or a glob (*, ?), allowed in any role; name|user allows the account only while it is not a member of the local Administrators group. Grammar and built-ins: LocalAdminAllowList. Example: ["SupportAdmin", "adm-*", "kiosk|user"] */
  localAdminAllowedAccountsJson: string;
  /** Per-tenant ADDITIVE enable for OOBE Bootstrap Sessions (Global Admin only). The Pro plan includes the feature regardless of this flag; for Community tenants this is the on-request escape hatch. Effective value = plan-included OR this flag — resolved via TenantEntitlementService.IsBootstrapEnabled (backend); when effectively false, the feature is hidden in the UI and all bootstrap API endpoints reject requests. */
  bootstrapTokenEnabled: boolean;
  /** Whether the Unrestricted Mode feature is available for this tenant (the Pro-plan on-request gate). When false (default), the Unrestricted Mode section is hidden in the tenant settings UI and UnrestrictedMode cannot be activated by tenant admins. Only configurable by Global Admins. */
  unrestrictedModeEnabled: boolean;
  /** When effective, agent guardrails are relaxed: all registry paths, WMI queries, and commands are allowed via GatherRules. File paths and diagnostics paths are allowed except C:\Users. Default: false. Can only be toggled by tenant admins when UnrestrictedModeEnabled is true. EFFECTIVE only while the tenant's edition is Pro (read-time re-gate, fail-closed on trial expiry/downgrade) — see TenantEntitlementService.IsUnrestrictedModeActive. */
  unrestrictedMode: boolean;
  /** When enabled, tenant member roles (Admin / Operator / Viewer) may also be granted via Entra ID app-role assignments on the application's Enterprise App (the "roles" claim in the user's token), in addition to the TenantAdmins table. Resolution is table-first: an explicit TenantAdmins entry always overrides a claim-derived role (e.g. to grant an Operator CanManageBootstrapTokens). The platform-wide GlobalAdmin role is never derived from claims. Off by default — per-tenant opt-in. Backend-only setting: not delivered to the agent (no ConfigVersion impact). */
  entraAppRolesEnabled: boolean;
  /** JSON-serialized list of tenant-specific additional log paths/wildcards to include in the diagnostics ZIP package (additive to global paths). Each entry: { "path": "...", "description": "...", "isBuiltIn": false } */
  diagnosticsLogPathsJson: string;
  /** Azure Blob Storage Container SAS URL for diagnostics package upload. Used only when DiagnosticsUploadDestination is "CustomerSas". Each tenant provides their own container — data stays in the customer's storage. If null or empty (and destination is CustomerSas), diagnostics upload is disabled. */
  diagnosticsBlobSasUrl: string;
  /** When to upload diagnostics packages: "Off", "Always", "OnFailure". Applies to both destinations. Default: "Off" */
  diagnosticsUploadMode: string;
  /** Where diagnostics packages should be uploaded: "CustomerSas" (default) — customer's own storage account via the SAS URL in . Preserves existing behaviour; no data leaves the customer's Azure tenant boundary."Hosted" — opt-in only. Blobs land in the backend's storage account under {tenantId}/AgentDiagnostics-...zip in the container. Requires an explicit admin click in the tenant settings UI with a clearly-marked "data leaves your tenant" disclosure — never set silently. Default "CustomerSas" so existing tenants without the field set behave identically to today and customer data is never silently routed to hosted storage. */
  diagnosticsUploadDestination: string;
  /** Whether the agent should send Trace-severity events to the backend. Trace events capture key agent decisions for backend-side troubleshooting. Default: true (on in preview). Can be disabled per tenant to reduce traffic. */
  sendTraceEvents: boolean;
  /** Provider of the legacy single webhook (int form of WebhookProviderType, 0 = none). Only read when NotificationChannelsJson is empty — see GetNotificationChannels. */
  webhookProviderType: number;
  /** URL of the legacy single webhook. Only read when NotificationChannelsJson is empty. */
  webhookUrl: string;
  /** Send a webhook notification when enrollment succeeds. Default: true. */
  webhookNotifyOnSuccess: boolean;
  /** Send a webhook notification when enrollment fails. Default: true. */
  webhookNotifyOnFailure: boolean;
  /** Send a webhook notification when a device is rejected by the hardware whitelist. Default: false (opt-in). */
  webhookNotifyOnHardwareRejection: boolean;
  /** Send a webhook notification when an enrollment starts (session registration on the backend). Opt-in: default false to avoid surprising existing tenants with a notification storm. */
  webhookNotifyOnStart: boolean;
  /** Custom HTTP request headers (JSON object: { "Header-Name": "value", ... }) sent with every generic-webhook POST. Used for API-key authentication against ticketing systems / SMTP gateways. Only applied when the provider is GenericJson. Restricted headers (Host, Content-Length, Content-Type, etc.) are ignored — see GetCustomHeaders. */
  webhookCustomHeadersJson: string;
  /** Named notification channels as a JSON array (camelCase, see NotificationChannel). Supersedes the single WebhookUrl/WebhookProviderType pair: each channel carries its own provider, URL, custom headers and per-event opt-in toggles, and analyze rules can target specific channels by id. Null/empty = tenant not migrated yet — GetNotificationChannels then synthesizes one channel from the legacy fields so existing tenants keep their exact behavior without a data migration. */
  notificationChannelsJson: string;
  /** Target enrollment success rate as a percentage (e.g. 95.0 = 95%). null = SLA tracking disabled for this tenant. */
  slaTargetSuccessRate?: number | null;
  /** Target maximum enrollment duration in minutes (P95 threshold). Sessions exceeding this are considered SLA violators. */
  slaTargetMaxDurationMinutes?: number | null;
  /** Target app install success rate as a percentage (e.g. 98.0 = 98%). Only evaluated when enough installs exist (20+). */
  slaTargetAppInstallSuccessRate?: number | null;
  /** Send notification when enrollment success rate drops below threshold. */
  slaNotifyOnSuccessRateBreach: boolean;
  /** Warning threshold for success rate notifications. Defaults to SlaTargetSuccessRate when null. Allows a separate warning level (e.g. target 99%, notify at 95%). */
  slaSuccessRateNotifyThreshold?: number | null;
  /** Send notification when P95 enrollment duration exceeds SlaTargetMaxDurationMinutes. */
  slaNotifyOnDurationBreach: boolean;
  /** Send notification when app install success rate drops below SlaTargetAppInstallSuccessRate. */
  slaNotifyOnAppInstallBreach: boolean;
  /** Send notification when consecutive enrollment failures reach the threshold. */
  slaNotifyOnConsecutiveFailures: boolean;
  /** Number of consecutive enrollment failures that triggers a notification. Default: 5. */
  slaConsecutiveFailureThreshold: number;
}

/** One manifest blob under a session (GetTenantDeletionManifests). */
export interface TenantDeletionManifestItem {
  manifestId: string;
  sizeBytes: number;
  /** Blob last-modified, pre-formatted round-trip ("o"). */
  lastModifiedUtc: string;
}

/** One session grouping in the deletion-manifest tree (GetTenantDeletionManifests). */
export interface TenantDeletionManifestSessionNode {
  sessionId: string;
  manifestCount: number;
  /** Newest manifest timestamp under this session, pre-formatted round-trip ("o"). */
  latestManifestUtc: string;
  manifests: TenantDeletionManifestItem[];
}

/** One backend address the devices of a tenant reported to. The server keeps the entry from what it sees itself: the host a request arrived at. Only the agent version and the fallback reason are words of the device. */
export interface TenantDeviceEndpointItem {
  tenantId: string;
  /** Host name of the address, lower case. */
  host: string;
  /** When a device of the tenant last registered a session at this address, or last uploaded the notice that it moved here (UTC). */
  lastSeenAt: string;
  /** Agent version of that device; absent when it named none. */
  lastAgentVersion?: string;
  /** When a device last arrived at this address because its preferred address did not work (UTC). Absent when that never happened. A run in which no address answered at start is not counted: it says nothing about the preferred address. */
  lastFallbackAt?: string;
  /** Why that device left its preferred address: a word of the EndpointFallbackReason class, open set. */
  lastFallbackReason?: string;
}

/** One domain of TenantDomainsResponse. */
export interface TenantDomainItem {
  /** The domain, lowercase. */
  domain: string;
  /** Where it was seen (TenantDomainSources), in that vocabulary's order. */
  sources: string[];
  /** Entra's answer for it (TenantDomainEntraAnswers). */
  entra: string;
}

/** Response of GET global/tenants/{tenantId}/domains: the domains the platform's own data shows for a tenant, each checked against Microsoft Entra. Never the tenant's complete list: a domain nobody signed in with and no device reported is missing. */
export interface TenantDomainsResponse {
  tenantId: string;
  /** Domains Entra does not deny to this tenant first, the onmicrosoft.com ones at their top, then the rest alphabetically; domains Entra names another tenant or no tenant for come last. */
  domains: TenantDomainItem[];
  /** Device records (one per session) whose Autopilot profile was read. */
  deviceRecordsRead: number;
  /** True when the read stopped at its limit, so a domain only older devices reported can be missing. */
  deviceRecordsCapped: boolean;
}

/** Read-time entitlement surface of the resolved edition. */
export interface TenantFeatureEntitlements {
  retentionCapDays: number;
  /** Absent when the platform default applies. */
  userRateLimitPerMinute?: number;
  delegatedAdminAllowed: boolean;
  mcpUsagePlan: string;
  /** Effective delegated (MSP) tenant slot limit (override or plan entitlement); 0 = no delegation. */
  maxDelegatedTenants: number;
}

/** Response of GET config/{tenantId}/feature-flags: the member-readable subset of the tenant configuration — UI display toggles, feature switches and the read-time edition/entitlement surface. Adding a field here is a deliberate decision that the field is non-sensitive (no webhook URLs, SAS tokens, allowlists, addresses). */
export interface TenantFeatureFlagsResponse {
  /** EFFECTIVE bootstrap availability (Pro includes it; the GA flag is the additive Community enable) — field name kept for web compatibility. */
  bootstrapTokenEnabled: boolean;
  /** Whether an on-demand diagnostics upload can succeed right now (mode not Off + usable destination). Deliberately no destination detail. */
  diagnosticsUploadConfigured: boolean;
  /** At least one device-validation method is enabled (HasAnyDeviceValidation); false drives the "agent ingestion is blocked" dashboard banner. */
  deviceValidationEnabled: boolean;
  /** Microsoft Entra has kept refusing the tenant's app token, so agents get no validation; drives the "enrollment monitoring is interrupted" notice. Boolean only, no error detail. */
  graphAccessRejected: boolean;
  /** Only with GraphAccessRejected: the refusal says the enterprise application is missing from the tenant, which selects the concrete notice text. */
  graphAccessAppMissing: boolean;
  /** Intune Enrollment Validation is on, kept devices out, and still lacks DeviceManagementManagedDevices.Read.All after 15 minutes; drives the dashboard notice. Boolean only. */
  intuneDeviceBindingPermissionMissing: boolean;
  /** Cloud PC validation is on, rejected devices, and still lacks CloudPC.Read.All after 15 minutes; drives the dashboard notice. Boolean only. */
  cloudPcPermissionMissing: boolean;
  /** The validations with a confirmed missing permission are all the switched-on ones, so no device can be validated; selects the notice text. */
  addOnPermissionMissingBlocksAll: boolean;
  /** Dual app-reg self-service migration: consent flow targets the NEW app registration. Non-sensitive — exposes no client ids. */
  appHomingFunnelActive: boolean;
  showScriptOutput: boolean;
  enableSoftwareInventoryAnalyzer: boolean;
  enableIntegrityBypassAnalyzer: boolean;
  /** EFFECTIVE gather-rule unrestricted mode (Pro edition + GA gate + tenant toggle). */
  unrestrictedMode: boolean;
  /** Resolved edition, lowercase ("community" / "pro"). */
  edition: string;
  /** Why: "community" | "plan" (own Pro tier) | "trial" | "msp" (Pro conferred by the managing tenant — shown as "Pro (MSP)"). */
  editionSource: string;
  isTrial: boolean;
  /** Absent unless the tenant is on an active trial. */
  trialExpiresUtc?: string;
  trialAvailable: boolean;
  /** Whether a contact address is stored (boolean only — the address stays admin-gated). */
  contactEmailSet: boolean;
  /** Whether a company name is stored (boolean only — the value stays admin-gated). */
  companyNameSet: boolean;
  /** Setup guide: the recommended-settings step is done (finished in the guide, or the settings are already on). */
  setupGuideSettingsDone: boolean;
  /** Setup guide: the hardware step is done (finished in the guide, or the whitelist differs from the default). */
  setupGuideHardwareDone: boolean;
  /** Setup guide: a tenant admin hid it from the dashboard for the whole tenant. */
  setupGuideDismissed: boolean;
  /** Whether the tenant ever registered an enrollment session. Omitted when unknown: not read while the setup guide is hidden, or the read failed. The guide shows only on an explicit false. */
  hasEnrollmentSessions?: boolean;
  /** The caller sees the peer benchmark: the platform switch is on or the caller is a Global Admin, and the tenant is not excluded from it. */
  peerBenchmarkVisible: boolean;
  entitlements: TenantFeatureEntitlements;
}

/** A Tenant Group: an app-internal named bundle of tenants. A delegated admin assigned to the group (see TenantGroupAssignment) gains read scope to every tenant in TenantIds. Adding a tenant to the group grants it to all assignees at once. */
export interface TenantGroup {
  groupId: string;
  name: string;
  createdBy: string;
  createdAt: string;
  /** Tenant IDs (lowercase) in this group. */
  tenantIds: string[];
  /** Number of UPNs assigned to this group (== Assignees.Count). */
  assigneeCount: number;
  /** The UPNs assigned to this group (for the management UI). */
  assignees: TenantGroupAssignment[];
  /** The managing tenant that owns this self-service group (msp-{tenantId}); null for operator-created groups. */
  ownerTenantId?: string;
  /** Operator-created groups only: the name a managed customer sees for this access instead of the neutral "Platform support"; absent when none is set. The group name itself never reaches a customer. */
  customerLabel?: string;
}

/** One UPN→group assignment. PK=UPN, RK=groupId in storage. */
export interface TenantGroupAssignment {
  upn: string;
  groupId: string;
  /** Constants.DelegatedRoles: "DelegatedReader" (default) or "DelegatedAdmin". */
  role: string;
  isEnabled: boolean;
  assignedBy: string;
  assignedAt: string;
}

/** Response of GET global/tenant-groups: every group with tenants + assignees. */
export interface TenantGroupListResponse {
  groups: TenantGroup[];
}

/** One person with access, nested in TenantManagerItem. */
export interface TenantManagerAssignee {
  upn: string;
  role: string;
  isEnabled: boolean;
}

/** One party that can read the caller's tenant, nested in TenantManagerListResponse. */
export interface TenantManagerItem {
  /** The Tenant Group conferring the access; absent for direct operator grants. */
  groupId?: string;
  /** The managing tenant that owns the group (self-service); absent for operator-created groups and direct grants. */
  ownerTenantId?: string;
  ownerDomain?: string;
  /** The owned group's name for a self-service delegation; for an operator group its customer label, else the neutral "Platform support" (always for direct operator grants) — internal group names never reach a customer. */
  name: string;
  /** self-service | operator */
  source: string;
  assignees: TenantManagerAssignee[];
  sinceUtc?: string;
  /** True when the caller (the managed tenant's admin) may end this access here. */
  revocable: boolean;
}

/** Response of GET delegations/managers: who manages the caller's tenant. */
export interface TenantManagerListResponse {
  tenantId: string;
  managers: TenantManagerItem[];
}

export interface TenantMetrics {
  total: number;
  active7Days: number;
  active30Days: number;
}

/** Snapshot of a tenant's custom rule row written by the offboarding handler during Phase 2.D-archive, BEFORE the original row is safe-wiped. Survives forever so a Global Admin can review (and selectively delete) the tenant's custom rules from /admin/customs-archive after offboarding completes. Storage layout (see PR3.B plan §3.2): PartitionKey: "{normalizedTenantId}_{historyRowKey}". One partition per offboarding run — Re-Re-Offboarding produces a fresh, immutable partition each time so multiple runs co-exist without RowKey collisions.RowKey: "{originalTable}_{base64url(originalRowKey)}". The table-name prefix disambiguates collisions across the three rules tables; the base64url encoding of avoids the Azure-Tables RowKey-forbidden characters (#, ?, /, \, control chars). */
export interface TenantOffboardingCustomsArchiveEntry {
  /** "{normalizedTenantId}_{historyRowKey}". */
  partitionKey: string;
  /** "{originalTable}_{base64url(originalRowKey)}". */
  rowKey: string;
  tenantId: string;
  /** One of GatherRules / AnalyzeRules / ImeLogPatterns. */
  originalTable: string;
  originalPartitionKey: string;
  /** Original RowKey verbatim — base64url-encoded into RowKey's suffix. */
  originalRowKey: string;
  /** JSON dump of every property on the source row (excluding system properties). The full body is small enough to fit in a single Azure Table string property (64 KB limit; observed rule bodies are well under 4 KB). If a future rule type ever exceeds that, an EntityJsonBlobUrl overflow pointer can be added — not part of this PR. */
  entityJson: string;
  /** Cross-reference to the OffboardingHistory row for the run. */
  historyRowKey: string;
  archivedAt: string;
  /** Constant "TenantOffboardingHandler" in production. Test fakes may override. */
  archivedBy: string;
}

/** Body of GET global/tenants/{tenantId}/offboarding — the tenant's current offboarding record for the admin tenant editor. Status is the marker's status (the anchor every HTTP decision keys on); the history fields describe the run behind it. A Failed record carries FailedPhase so the operator sees what to expect from a retry before starting one. */
export interface TenantOffboardingStatusResponse {
  tenantId: string;
  status: string;
  historyRowKey: string;
  initiatedAt: string;
  initiatedBy: string;
  /** Queue dequeue attempts plus operator retries of this run. */
  retryCount: number;
  earliestProcessingAt?: string;
  drainCompletedAt?: string;
  completedAt?: string;
  failedAt?: string;
  failedPhase?: string;
  errorMessage?: string;
}

/** Body of POST rules/gather/test-pattern. */
export interface TestLogPatternRequest {
  pattern?: string | null;
  format?: string | null;
  sampleLines?: string[];
}

/** Response of POST rules/gather/test-pattern: the per-line evaluation of a logparser regex with the agent's exact matching semantics. */
export interface TestLogPatternResponse {
  success: boolean;
  /** "cmtrace" or "text" — the effective mode the lines were evaluated in. */
  format: string;
  result: LogPatternTestResult;
}

/** Body of POST config/{tenantId}/test-notification and POST global/config/test-ops-channel. */
export interface TestNotificationChannelRequest {
  channelId?: string | null;
}

/** Response of POST config/{tenantId}/test-notification AND POST global/config/test-ops-channel: the delivery verdict of a test send (HTTP 200 for both verdicts — Success carries the outcome). One shape for both because the semantics are identical; the platform endpoint only differs in which channel list it resolves the id against. */
export interface TestWebhookNotificationResponse {
  success: boolean;
  /** HTTP status returned by the webhook endpoint, or null when the send never got a response — the key is omitted when null. */
  statusCode?: number;
  message: string;
}

/** Per-app rollup of ESP-blocking install intervals across the clean sessions of an aggregate row. The what-if numbers are the per-session critical-path savings from removing this app (recomputed union end without it) — an upper BOUND by construction: UI copy must say "up to", never "you will save" (truthfulness rule 3). */
export interface TimeAttributionBlockingAppStat {
  appId: string;
  appName: string;
  /** Clean sessions with a measured interval for this app (row gate: ≥5). */
  sessionCount: number;
  medianSeconds: number;
  p75Seconds: number;
  medianSavingSeconds: number;
  p75SavingSeconds: number;
}

/** Daily fleet rollup of session time attribution for one (tenant, enrollment class, date) — F1 PR2 (insights spec §F1 "Data & compute changes"). Enrollment classes are never mixed (a WhiteGlove flow has a structurally different time profile than user-driven). Only breakdowns with None enter the statistics; flagged sessions are excluded WITH a disclosed count (truthfulness rule 7). Rows are written even below the ≥20-session UI gate — the UI needs the n to say "insufficient data (n=3)" instead of silently rendering a small-n median (rule 4). Recomputed idempotently by the rolling 30-day maintenance sweep. */
export interface TimeAttributionDailyAggregate {
  /** Calendar day (UTC) the sessions STARTED, "yyyy-MM-dd" — same bucketing as the usage snapshots. */
  date: string;
  /** Tenant GUID, or "global" for the cross-tenant row. */
  tenantId: string;
  /** Enrollment class: "user_driven", "whiteglove", "self_deploying" or "device_preparation" (WDP v2). */
  enrollmentClass: string;
  /** Attribution algorithm version the underlying breakdowns were computed with (rule 8: never mix definitions). */
  attributionVersion: number;
  /** Breakdowns with QualityFlags == None that formed the statistics. */
  cleanSessionCount: number;
  /** Flagged breakdowns excluded from the statistics (disclosed, never silent). */
  flaggedExcludedCount: number;
  /** Terminal sessions of this bucket without a computable breakdown (e.g. events aged out before backfill). */
  missingBreakdownCount: number;
  /** Breakdowns of this bucket, flagged ones included, whose session found RealmJoin (RealmJoin). */
  realmJoinSessionCount: number;
  /** Of RealmJoinSessionCount, the sessions that waited for RealmJoin until the agent's wait ran out before RealmJoin began (NotStarted with WaitSeconds above 0). A wait that ran out before everything else was done held nothing up and is not counted. */
  realmJoinNotStartedCount: number;
  segmentStats: TimeAttributionSegmentStat[];
  /** The duration of the same clean sessions. Null without a clean session, and on a row written before the field existed. */
  totalStats?: TimeAttributionTotalStat;
  /** Top blocking apps by median interval, gated at ≥5 sessions per app, capped at 20. */
  topBlockingApps: TimeAttributionBlockingAppStat[];
  computedAt: string;
}

/** Data-quality flags for a SessionTimeBreakdown (truthfulness rule 7: problems flag the record and exclude it from fleet aggregates with a disclosed count, rather than silently skewing them). */
export type TimeAttributionFlags = "None" | "ClockSkewDropped" | "PartialObservation" | "BlockingSetUnknown" | "BlockingSetTruncated" | "WhiteGloveAnchorsIncomplete" | "PriorEnrollmentResidue";

/** Response of GET metrics/time-attribution and GET global/metrics/time-attribution: the rolling 30-day range statistics per enrollment class plus the daily rows for the per-day trend. The range window is FIXED at the sweep's 30 days. */
export interface TimeAttributionMetricsResponse {
  success: boolean;
  windowDays: number;
  /** Range statistics per enrollment class (never mixed), class-name ordinal order. */
  classes: TimeAttributionDailyAggregate[];
  /** Daily rows of the window, date ordinal order. */
  daily: TimeAttributionDailyAggregate[];
}

/** Distribution of one attribution segment across the clean sessions of an aggregate row. Values are whole seconds; a session that has no span of this segment contributes 0 — the distribution answers "time spent in this segment per enrollment of this class", not "per enrollment that happened to enter it". */
export interface TimeAttributionSegmentStat {
  /** Segment key (TimeAttributionSegments), including "unattributed" — the stack must sum to the wall clock (truthfulness rule 2). */
  segmentKey: string;
  medianSeconds: number;
  p75Seconds: number;
  p90Seconds: number;
}

/** One contiguous attributed span inside an observation window. */
export interface TimeAttributionSpan {
  /** Segment key — one of the TimeAttributionSegments constants (never "unattributed": the remainder is a scalar, not a span claim). */
  segmentKey: string;
  startUtc: string;
  endUtc: string;
  /** Whole seconds (floored). The sub-second dust lands in the unattributed remainder — never invented into a segment. */
  seconds: number;
}

/** Distribution of the enrollment duration itself (the breakdown's wall clock) across the clean sessions of an aggregate row, in whole seconds. The median of a sum is not the sum of the medians: adding up the segments' medians understates it, so a total is shown from here or not at all. */
export interface TimeAttributionTotalStat {
  medianSeconds: number;
  p75Seconds: number;
  p90Seconds: number;
}

/** One device in a TlsInspectionIssuerItem. All values are self-reported by the device through the unauthenticated distress channel — UNVERIFIED. */
export interface TlsInspectionDeviceItem {
  serialNumber: string;
  manufacturer: string;
  model: string;
  reportCount: number;
  firstSeen: string;
  lastSeen: string;
  /** Agent route of the newest report: agent/register-session or agent/config (agent start), agent/telemetry (upload). */
  operation: string;
  /** Autopilot ESP phase of the newest report that carries one (device_setup, account_setup, …); null from agents that predate it. */
  espPhase?: string;
}

/** One inspecting certificate issuer in the GetTlsInspection aggregation, with the devices that saw a server certificate from it. The issuer is self-reported — UNVERIFIED. */
export interface TlsInspectionIssuerItem {
  /** Issuer distinguished name as the device reported it (at most 128 characters, possibly cut). */
  issuer: string;
  /** Short name for display: the issuer's CN, else its O. */
  issuerName: string;
  deviceCount: number;
  reportCount: number;
  firstSeen: string;
  lastSeen: string;
  /** The devices, newest report first. */
  devices: TlsInspectionDeviceItem[];
}

/** Success body of GET audit/tls-inspection: devices whose connection to the backend went through TLS inspection (ClientCertificateNotReceived distress reports whose server certificate came from a known issuer that is none of the backend's own), grouped by issuer over the distress-report retention window. */
export interface TlsInspectionResponse {
  success: boolean;
  /** Inspecting issuers, newest report first; empty when no device reported one. */
  issuers: TlsInspectionIssuerItem[];
  /** Distinct devices across all issuers: a device that saw two issuers counts once. */
  deviceCount: number;
  /** Distinct devices with a report in the last RecentWindowDays days; the dashboard notice shows while it is above zero. */
  recentDeviceCount: number;
  /** Length of the window behind RecentDeviceCount, in days. */
  recentWindowDays: number;
  /** Count of the inspection reports behind the aggregation. */
  totalRawReports: number;
  dataQualityNotice: string;
}

/** A single CVE ranked by how many devices it affects in scope. EpssScore is the highest EPSS probability seen across the rows (null = unscored / legacy rows); Priority the highest act/attend/track band (empty on legacy rows). */
export interface TopCve {
  cveId: string;
  cvssSeverity: string;
  cvssScore: number;
  isKev: boolean;
  epssScore?: number;
  priority: string;
  affectedSessions: number;
  sampleSoftware: string[];
  /** True for a KEV CVE listed below the topN cut because it is KEV; null (key omitted) for a ranked entry. */
  kevAddition?: boolean;
}

/** An app with a high failure rate. */
export interface TopFailingApp {
  appName: string;
  /** Install channel (AppInstallSources): "ime" or "realmjoin". */
  source: string;
  failCount: number;
  totalCount: number;
  successRate: number;
}

/** One affected product: every CveIndex row of the product folded together. Severity, score and priority are the worst values across its CVEs; AffectedSessions counts distinct sessions. */
export interface TopSoftware {
  /** Grouping key: the CPE "vendor:product" the correlation matched (e.g. "7-zip:7-zip"). A row written before the index carried it borrows the product of another row with the same title; failing that, its raw title is the key. */
  product: string;
  /** Display name derived from the detected titles (shared leading words, or the most common title without its version and architecture). */
  name: string;
  affectedSessions: number;
  cveCount: number;
  kevCount: number;
  /** Highest CVSS severity band across the product's CVEs. */
  cvssSeverity: string;
  cvssScore: number;
  /** Highest act/attend/track band across the product's CVEs (empty when only legacy rows carry it). */
  priority: string;
  /** Raw display names the product was detected under, most sessions first (at most 3). */
  titles: string[];
  /** The product's most urgent CVEs (priority, then EPSS, then CVSS), at most 3; CveCount is the full count. */
  cves: SoftwareCve[];
  /** True for a product that counts as self-updating; null (key omitted) otherwise. */
  selfUpdating?: boolean;
  /** True for a product with a KEV CVE listed below the cut because of it; null (key omitted) for a ranked entry. */
  kevAddition?: boolean;
}

/** One serial-number bucket in the GetTpmPssUnsupported aggregation. All values are self-reported by devices through the unauthenticated distress channel — UNVERIFIED. */
export interface TpmPssUnsupportedItem {
  serialNumber: string;
  manufacturer: string;
  model: string;
  attemptCount: number;
  firstSeen: string;
  lastSeen: string;
  /** TPM manufacturer id and firmware version of the most recent report (e.g. IFX 7.63.3353.0); null from agents that predate it. */
  tpmVersion?: string;
  /** OS build of the most recent report; null from agents that predate it. */
  osBuild?: string;
  /** Windows' OOBE flag of the most recent report (in_progress, completed, …; not ESP progress); null from agents that predate it. */
  oobeState?: string;
  /** Autopilot ESP phase of the most recent report that carries one (device_setup, account_setup, esp_done, …); null from agents that predate it. */
  espPhase?: string;
  /** Last upload of the newest certificate-authenticated session of this serial when that upload came after LastSeen: the device connected after its last report. Null while it has not, and when the lookup failed. */
  connectedAt?: string;
}

/** Success body of GET audit/tpm-pss-unsupported: devices whose TPM cannot perform RSA-PSS signing, aggregated by serial number over the distress-report retention window. */
export interface TpmPssUnsupportedResponse {
  success: boolean;
  aggregated: TpmPssUnsupportedItem[];
  /** Count of raw TpmPssUnsupported distress reports before aggregation. */
  totalRawReports: number;
  dataQualityNotice: string;
}

/** Response of POST vulnerability/sync-dictionary (dual-purpose: success reflects whether the NVD product dictionary was downloaded or found current). */
export interface TriggerCpeDictionarySyncResponse {
  success: boolean;
  message: string;
  /** True when a new copy of the feed was downloaded and stored; false when the stored copy is current. */
  changed: boolean;
  /** Products in the stored dictionary after this call; 0 when there is none. */
  products: number;
  /** Error text of a failed download; null (key omitted) on success. */
  error?: string;
  durationMs: number;
  /** Preformatted ISO-8601 timestamp of this response. */
  syncedAt: string;
}

/** Response of POST vulnerability/sync-epss (dual-purpose: success reflects whether the synchronous EPSS re-score finished without error). */
export interface TriggerEpssSyncResponse {
  success: boolean;
  message: string;
  epssRows: number;
  epssCves: number;
  epssScored: number;
  epssRowsRewritten: number;
  /** Error text of a failed run; null (key omitted) on success. */
  epssError?: string;
  durationMs: number;
  /** Preformatted ISO-8601 timestamp of this response. */
  syncedAt: string;
}

/** Body of POST maintenance/trigger (D-460): exactly one of Tasks or All; a request without a body runs every task. */
export interface TriggerMaintenanceRequest {
  /** Task names (MaintenanceTaskNames); they run in catalog order. */
  tasks?: string[];
  /** Every task of the catalog, the on-request ones included. */
  all: boolean;
  /** yyyy-MM-dd, at most yesterday (UTC): the day the date-taking tasks work on. Only with a task that takes a date. */
  date?: string | null;
}

/** Response of POST maintenance/trigger (202 Accepted): the run is queued, not done (D-460). It reports under RunId through the Maintenance* ops events (Started, Completed, Failed, SkippedLocked) and GET maintenance/tasks. */
export interface TriggerMaintenanceResponse {
  message: string;
  /** The id the run's ops events and task state carry. */
  runId: string;
  triggeredBy: string;
  triggeredAt: string;
  /** The tasks the run will do (MaintenanceTaskNames), in run order. */
  tasks: string[];
  /** The day the date-taking tasks work on (yyyy-MM-dd); null = their usual day. */
  targetDate?: string;
}

/** Response of POST vulnerability/sync-msrc (dual-purpose: success reflects whether the MSRC index refresh finished without error). */
export interface TriggerMsrcSyncResponse {
  success: boolean;
  message: string;
  msrcCves: number;
  msrcDocs: number;
  msrcDocsFailed: number;
  msrcSkipped: boolean;
  /** Error text of a failed run; null (key omitted) on success. */
  msrcError?: string;
  durationMs: number;
  /** Preformatted ISO-8601 timestamp of this response. */
  syncedAt: string;
}

/** Response of POST vulnerability/sync-nvd (202): the background walk was started. */
export interface TriggerNvdCacheRefreshResponse {
  success: boolean;
  message: string;
  /** Preformatted ISO-8601 start timestamp. */
  startedAt: string;
}

/** Response of POST vulnerability/sync: KEV refresh plus optional CPE reseed counts. */
export interface TriggerVulnerabilityDataSyncResponse {
  success: boolean;
  message: string;
  kevCatalogEntries: number;
  cpeSeedEntries: number;
  /** Error text of a failed seed reseed; null (key omitted) when skipped or successful. */
  cpeSeedError?: string;
  cpeCommunityEntries: number;
  /** Error text of a failed community reseed; null (key omitted) when skipped or successful. */
  cpeCommunityError?: string;
  /** Preformatted ISO-8601 timestamp of this response. */
  syncedAt: string;
}

/** One unmatched software title (no CPE mapping), aggregated across tenants. Mutable on purpose: the aggregation sums Frequency and keeps the most recent sighting. */
export interface UnmatchedSoftwareItem {
  softwareName?: string;
  publisher?: string;
  /** Sum of SessionCount across all tenants' rows for this title. */
  frequency: number;
  lastSeenAt?: string;
  exampleSessionId?: string;
  normalizedVendor?: string;
  normalizedVersion?: string;
  /** The name without version, architecture and language: with the vendor it is what the entry stands for, and what a mapping or an ignore decision for it is filed under. */
  canonicalName?: string;
}

/** Response of PATCH global/config: acknowledgement plus the stored admin configuration. */
export interface UpdateAdminConfigurationResponse {
  success: boolean;
  message: string;
  config: AdminConfiguration;
}

/** Body of PATCH global/feedback/{feedbackId}: the operator's triage of one entry. At least one field is set. */
export interface UpdateFeedbackTriageRequest {
  /** True marks the entry Done (an entry already Done keeps its first stamp), false reopens it; omitted = unchanged. */
  handled?: boolean | null;
  /** The new internal note, trimmed, at most 4096 characters; empty removes it; omitted = unchanged. */
  adminNote?: string | null;
}

/** Success body of PATCH global/feedback/{feedbackId}: the entry as stored afterwards. */
export interface UpdateFeedbackTriageResponse {
  success: boolean;
  feedback: FeedbackEntryWire;
}

/** Body of PATCH auth/global-admins/{upn}: the new platform role, GlobalAdmin or GlobalReader. */
export interface UpdateGlobalAdminRoleRequest {
  role: string;
}

/** Body of PATCH tenants/{tenantId}/admins/{adminUpn}/permissions. */
export interface UpdateMemberPermissionsRequest {
  role: string;
  canManageBootstrapTokens: boolean;
}

/** Body of PATCH global/session-reports/{reportId}/note; empty clears the note. */
export interface UpdateSessionReportNoteRequest {
  adminNote?: string | null;
}

/** Response of POST config/{tenantId}/app-homing on an allowed flip (or allowed no-op): the resulting homing state plus the consent-probe verdict. */
export interface UpdateTenantAppHomingResponse {
  success: boolean;
  /** False for an allowed no-op (already homed at the target). */
  changed: boolean;
  /** "primary" or "legacy" — the app the tenant resolves to after the call. */
  homedApp: string;
  /** Explicit homing pin, or null (legacy default) — the key is omitted when null. */
  homedAppClientId?: string;
  /** Client id observed on the tenant's last agent auth, or null — the key is omitted when null. */
  lastAuthClientId?: string;
  lastAuthClientIdSince?: string;
  probe: AppHomingProbeWire;
}

/** Body of PATCH global/tenant-groups/{groupId} — only the fields to change; at least one is required. */
export interface UpdateTenantGroupRequest {
  /** New display name (Global Admin UI only). */
  name?: string | null;
  /** The name managed customers see for this operator group; an empty string clears it back to "Platform support". Rejected on self-service groups. */
  customerLabel?: string | null;
}

/** Response of PUT sessions/{sessionId}/annotations/{lane} when both verdict and note were empty and the lane was cleared. */
export interface UpsertSessionAnnotationDeletedResponse {
  success: boolean;
  deleted: boolean;
}

/** Body of PUT sessions/{sessionId}/annotations/{lane}; both fields empty = clear the lane. */
export interface UpsertSessionAnnotationRequest {
  verdict?: string | null;
  note?: string | null;
}

/** Response of PUT sessions/{sessionId}/annotations/{lane} on a successful upsert: the stored annotation as the session-scoped endpoints would return it. */
export interface UpsertSessionAnnotationResponse {
  success: boolean;
  annotation: SessionAnnotationItem;
}

/** The built-in (code) values of one edition's MCP windows and slot growth — what a blank field of the same-named plan definition means. Read-only; the definitions are the operator's knob. */
export interface UsagePlanCatalogDefaults {
  /** community | pro. */
  edition: string;
  dailyRequestLimit: number;
  monthlyRequestLimit: number;
  tenantDailyRequestLimit: number;
  tenantMonthlyRequestLimit: number;
  /** Delegation slots the edition includes; only slots bought beyond them grow the windows. */
  includedDelegatedSlots: number;
  slotDailyRequestLimit: number;
  slotMonthlyRequestLimit: number;
  slotTenantDailyRequestLimit: number;
  slotTenantMonthlyRequestLimit: number;
}

export interface UserMetrics {
  /** Total unique users (available after Entra ID integration) */
  total: number;
  /** Daily logins across all users */
  dailyLogins: number;
  /** Active users in last 7 days */
  active7Days: number;
  /** Active users in last 30 days */
  active30Days: number;
  /** Note about availability */
  note: string;
}

/** A single usage record: one user, one day, one endpoint. */
export interface UserUsageRecord {
  userId: string;
  userPrincipalName: string;
  tenantId: string;
  endpoint: string;
  date: string;
  requestCount: number;
  lastRequestAt: string;
}

/** Identifies which validator authorized the device during session registration. Stored on the session row and echoed in the RegisterSession response. The agent parses that response strictly (an unknown name fails the registration), so a new member ships with an agent release BEFORE the backend that can send it; agents self-update at every start, so a released agent is what every new registration runs. */
export type ValidatorType = "Unknown" | "AutopilotV1" | "CorporateIdentifier" | "DeviceAssociation" | "Bootstrap" | "CloudPc" | "IntuneEnrollment";

/** One ACTIVE verdict-calibration alert episode (operator-only). Persisted as the verdictcalibration|{kind}|{path}|{status} keyspace of the notification tracker — the row IS the dedup (one ops event per episode) and the alerts[] payload of the calibration endpoint. Deleted when the signal re-arms (share back under 1.5× baseline, path stops occurring, evidence-gap share back under 15 %) or by the tracker's 30-day retention sweep. Numbers refresh on every radar pass; FirstNotifiedAt never moves. Dimension concentration is CORRELATION only — every consumer says so. */
export interface VerdictCalibrationAlert {
  tenantId: string;
  /** One of VerdictCalibrationAlertKinds. */
  kind: string;
  /** Verdict path, or the group label for group kinds ("sweep+maxlife", "r6"). */
  verdictPath: string;
  /** Status the path produced, or "*" for group kinds. */
  status: string;
  windowHitCount: number;
  windowSessionCount: number;
  baselineHitCount: number;
  baselineSessionCount: number;
  windowRatePct: number;
  baselineRatePct: number;
  /** Window rate ÷ baseline rate. Null when the baseline rate is 0 or the kind is absolute (evidence gap). */
  lift?: number;
  windowStartDate: string;
  windowEndDate: string;
  /** Dimension concentration captured when the alert FIRST fired; null = no clear concentration. */
  dimension?: RuleRegressionDimension;
  firstNotifiedAt: string;
  lastEvaluatedAt: string;
}

/** One verdict path × status row of the calibration matrix. */
export interface VerdictCalibrationPathRow {
  verdictPath: string;
  status: string;
  count: number;
  sharePct: number;
  derivedCount: number;
  eligible7d: number;
  reEnrolled7d: number;
  /** Null below the minimum eligible count — never a rate on a handful of sessions. */
  reEnrollRatePct?: number;
  overriddenByAdmin: number;
  overriddenByLateCompletion: number;
  overriddenOther: number;
  window7: VerdictCalibrationTrendWindow;
  baseline28: VerdictCalibrationTrendWindow;
  /** Window share ÷ baseline share; null when the baseline share is 0 (a new path has no finite lift — never invented). */
  lift?: number;
}

/** Response of GET global/metrics/verdict-calibration: per verdict path, how many sessions it produced in the window, its share, overrides attributed to the prior path, the 7-day re-enrollment proxy, a 7d-vs-28d trend, and the active drift alerts. Operator-only classifier diagnostics. */
export interface VerdictCalibrationResponse {
  success: boolean;
  /** Partition echo: a tenant GUID, or "global" for the cross-tenant aggregate. */
  tenantId: string;
  windowDays: number;
  /** Inclusive window start ("yyyy-MM-dd"). */
  windowStart: string;
  /** Inclusive window end ("yyyy-MM-dd", today). */
  windowEnd: string;
  /** Newest aggregate compute time in the window; absent when the window holds no rows. */
  computedAt?: string;
  /** Distinct aggregation algorithm versions contributing to the window, ascending. */
  versions: number[];
  totals: VerdictCalibrationTotals;
  trend: VerdictCalibrationTrendMeta;
  /** Rows ordered by count descending, then path/status ordinal. */
  paths: VerdictCalibrationPathRow[];
  /** Active drift episodes, newest first. */
  alerts: VerdictCalibrationAlert[];
}

/** Window totals of the calibration matrix. */
export interface VerdictCalibrationTotals {
  sessions: number;
  terminal: number;
  derived: number;
  /** Aggregate days that contributed to the window. */
  days: number;
}

/** Trend denominators shared by every row (single source, never per-row copies). */
export interface VerdictCalibrationTrendMeta {
  windowDays: number;
  baselineDays: number;
  windowSessions: number;
  baselineSessions: number;
}

/** One trend window of a path row. */
export interface VerdictCalibrationTrendWindow {
  count: number;
  sessions: number;
  sharePct: number;
}

/** Body of PUT auth/me/whats-new-seen. */
export interface WhatsNewSeenRequest {
  /** What's-new channel: "platform" or "agent". */
  channel: string;
  /** UTC timestamp when the caller viewed the channel. */
  seenUtc: string;
}
