namespace AutopilotMonitor.Shared
{
    /// <summary>
    /// Shared constants across all projects
    /// </summary>
    public static class Constants
    {
        // -----------------------------------------------------------------------
        // Legal
        // -----------------------------------------------------------------------

        /// <summary>
        /// Version of the data processing agreement in force — the "Version" line of the customer
        /// DPA page. Written once onto <c>TenantConfiguration.DpaVersion</c> when a tenant is onboarded
        /// (D-252); bump it in the same change that publishes a new DPA version.
        /// </summary>
        public const string CurrentDpaVersion = "2026-09-1.7";

        // -----------------------------------------------------------------------
        // Agent runtime defaults
        // -----------------------------------------------------------------------

        /// <summary>
        /// Base data directory for all agent files (spool, logs, state)
        /// </summary>
        public const string AgentDataDirectory = @"%ProgramData%\AutopilotMonitor";

        /// <summary>
        /// Local spool directory for offline queueing
        /// </summary>
        public const string SpoolDirectory = @"%ProgramData%\AutopilotMonitor\Spool";

        /// <summary>
        /// Agent log directory
        /// </summary>
        public const string LogDirectory = @"%ProgramData%\AutopilotMonitor\Logs";

        /// <summary>
        /// Agent state directory (enrollment complete marker, IME tracker state, etc.)
        /// </summary>
        public const string StateDirectory = @"%ProgramData%\AutopilotMonitor\State";

        /// <summary>
        /// Marker file written by SelfUpdater after a successful update + restart; read by MonitoringService
        /// on next startup to emit an agent_version_check event with outcome=updated.
        /// </summary>
        public const string SelfUpdateMarkerFile = @"%ProgramData%\AutopilotMonitor\State\self-update-info.json";

        /// <summary>
        /// Marker file written by SelfUpdater when the startup update path is skipped (network timeout,
        /// download failure, integrity mismatch, etc.); read by MonitoringService on next startup to emit
        /// an agent_version_check event with outcome=skipped or check_failed. Only written on the startup
        /// trigger path — runtime-triggered failures are logged normally because the full logger is already up.
        /// </summary>
        public const string SelfUpdateSkippedMarkerFile = @"%ProgramData%\AutopilotMonitor\State\self-update-skipped.json";

        /// <summary>
        /// Marker file written by SelfUpdater on the happy path (current version already up to date);
        /// read by MonitoringService on next startup to emit an agent_version_check event with
        /// outcome=up_to_date. Subject to session-scoped dedup via LastVersionCheckEmitFile.
        /// </summary>
        public const string SelfUpdateCheckedMarkerFile = @"%ProgramData%\AutopilotMonitor\State\self-update-checked.json";

        /// <summary>
        /// Persists the last emitted agent_version_check event across agent restarts. Used by
        /// MonitoringService to dedup up_to_date events within the same session when the latestVersion
        /// has not changed. Updated every time an event is emitted.
        /// </summary>
        public const string LastVersionCheckEmitFile = @"%ProgramData%\AutopilotMonitor\State\last-version-check.json";

        /// <summary>
        /// Default path for the IME pattern match log file (debugging/diagnostics)
        /// </summary>
        public const string ImeMatchLogPath = @"%ProgramData%\AutopilotMonitor\Logs\ime-pattern-matches.log";

        /// <summary>
        /// Default path for the gather rule debug trace file (debugging/diagnostics).
        /// Written when the tenant enables EnableGatherRuleDebugLog; explains every
        /// gather-rule evaluation decision, including outcomes that produce no event.
        /// </summary>
        public const string GatherRuleDebugLogPath = @"%ProgramData%\AutopilotMonitor\Logs\gather-rules-debug.log";

        /// <summary>
        /// Scheduled Task name used to run the agent as SYSTEM
        /// </summary>
        public const string ScheduledTaskName = "AutopilotMonitor-Agent";

        /// <summary>
        /// The backend address built into every agent released before the device address existed,
        /// and the address a newer agent falls back to when <see cref="DeviceApiBaseUrl"/> does not
        /// work for a device. Its value cannot change while such agents enroll: nothing would
        /// answer them. An agent uses another address only with the --api-url CLI argument.
        /// </summary>
        public const string ApiBaseUrl = "https://autopilotmonitor-api-eu.azurewebsites.net";

        /// <summary>
        /// The Function App for devices under its own domain. It takes no request without a TLS
        /// client certificate, the health route included.
        /// </summary>
        public const string DeviceApiBaseUrl = "https://agent.autopilotmonitor.com";

        /// <summary>
        /// The same Function App under its platform name, which depends neither on the DNS record
        /// nor on the certificate of the domain.
        /// </summary>
        public const string DeviceApiPlatformBaseUrl = "https://autopilotmonitor-device-api-eu.azurewebsites.net";

        /// <summary>
        /// The Function App for the portal and the MCP server under its own domain. No route on
        /// it asks for a client certificate, so it also takes what a device sends without one:
        /// the distress report and every call with a bootstrap token.
        /// </summary>
        public const string PortalApiBaseUrl = "https://api.autopilotmonitor.com";

        /// <summary>
        /// Public base URL of the MCP server (no trailing slash, no /mcp suffix). Stable custom
        /// domain in front of the Container App — survives region/environment moves, unlike the
        /// generated *.azurecontainerapps.io FQDN. Used by the backend health check to probe
        /// <c>{McpServerBaseUrl}/health</c>. The Container App runs with minReplicas=0, so the
        /// first probe after idle may incur a cold start. Overridable via the
        /// <c>McpServerUrl</c> app setting (e.g. for dev).
        /// </summary>
        public const string McpServerBaseUrl = "https://mcp.autopilotmonitor.com";

        // -----------------------------------------------------------------------
        // Well-known base URLs — single registry. Every own or Microsoft host used
        // in code MUST reference these constants instead of repeating the literal;
        // HardcodedUrlGuardTests enforces this. The EU cutover missed two copies of
        // the blob host precisely because they did not go through this file.
        // -----------------------------------------------------------------------

        /// <summary>Customer portal (deep links in notifications and e-mails).</summary>
        public const string PortalBaseUrl = "https://portal.autopilotmonitor.com";

        /// <summary>
        /// The session deep link used in outbound notifications (Teams/Slack/webhook
        /// "Open session" buttons). Query-string form since the portal's static-export
        /// migration — the single definition of this shape; legacy /sessions/{id}
        /// links in already-sent notifications are rewritten client-side by the portal.
        /// </summary>
        public static string PortalSessionUrl(string sessionId) =>
            $"{PortalBaseUrl}/sessions?id={System.Uri.EscapeDataString(sessionId ?? string.Empty)}";

        /// <summary>
        /// The session deep link for a reader who may sit outside the session's tenant (a Global
        /// Admin's session watch): the portal opens the session's tenant directly instead of
        /// trying the reader's own first.
        /// </summary>
        public static string PortalSessionUrl(string sessionId, string tenantId) =>
            $"{PortalSessionUrl(sessionId)}&tenantId={System.Uri.EscapeDataString(tenantId ?? string.Empty)}";

        /// <summary>
        /// Opens one ops event's detail in the Ops page (Global Admin only). Carries the opaque
        /// event id only: the details stay behind the portal sign-in.
        /// </summary>
        public static string PortalOpsEventUrl(string opsEventId) => PortalBaseUrl + PortalOpsEventPath(opsEventId);

        /// <summary>The same target as a path inside the portal, for a bell notification's link.</summary>
        public static string PortalOpsEventPath(string opsEventId) =>
            $"/admin/ops/?eventId={System.Uri.EscapeDataString(opsEventId ?? string.Empty)}";

        /// <summary>The tenant's hardware whitelist settings, which also list the rejected models.</summary>
        public const string PortalHardwareWhitelistPath = "/settings/tenant/hardware-whitelist";

        /// <summary>The list of devices behind TLS inspection on the tenant's Autopilot Validation settings.</summary>
        public const string PortalTlsInspectionPath = "/settings/tenant/autopilot#tls-inspection";

        /// <summary>The Global Admin list of every feedback kind (help menu, rating bubble, offboarding).</summary>
        public const string PortalUserFeedbackPath = "/admin/reports/user-feedback";

        /// <summary>Opens one feedback entry on the User Feedback page by its 12-character id.</summary>
        public static string PortalUserFeedbackEntryPath(string feedbackId) =>
            $"{PortalUserFeedbackPath}?feedbackId={System.Uri.EscapeDataString(feedbackId ?? string.Empty)}";

        /// <summary>
        /// The pairing link shown as QR code and typed into the receiver app. The code travels in the
        /// fragment (never reaches a server log); the trailing slash matches the static export.
        /// </summary>
        public static string PortalPushPairUrl(string code) =>
            $"{PortalBaseUrl}/push/pair/#p={System.Uri.EscapeDataString(code ?? string.Empty)}";

        /// <summary>Deep link into the receiver app's history (the notification's navigate target).</summary>
        public static string PortalPushHistoryUrl(string entryId) =>
            $"{PortalBaseUrl}/push/#e/{System.Uri.EscapeDataString(entryId ?? string.Empty)}";

        /// <summary>
        /// The confirmation link of an e-mail updates subscription. The code travels in the fragment
        /// (never reaches a server log or a Referer); the page posts it only on a click, so a link
        /// scanner that fetches the URL confirms nothing.
        /// </summary>
        public static string PortalEmailUpdatesConfirmUrl(string code) =>
            $"{PortalBaseUrl}/updates/confirm/#c={System.Uri.EscapeDataString(code ?? string.Empty)}";

        /// <summary>The unsubscribe page of an e-mail updates subscription; the token travels in the fragment.</summary>
        public static string PortalEmailUpdatesUnsubscribeUrl(string token) =>
            $"{PortalBaseUrl}/updates/unsubscribe/#t={System.Uri.EscapeDataString(token ?? string.Empty)}";

        /// <summary>"Manage subscription" in every update mail: the portal opens the E-mail updates dialog after sign-in.</summary>
        public const string PortalEmailUpdatesManageUrl = PortalBaseUrl + "/dashboard?email-updates=1";

        /// <summary>
        /// The one-click unsubscribe target of the <c>List-Unsubscribe</c> header (RFC 8058): mail
        /// clients POST to it directly, so it is the API host, and the token has to be in the URL.
        /// </summary>
        public static string ApiEmailUpdatesUnsubscribeUrl(string token) =>
            $"{ApiBaseUrl}/api/notifications/email-updates/unsubscribe?t={System.Uri.EscapeDataString(token ?? string.Empty)}";

        /// <summary>Public marketing/product website.</summary>
        public const string WebsiteBaseUrl = "https://www.autopilotmonitor.com";

        /// <summary>The privacy policy (a page of the website).</summary>
        public const string PrivacyPolicyUrl = WebsiteBaseUrl + "/privacy";

        /// <summary>The imprint of the provider, glueckkanja AG (as linked from the about, terms and privacy pages).</summary>
        public const string ProviderImprintUrl = "https://www.glueckkanja.com/en/imprint";

        /// <summary>
        /// E-mail updates (plan email-updates-subscription): a portal user's personal subscription
        /// to What's new and Service announcements, double opt-in. The numbers are customer-visible:
        /// the portal, the confirmation mail and the public pages say "48 hours" and "three".
        /// </summary>
        public static class EmailUpdates
        {
            /// <summary>How long a confirmation link works; an unconfirmed request is deleted after it.</summary>
            public const int ConfirmationHours = 48;

            /// <summary>Confirmation mails one person may request per <see cref="ConfirmationWindowHours"/>.</summary>
            public const int MaxConfirmationMails = 3;
            public const int ConfirmationWindowHours = 24;

            /// <summary>Subscription states as the portal reads them; "none" is the absence of a row.</summary>
            public static class Status
            {
                public const string None = "none";
                public const string Pending = "pending";
                public const string Confirmed = "confirmed";
            }
        }

        /// <summary>
        /// Web Push channel (plan push-relay): the wire-visible shapes the receiver app and the
        /// backend agree on. Everything else about push lives in the backend.
        /// </summary>
        public static class Push
        {
            /// <summary>Header carrying the device token on the receiver's own routes — never a query or path segment (both land in telemetry).</summary>
            public const string DeviceTokenHeader = "X-Push-Device-Token";

            /// <summary>Scope key of the platform (operator) partition in PushDevices/PushSessionWatches; a tenant scope uses its GUID.</summary>
            public const string PlatformScope = "platform";

            /// <summary>
            /// Pairing codes: 11 Crockford-base32 characters = 55 bits. The alphabet has no I/L/O/U, so a
            /// code is typeable without ambiguity and can never contain the substrings MSAL,
            /// the auth hint and the host guard react to in a URL fragment ("code=", "state=", "error").
            /// </summary>
            public const string CodeAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
            public const int CodeLength = 11;

            /// <summary>A grant may be redeemed within this window; a redeemed-but-unconfirmed device expires with it.</summary>
            public const int PairingGrantMinutes = 10;

            /// <summary>Failed redeem attempts after which a code is burnt (counted on the grant row).</summary>
            public const int MaxRedeemFailures = 5;

            /// <summary>Caps on the free text the anonymous redeem body may carry.</summary>
            public const int MaxLabelLength = 40;
            public const int MaxAppVersionLength = 32;

            /// <summary>Closed list of receiver platforms the receiver reports; anything else is stored as "other".</summary>
            public static readonly string[] Platforms =
            {
                "ios-homescreen", "android-chrome", "windows-chromium", "macos-safari", "firefox", "other",
            };

            /// <summary>
            /// Device states. Only Active devices receive alerts. A revoked device has no state: the
            /// wipe push goes out and the row is deleted.
            /// </summary>
            public static class DeviceStatus
            {
                public const string Pending = "Pending";
                public const string Active = "Active";
                public const string Paused = "Paused";
                public const string Stale = "Stale";
            }

            /// <summary>Pairing grant states as the PC-side poll reports them.</summary>
            public static class PairingStatus
            {
                public const string Pending = "Pending";
                public const string Redeemed = "Redeemed";
                public const string Confirmed = "Confirmed";
                public const string Rejected = "Rejected";
                public const string Expired = "Expired";
            }
        }

        /// <summary>Published customer documentation.</summary>
        public const string DocsBaseUrl = "https://docs.autopilotmonitor.com";

        /// <summary>
        /// Customer-facing base URL for the OOBE bootstrap script:
        /// <c>irm https://go.autopilotmonitor.com/{code} | iex</c>, typed by hand at
        /// Shift+F10 during OOBE — kept deliberately short. Front Door route on the
        /// go custom domain rewrites <c>/{code}</c> to <c>/api/bootstrap/go/{code}</c>
        /// on the Function App (GetBootstrapScriptFunction). Deliberately NOT
        /// <see cref="WebsiteBaseUrl"/>: the legacy www /go route stays alive only for
        /// URLs issued before the migration, and WebsiteBaseUrl is also the base for
        /// the SLA dashboard link.
        /// </summary>
        public const string BootstrapGoBaseUrl = "https://go.autopilotmonitor.com";

        /// <summary>Microsoft Graph API root (no version segment).</summary>
        public const string GraphBaseUrl = "https://graph.microsoft.com";

        /// <summary>Entra ID (Azure AD) login/token authority host (no trailing slash).</summary>
        public const string EntraLoginBaseUrl = "https://login.microsoftonline.com";

        // -----------------------------------------------------------------------
        // Agent self-update
        // -----------------------------------------------------------------------

        /// <summary>
        /// Canonical public base URL for agent binaries: Front Door alias in front of the
        /// current blob origin (autopilotmonitoreu, container "agent"). Storage-account moves
        /// happen behind this name without touching customers. New bootstrap scripts and all
        /// availability probes use this URL.
        /// </summary>
        public const string AgentDownloadBaseUrl = "https://download.autopilotmonitor.com/agent";

        /// <summary>
        /// LEGACY base URL for agent binaries: the pre-migration storage account, kept alive
        /// (dual-push on every release) because bootstrap scripts already deployed in customer
        /// Intune tenants still download from it. Remove only after the customer migration to
        /// <see cref="AgentDownloadBaseUrl"/> is complete and the legacy account is torn down.
        /// </summary>
        public const string AgentBlobBaseUrl = "https://autopilotmonitor.blob.core.windows.net/agent";

        // =====================================================================
        // Stable namespace — what customer Intune Platform Scripts download.
        // Blob names are FOREVER stable; content rotates per cutover (V1→V2→V3).
        // Bootstrap-Script reads exclusively from these names. Build-script of
        // the current "stable line" pushes here when invoked with -PublishAsStable.
        // See .claude/plans/v2-cutover.md.
        // =====================================================================

        /// <summary>
        /// Stable version manifest filename (JSON: { "version": "x.y.z", "sha256": "..." }).
        /// Bootstrap-Script + LatestVersionsService + HealthCheck read this.
        /// </summary>
        public const string AgentVersionFileName = "version.json";

        /// <summary>
        /// Stable agent ZIP filename. Bootstrap-Script + HealthCheck read this.
        /// </summary>
        public const string AgentZipFileName = "AutopilotMonitor-Agent.zip";

        /// <summary>
        /// Stable bootstrap PowerShell script filename. Customer Intune Platform Scripts
        /// reference this URL — never rename, never version it.
        /// </summary>
        public const string BootstrapScriptName = "Install-AutopilotMonitor.ps1";

        /// <summary>Parallel stable-dev manifest for preview/lab Intune assignments.</summary>
        public const string AgentVersionFileNameDev = "version-dev.json";

        /// <summary>Parallel stable-dev agent ZIP for preview/lab Intune assignments.</summary>
        public const string AgentZipFileNameDev = "AutopilotMonitor-Agent-dev.zip";

        /// <summary>Parallel stable-dev bootstrap script for preview/lab Intune assignments.</summary>
        public const string BootstrapScriptNameDev = "Install-AutopilotMonitor-Dev.ps1";

        // =====================================================================
        // Per-line versioned namespace — SelfUpdater within a line + rollback reserve.
        // Each major-line (V1, V2, future V3...) has identical shape. SelfUpdater
        // of line N reads only its own namespace, never cross-line, never stable.
        // Backend GetAgentConfig dispatches by X-Agent-Version-Major header.
        // =====================================================================

        /// <summary>Per-line version manifest, e.g. major=2 → "version-v2.json".</summary>
        public static string AgentVersionFileNameForLine(int major) => $"version-v{major}.json";

        /// <summary>Per-line agent ZIP, e.g. major=2 → "AutopilotMonitor-Agent-v2.zip".</summary>
        public static string AgentZipFileNameForLine(int major) => $"AutopilotMonitor-Agent-v{major}.zip";

        /// <summary>Per-line bootstrap script, e.g. major=2 → "Install-AutopilotMonitor-v2.ps1".</summary>
        public static string BootstrapScriptNameForLine(int major) => $"Install-AutopilotMonitor-v{major}.ps1";

        /// <summary>Per-line dev-channel version manifest, e.g. major=2 → "version-v2-dev.json".</summary>
        public static string AgentVersionFileNameForLineDev(int major) => $"version-v{major}-dev.json";

        /// <summary>Per-line dev-channel agent ZIP, e.g. major=2 → "AutopilotMonitor-Agent-v2-dev.zip".</summary>
        public static string AgentZipFileNameForLineDev(int major) => $"AutopilotMonitor-Agent-v{major}-dev.zip";

        /// <summary>Per-line dev-channel bootstrap script.</summary>
        public static string BootstrapScriptNameForLineDev(int major) => $"Install-AutopilotMonitor-v{major}-Dev.ps1";

        /// <summary>
        /// Staging directory for self-update extraction
        /// </summary>
        public const string AgentUpdateStagingDir = @"%ProgramData%\AutopilotMonitor\Agent-Update";

        /// <summary>
        /// Download cache for the self-update ZIP. Lives under ProgramData (SYSTEM/Admin
        /// ACL) so non-admin local users cannot plant a junction at the ZIP path between
        /// pre-cleanup and FileStream open.
        /// </summary>
        public const string AgentUpdateDownloadDir = @"%ProgramData%\AutopilotMonitor\Updates";

        /// <summary>
        /// Agent binary directory
        /// </summary>
        public const string AgentDirectory = @"%ProgramData%\AutopilotMonitor\Agent";

        /// <summary>
        /// Publisher pin for everything the release pipeline signs: a <c>-like</c> pattern on the
        /// Authenticode signer's subject, never a thumbprint (certificates are renewed, deployed
        /// verifiers are not). The bootstrap loader and installer carry the same literal as
        /// <c>$ExpectedPublisher</c>; a parity test keeps all three in step.
        /// </summary>
        public const string CodeSigningPublisherPattern = "*O=glueckkanja AG*";

        /// <summary>
        /// Signed catalog at the root of every agent ZIP, holding the SHA-256 of every other file
        /// in the payload. Installer, OOBE bootstrap script and self-updater accept a payload only
        /// when this catalog is signed by <see cref="CodeSigningPublisherPattern"/> and matches the
        /// extracted files exactly: nothing missing, changed or extra.
        /// </summary>
        public const string AgentPayloadCatalogFileName = "AutopilotMonitor.Agent.cat";

        // -----------------------------------------------------------------------
        // Upload / batching defaults
        // -----------------------------------------------------------------------

        /// <summary>
        /// Maximum number of events per upload batch
        /// </summary>
        public const int MaxBatchSize = 100;

        /// <summary>
        /// Default upload interval in seconds (fallback timer; normal path uses FileSystemWatcher).
        /// Single source for this default: GetAgentConfigFunction serves it, AgentConfigResponse
        /// and AgentConfiguration initialize from it, RemoteConfigService's offline fallback and
        /// AgentRuntimeHost's clamp fallback reuse it — keep them referencing this constant.
        /// </summary>
        public const int DefaultUploadIntervalSeconds = 10;

        /// <summary>
        /// Largest distress report body (UTF-8 bytes) the unauthenticated distress endpoint
        /// accepts. A larger body is dropped with 200, so the agent shortens its message to stay
        /// within it.
        /// </summary>
        public const int DistressReportMaxBytes = 2048;

        // -----------------------------------------------------------------------
        // API endpoint paths (relative to ApiBaseUrl)
        // -----------------------------------------------------------------------

        /// <summary>
        /// Machine-readable error codes the backend returns in agent-facing error bodies
        /// (<c>RegisterSessionResponse.ErrorCode</c>). Wire contract — keep stable.
        /// </summary>
        public static class AgentErrorCodes
        {
            /// <summary>
            /// SESSION-OWNER-BINDING: the session named by the request is not this caller's.
            /// RegisterSession answers 403 with it when the session is bound to a different device
            /// identity, and 409 when the session id is claimed by another tenant
            /// (SessionTenantLookup first-writer-wins). The agent's correct reaction to both is to
            /// rotate its SessionId and register afresh — NOT to count it as an auth failure.
            /// </summary>
            public const string SessionOwnerMismatch = "session_owner_mismatch";
        }

        /// <summary>
        /// Machine-readable <c>code</c> values of the typed error envelope (<c>ApiErrorResponse</c>).
        /// Status defaults first (one per HTTP status the API emits), then the codes a consumer
        /// branches on. Domain code classes (<see cref="DelegationCodes"/>, <see cref="DelegatedSlots"/>,
        /// <see cref="BackupErrorCodes"/>) keep their own values; the manifest exports all of them together as <c>apiErrorCodes</c>.
        /// Wire contract — keep stable, PascalCase.
        /// </summary>
        public static class ApiErrorCodes
        {
            // ── status defaults ──
            public const string BadRequest = "BadRequest";
            public const string Unauthorized = "Unauthorized";
            public const string Forbidden = "Forbidden";
            public const string NotFound = "NotFound";
            public const string Conflict = "Conflict";
            public const string Gone = "Gone";
            public const string UnprocessableEntity = "UnprocessableEntity";
            public const string RateLimited = "RateLimited";
            public const string InternalError = "InternalError";
            public const string ServiceUnavailable = "ServiceUnavailable";
            /// <summary>502: an upstream provider (mail, Graph, storage) refused or failed the request.</summary>
            public const string UpstreamError = "UpstreamError";
            /// <summary>504: the upstream call exceeded the request budget.</summary>
            public const string UpstreamTimeout = "UpstreamTimeout";

            // ── policy / authentication (PolicyEnforcementMiddleware, AuthenticationMiddleware) ──
            public const string AuthenticationRequired = "AuthenticationRequired";
            public const string InsufficientPermissions = "InsufficientPermissions";
            public const string CrossTenantAccessDenied = "CrossTenantAccessDenied";
            public const string TenantSuspended = "TenantSuspended";
            /// <summary>
            /// 403 while client-app binding is enforced: a delegated token obtained by an application that
            /// is neither one of the platform's own registrations nor an enabled member of the caller's tenant.
            /// </summary>
            public const string ClientAppNotRegistered = "ClientAppNotRegistered";
            /// <summary>
            /// 401 on <c>auth/mcp</c>: the caller's identity binding waits for a token issued after its last write (D-462).
            /// The MCP server passes it on as <c>invalid_token</c>; the client's next token decides.
            /// </summary>
            public const string FreshTokenRequired = "FreshTokenRequired";

            // ── view as tenant (a Global Admin reads one tenant's portal as its member sees it, read-only) ──
            /// <summary>400: the view-as headers name no tenant GUID or an unknown tenant role.</summary>
            public const string ViewAsInvalid = "ViewAsInvalid";
            /// <summary>403: only a Global Admin may view as a tenant, and never through MCP or a foreign client app.</summary>
            public const string ViewAsNotAllowed = "ViewAsNotAllowed";
            /// <summary>404: the tenant to view as has no configuration row.</summary>
            public const string ViewAsTenantNotFound = "ViewAsTenantNotFound";
            /// <summary>403: the request would change something while viewing as a tenant.</summary>
            public const string ViewAsReadOnly = "ViewAsReadOnly";

            // ── MCP quota (McpQuotaEnforcementMiddleware) ──
            public const string QuotaExceeded = "QuotaExceeded";

            // ── Web Push pairing + devices (Functions/Push) ──
            /// <summary>404 on the anonymous redeem routes: unknown, expired AND already-used codes share this one answer.</summary>
            public const string PairingCodeInvalid = "PairingCodeInvalid";
            /// <summary>409: a concurrent redeem of the same code won the one-shot write.</summary>
            public const string PairingCodeUsed = "PairingCodeUsed";
            /// <summary>400: endpoint not a known push service, or keys of the wrong shape.</summary>
            public const string InvalidSubscription = "InvalidSubscription";
            /// <summary>401: the device token does not match a device row.</summary>
            public const string InvalidDeviceToken = "InvalidDeviceToken";
            /// <summary>404: the device row is gone (revoked, expired, offboarded) — the receiver must re-pair.</summary>
            public const string DeviceNotFound = "DeviceNotFound";
            /// <summary>409: pairing or watching needs an enabled Push channel in this scope first.</summary>
            public const string PushChannelRequired = "PushChannelRequired";
            /// <summary>403: the caller holds no table-backed Admin/Operator (tenant) or GlobalAdmin (platform) role.</summary>
            public const string PushNotEligible = "PushNotEligible";

            // ── E-mail updates subscription (Functions/Notifications) ──
            /// <summary>
            /// 404 on the anonymous confirm and unsubscribe routes: an unknown, expired, used or replaced
            /// link and an ended subscription share this one answer.
            /// </summary>
            public const string EmailUpdatesLinkUnusable = "EmailUpdatesLinkUnusable";
            /// <summary>429: this person asked for three confirmation mails within 24 hours; Retry-After says when the next may go.</summary>
            public const string EmailUpdatesConfirmationLimit = "EmailUpdatesConfirmationLimit";

            /// <summary>413: an upload or download exceeds the configured size cap.</summary>
            public const string PayloadTooLarge = "PayloadTooLarge";

            /// <summary>
            /// 422 on <c>agent/telemetry</c>: one or more items of the batch cannot be routed
            /// (unknown Kind) or parsed (unusable PayloadJson). The body is a poison signal
            /// (<c>TelemetryItemsRejectedResponse</c>) naming the RowKeys; nothing of the batch
            /// was stored, the agent drops the named items and re-uploads the rest.
            /// </summary>
            public const string TelemetryItemsRejected = "TelemetryItemsRejected";

            /// <summary>
            /// 403 on <c>agent/telemetry</c>: the batch names a session bound to another device
            /// identity (SESSION-OWNER-BINDING). Nothing of the batch was stored.
            /// </summary>
            public const string SessionOwnerMismatch = "SessionOwnerMismatch";

            /// <summary>
            /// 403 on the certificate-authenticated agent routes: Microsoft Entra keeps refusing this
            /// tenant's app token (<c>TenantConfiguration.IsGraphAccessConfirmedLost</c>), so no device
            /// validation can succeed until a tenant admin restores the consent. Answered before the
            /// validator chain, without asking Entra. The agent ends monitoring on it; older agents
            /// treat it as any other 403 and stop retrying.
            /// </summary>
            public const string TenantGraphAccessLost = "TenantGraphAccessLost";

            // ── self-service Pro trial (PlanManagementFunction, HTTP 409) ──
            public const string TrialAlreadyConsumed = "TrialAlreadyConsumed";
            public const string AlreadyPro = "AlreadyPro";
            public const string ContactProfileRequired = "ContactProfileRequired";

            // ── session deletion cascade (DeleteSessionFunction) ──
            public const string CascadeAlreadyInFlight = "CascadeAlreadyInFlight";
            public const string CascadePoisonedUseRestore = "CascadePoisonedUseRestore";
            public const string KillSwitchActive = "KillSwitchActive";
            public const string CasExhaustedRetryLater = "CasExhaustedRetryLater";

            // ── queued operator runs (backup trigger, session-deletion maintenance trigger) ──
            /// <summary>409: a run of the same kind already holds the lease.</summary>
            public const string RunAlreadyActive = "RunAlreadyActive";
            /// <summary>500: the queue refused the message; nothing was scheduled.</summary>
            public const string EnqueueFailed = "EnqueueFailed";

            // ── peer benchmark (GetPeerBenchmarkFunction) ──
            /// <summary>404: the caller does not see the peer benchmark of this tenant.</summary>
            public const string PeerBenchmarkNotAvailable = "PeerBenchmarkNotAvailable";
        }

        /// <summary>
        /// Limits of what a portal user sends to the Autopilot Monitor team: feedback, session reports
        /// and Submit Logs. The backend enforces them; the shared manifest exports them as
        /// <c>submissionLimits</c>, so the portal's counters and upload budget use the same numbers.
        /// </summary>
        public static class SubmissionLimits
        {
            /// <summary>Longest feedback text (general feedback, rating comment, offboarding comment) and the operator's note on an entry, in characters.</summary>
            public const int FeedbackTextMaxChars = 4096;

            /// <summary>Longest comment on a session report or a Submit Logs report, in characters.</summary>
            public const int ReportCommentMaxChars = 4096;

            /// <summary>Longest contact address, in characters (the SMTP path limit).</summary>
            public const int ContactEmailMaxChars = 254;

            /// <summary>
            /// Request body cap of the two report routes, in bytes. Attachments travel base64-encoded next to
            /// the session exports, so the portal derives its attachment budget from this value.
            /// </summary>
            public const int ReportRequestMaxBytes = 20 * 1024 * 1024;

            /// <summary>General feedback submissions one user may send in a rolling 24 hours.</summary>
            public const int GeneralFeedbackPerUserPerDay = 10;
        }

        /// <summary>
        /// Machine-readable <c>code</c> values of the critical-table backup and restore surface
        /// (<c>global/backups/*</c>). <c>BackupTerminalException.Code</c> carries one of these;
        /// <c>RestoreRowFunction</c> maps it to the HTTP status. Wire contract — keep stable.
        /// </summary>
        public static class BackupErrorCodes
        {
            // ── request validation (400) ──
            public const string InvalidBackupId = "InvalidBackupId";
            public const string MissingBody = "MissingBody";
            public const string InvalidTable = "InvalidTable";
            public const string InvalidKeys = "InvalidKeys";
            public const string InvalidMode = "InvalidMode";
            public const string MissingPrecondition = "MissingPrecondition";

            // ── not found (404) ──
            public const string BackupNotFound = "BackupNotFound";
            public const string RowNotInBackup = "RowNotInBackup";
            public const string JobNotFound = "JobNotFound";

            // ── state conflicts (409) ──
            public const string TableNotInBackup = "TableNotInBackup";
            public const string ManifestCorrupt = "ManifestCorrupt";
            public const string ManifestSchemaUnsupported = "ManifestSchemaUnsupported";
            public const string IntegrityCheckFailed = "IntegrityCheckFailed";
            public const string BlobChangedSinceValidation = "BlobChangedSinceValidation";
            public const string RowChangedSinceValidation = "RowChangedSinceValidation";
            public const string CurrentRowChanged = "CurrentRowChanged";
            public const string MaintenanceInProgress = "MaintenanceInProgress";
            public const string MaintenanceLeaseLost = "MaintenanceLeaseLost";
            public const string JobIdCollision = "JobIdCollision";
        }

        /// <summary>
        /// Machine-readable <c>code</c> values of the app-homing flip denials (<c>AppHomingDeniedResponse</c>).
        /// Kebab-case is the persisted wire vocabulary the portal maps to user text — keep stable.
        /// </summary>
        public static class AppHomingReasonCodes
        {
            public const string InvalidTarget = "invalid-target";
            public const string TenantNotFound = "tenant-not-found";
            public const string ParallelWindowInactive = "parallel-window-inactive";
            public const string RevertIsGlobalAdminOnly = "revert-is-ga-only";
            public const string ForceIsGlobalAdminOnly = "force-is-ga-only";
            public const string SelfServiceDisabled = "self-service-disabled";
            public const string ProbeTransient = "probe-transient";
            public const string ProbeFailed = "probe-failed";
        }

        /// <summary>
        /// Machine-readable <c>denialCode</c> of a denied MCP access check (<c>CheckMcpAccessResponse</c>), one per
        /// deny branch of the check. The MCP server writes it into its <c>[mcp-auth] 403</c> log line, where the
        /// operator's telemetry queries group on it — keep the values stable.
        /// </summary>
        public static class McpAccessDenials
        {
            public const string MissingIdentity = "missing-identity";
            public const string AccountDisabled = "account-disabled";
            public const string McpDisabled = "mcp-disabled";
            public const string OrganizationMcpDisabled = "org-mcp-disabled";
            public const string NotWhitelisted = "not-whitelisted";
            public const string MemberEntryOfPreviousAccount = "member-entry-of-previous-account";
            public const string OrganizationNotSetUp = "org-not-set-up";
            public const string NoTenantRole = "no-tenant-role";
        }

        /// <summary>
        /// API endpoint paths used by the agent
        /// </summary>
        public static class ApiEndpoints
        {
            public const string RegisterSession          = "/api/agent/register-session";
            public const string GetAgentConfig           = "/api/agent/config";
            public const string GatherRules              = "/api/rules/gather";
            public const string AnalyzeRules             = "/api/rules/analyze";
            public const string GetDiagnosticsUploadUrl  = "/api/agent/upload-url";
            public const string ReportAgentError         = "/api/agent/error";
            public const string BlockDevice              = "/api/devices/block";
            public const string GetBlockedDevices        = "/api/devices/blocked";
            public const string BlockVersion             = "/api/versions/block";
            public const string GetBlockedVersions       = "/api/versions/blocked";
            public const string ImeLogPatterns           = "/api/rules/ime-log-patterns";
            public const string ReseedFromGitHub         = "/api/rules/reseed-from-github";
            public const string ValidateBootstrapCode    = "/api/bootstrap/validate/{code}";
            // OOBE bootstrap script (text/plain PowerShell, always HTTP 200). Reached by
            // customers as {BootstrapGoBaseUrl}/{code} via the Front Door go-domain route.
            public const string BootstrapScript          = "/api/bootstrap/go/{code}";

            // Agent generic telemetry transport (Plan §2.7a) — THE agent ingest path since the
            // legacy V1 NDJSON endpoint (/api/agent/ingest) was decommissioned. Heterogeneous
            // TelemetryItem[] payload (Event + Signal + DecisionTransition); backend routes per
            // TelemetryItem.Kind to Events / Signals / DecisionTransitions tables.
            public const string IngestTelemetry          = "/api/agent/telemetry";

            // MCP/Agent API search endpoints
            public const string SearchSessions          = "/api/search/sessions";
            public const string SearchSessionsByEvent   = "/api/search/sessions-by-event";
            public const string SearchSessionsByCve     = "/api/search/sessions-by-cve";
            public const string MetricsSummary          = "/api/metrics/summary";
            // Bootstrap agent endpoints (cert-free, token-auth for pre-enrollment agents). An
            // agent that authenticates with the bootstrap token sends each authenticated call
            // to its route here and never to a certificate route.
            public const string BootstrapRegisterSession = "/api/bootstrap/register-session";
            public const string BootstrapGetAgentConfig  = "/api/bootstrap/config";
            public const string BootstrapReportError     = "/api/bootstrap/error";
            public const string BootstrapIngestTelemetry = "/api/bootstrap/telemetry";
            public const string BootstrapGetDiagnosticsUploadUrl = "/api/bootstrap/upload-url";

            // Pre-auth distress channel (no authentication required)
            public const string ReportDistress           = "/api/agent/distress";

            // Critical-table backup feature (plan §PR1+, all GA-only)
            public const string GlobalBackupsTrigger     = "/api/global/backups/trigger";        // POST → 202 + jobId
            public const string GlobalBackupsList        = "/api/global/backups";                // GET  → list of backups
            public const string GlobalBackupsManifest    = "/api/global/backups/{backupId}";     // GET  → manifest detail
            public const string GlobalBackupsJobStatus   = "/api/global/backups/jobs/{jobId}";   // GET  → BackupJobStatus
            public const string GlobalBackupsRestoreRow  = "/api/global/backups/{backupId}/restore-row"; // POST → preview|commit single row
        }

        // -----------------------------------------------------------------------
        // Event types emitted by the agent
        // -----------------------------------------------------------------------

        /// <summary>
        /// Event type identifiers for EnrollmentEvent.EventType
        /// </summary>
        public static class EventTypes
        {
            public const string PhaseTransition     = "phase_transition";
            public const string AppInstallStart     = "app_install_started";
            public const string AppInstallComplete  = "app_install_completed";
            public const string AppInstallFailed    = "app_install_failed";
            public const string AppDownloadStarted  = "app_download_started";
            public const string AppInstallSkipped   = "app_install_skipped";
            // D-392 — IME's check right after an install, or after the restart its installer
            // requested: data.postInstallDetection = Detected | NotDetected | DetectedDifferentVersion,
            // data.afterReboot. Informational; on failure IME's verdict stays app_install_failed
            // with 0x87D1041C.
            public const string AppPostInstallDetection = "app_post_install_detection";
            // Liveness plan PR3 — one-shot Warning per app naming a required user-ESP app that
            // NEVER started installing (no download/install activity seen) while the ESP
            // AccountSetup apps gate waited on it. Emitted when the user-apps-settled probe
            // returns false after the ESP page exited, and again at termination for leftovers.
            // This is the actionable customer hint behind "session hangs in AccountSetup".
            public const string AppInstallStarved   = "app_install_starved";
            // Session 6b4993e5 / fc48c71a — on an ESP terminal failure of the DeviceSetup Apps
            // subcategory, names the device app(s) still in flight (e.g. stuck Downloading at 0%)
            // as the likely cause. Emitted WITHOUT mutating app state (no fabricated
            // app_install_failed); the app stays honestly Downloading. Lets MCP/Web surface the
            // culprit instead of only the opaque "Apps (Error)" registry string.
            public const string EspAppsFailureCorrelation = "esp_apps_failure_correlation";
            public const string NetworkStateChange  = "network_state_change";
            public const string NetworkConnectivityCheck = "network_connectivity_check";
            public const string ErrorDetected       = "error_detected";
            public const string PerformanceSnapshot = "performance_snapshot";
            public const string LogEntry            = "log_entry";
            public const string EspStateChange      = "esp_state_change";
            public const string DownloadProgress    = "download_progress";
            // One per stage change: download_progress is now reported less often per app because the
            // session's progress volume crossed a stage threshold (long downloads, event-limit guard).
            public const string DownloadProgressThrottled = "download_progress_throttled";
            public const string CertValidation      = "cert_validation";
            public const string EspUiState          = "esp_ui_state";
            public const string GatherResult        = "gather_result";
            public const string WhiteGloveComplete  = "whiteglove_complete";
            public const string EnrollmentComplete  = "enrollment_complete";
            public const string EnrollmentFailed    = "enrollment_failed";
            // PR1 — ContinueAnyway-aware ESP terminal failure defang (Session 4fa5a2d4, 2026-05-22).
            // Emitted instead of enrollment_failed when the ESP profile permits ContinueAnyway
            // AND AccountSetup has already been entered — proves the device progressed past
            // DeviceSetup so the agent stays in monitoring instead of terminating.
            public const string EspFailureAdvisory  = "esp_failure_advisory";
            public const string DesktopArrived      = "desktop_arrived";
            // DAD liveness (state-change-only, max 3 events per detector lifetime, NOT periodic).
            // Distinguishes "DAD never started after reboot" vs "DAD started but timer/WMI dead" vs
            // "DAD running but user never logged in" — the three failure-modes that look identical
            // when only desktop_arrived is missing.
            public const string DesktopDetectorStarted      = "desktop_detector_started";    // 1x on Start() / ResetForRealUserSwitch()
            public const string DesktopDetectorFirstPoll    = "desktop_detector_first_poll"; // 1x after first PollForDesktop() completes
            public const string DesktopDetectorNoCandidate  = "desktop_detector_no_candidate"; // 1x after threshold polls without resolution (configurable)
            // DAD owner-resolution trace (single-rail, own EventTypes since 2026-05-15; consts since 2026-09-04 — D-072).
            public const string DesktopRealUserDetected     = "desktop_real_user_detected";  // explorer.exe owned by a real (non-placeholder, non-system) user
            public const string DesktopExcludedUser         = "desktop_excluded_user";       // explorer.exe owned by an excluded identity (system / defaultuser / placeholder), 1x
            // 1x when WinRT SystemSetupInfo.OutOfBoxExperienceState flips InProgress->Completed,
            // sampled on the DAD 30s poll. Observational only (no decision-engine involvement) —
            // an owner-independent desktop corroboration for sessions where WTS+WMI owner
            // resolution starves and desktop_arrived never fires. Often absent in healthy
            // sessions: the DAD timer is disposed at desktop arrival, which is when the flip lands.
            public const string OobeStateCompleted          = "oobe_state_completed";
            public const string CompletionCheck     = "completion_check";
            // Liveness plan PR2 — emitted (state-change-only, deduped via the
            // CompletionWaitingFingerprint state fact) whenever the DecisionEngine blocks or
            // defers a completion attempt. Data.missingPrerequisites names the stable literals
            // the engine is still waiting on (account_setup_provisioning_complete,
            // hello_resolution, desktop_arrival, realmjoin_resolution).
            public const string CompletionWaiting   = "completion_waiting";
            // D-310 — the DecisionEngine stopped waiting for the user without a verdict: a bounded
            // wait expired (Data.reason, e.g. oobe_update_no_sign_in). The agent then ends the
            // session like its max-lifetime watchdog; the backend classifies it, never Failed.
            public const string CompletionWaitExpired = "completion_wait_expired";
            // D-310 shadow mode — at the post-ESP-exit completion window the DecisionEngine reports
            // what the OOBE update phase would decide (Data.phaseState, wouldDecide, phaseBoundUtc)
            // right before today's verdict (Data.decidedReason). Debug; at most once per session.
            public const string OobeUpdatePhaseShadow = "oobe_update_phase_shadow";
            public const string ScriptStarted       = "script_started";
            public const string ScriptCompleted     = "script_completed";
            public const string ScriptFailed        = "script_failed";
            // A platform script ran to the IME script-execution timeout (~30 min) and was marked
            // Failed while the enrollment was still in progress — the prime suspect for a stalled
            // ESP pipeline (IME runs platform scripts serially; one hung script starves app
            // installs). Emitted at most once per policyId, derived from the script's own
            // start→completion duration (works on replay since start carries the source log
            // timestamp). Warning, advisory ("suspected"); no state mutation.
            public const string ScriptTimeoutSuspected = "script_timeout_suspected";
            // Per health-script policy, when the agent stops: how many further runs repeated the
            // last reported result and were counted instead of emitted. IME re-runs remediation
            // policies on its own schedule for as long as the device is up; the first run and
            // every run with a different result are still emitted in full.
            public const string ScriptRecurrenceSummary = "script_recurrence_summary";
            // A platform script's emitted output disagreed with IME's own saved result
            // (HKLM\...\IntuneManagementExtension\Policies\<user>\<policy>, written after IME reported the
            // script batch): Data.outcome "foreign" (Warning, immediate upload — the run had been given
            // another executor's end block; Data.stdout/stderr replace it, the exit code is unverified) or
            // "repaired" (Info — the log had delivered the output incomplete). Data.runId names the corrected
            // script_completed/script_failed. Observability only, never DecisionEngine input.
            public const string ScriptOutputReconciliation = "script_output_reconciliation";
            // One-shot per agent run: the IME adapter detected replayed log content from a
            // previous enrollment (source lines > 24 h stale, e.g. IME logs surviving a
            // re-enrollment) and suppressed the historic script (script_started/completed/
            // failed) and app (app_install_*/download_progress/do_telemetry) events.
            // Data.earliestRejectedSourceTimestamp dates the replayed content so operators
            // know why those events are missing (session eaf3d8c4).
            public const string HistoricImeReplayDetected = "historic_ime_replay_detected";
            public const string EspProvisioningStatus = "esp_provisioning_status";
            public const string SoftwareInventoryAnalysis = "software_inventory_analysis";
            public const string VulnerabilityReport       = "vulnerability_report";
            public const string AgentVersionCheck         = "agent_version_check";
            public const string AgentStarted              = "agent_started";        // Lifecycle anchor — fired Seq=1 at agent boot. PR1: replaces hardcoded string-literals at emit sites.
            public const string AgentShuttingDown         = "agent_shutting_down";  // V2 single-rail plan §6.2 — terminate-hygiene acknowledgement emitted before CleanupService tears down
            // Backend-materialized from the agent's best-effort SessionAgeEmergencyBreak error report
            // (tasks/enrollment-status-reclassification.md). The agent's 48h absolute session-age
            // break (Program.Guards.CheckSessionAgeEmergencyBreak) is otherwise silent to the backend; this
            // event closes that blind spot in the timeline AND tells the timeout classifier the agent is
            // definitively gone, so the session is terminalized now (by ESP rollup) instead of waiting out grace.
            public const string AgentEmergencyBreak       = "agent_emergency_break";
            // Low observation coverage: the agent started long after device boot AND lived only
            // briefly before a terminal outcome — i.e. it arrived after the enrollment had already
            // decided, so its diagnosis is a post-mortem of the registry/log end-state, not a live
            // observation. Flags sessions that look like normal multi-minute failures but where the
            // agent had near-zero coverage of the actual failure window. Warning; termination-time.
            public const string AgentLateStart            = "agent_late_start";
            public const string SystemRebootDetected      = "system_reboot_detected"; // Lifecycle anchor — fired when previousExitType=reboot_kill. PR1.
            public const string PerformanceCollectorStopped     = "performance_collector_stopped";    // Idle-stop anchor — fired after 15 min idle by PerformanceCollector. PR1.
            public const string AgentMetricsCollectorStopped    = "agent_metrics_collector_stopped";  // Idle-stop anchor — fired after 15 min idle by AgentMetricsCollector. PR1.
            public const string PriorRunDiedWithState           = "prior_run_died_with_state";        // Death-Rattle (Plan §B) — emitted on next run if previous exit was unclean. PR1.
            public const string CollectorDegraded               = "collector_degraded";               // One-shot Warning when a collector/watcher fails to arm (e.g. EventLogWatcher start error). Review MON-D1: without it a dead kernel watcher is indistinguishable from a genuine no-signal session.
            public const string StateQuarantineRecovered        = "state_quarantine_recovered";        // Warning emitted on the start that honours a prior run's quarantine marker (3 consecutive journal-append failures). Review TRACE-H2: without it a corruption-recovery looks like a normal restart on the backend.
            public const string TelemetryUploadPoisoned         = "telemetry_upload_poisoned";         // Warning when the drain quarantined a single oversized item (413 even on its own — the only locally-provable poison) to keep the pipeline flowing. Review TRACE-H1/P1.
            public const string TelemetryUploadBlocked          = "telemetry_upload_blocked";          // Warning (one-shot each) when the drain is blocked by a retained unknown permanent 4xx (400 contract bug / 404 route mismatch / tenant-validation), or by an interception on the network path (data.reason client_certificate_required | foreign_response, plus operation, statusCode, pageTitle, serverCertIssuer, firstBlockedAtUtc). Data is NOT discarded. LOCAL diagnostic (agent log + diag ZIP): this marker is queued behind the blocking batch and only reaches the backend after the block clears — no out-of-band bypass by design.
            public const string SessionParkedWithoutDeadline    = "session_parked_without_deadline";   // One-shot Warning tripwire (liveness plan PR1): a non-terminal session entered the post-AccountSetup dead-end zone (ESP final exit or advisory failure) with NO resolution-capable deadline armed. After the 2026-06-12 dead-end fixes this must never fire in production — every occurrence is a bug report for an unknown parking variant.
            public const string DiskSpaceLow                    = "disk_space_low";                    // One-shot Warning (state-change-only, 1 GB hysteresis — NOT periodic) when the system drive drops below 2 GB free. Review MON-B10: disk-full was previously only visible inside Debug performance_snapshot payloads (filtered out of timelines), so a disk-starved enrollment carried no actionable threshold signal.
            public const string EspPolicyProviderStalled        = "esp_policy_provider_stalled";       // One-shot-per-provider Warning: a registered EnrollmentStatusTracking CSP policy provider stayed incomplete >= 15 min (Setup/Apps TrackingPoliciesCreated != 1, or DevicePreparation InstallationState not in {2,3} while device preparation is still open). The ESP waits on Setup/Apps providers WITHOUT any OS timeout — e.g. pre-provisioning + co-management leaves only "ConfigMgr" registered (no "Sidecar" = IME) and the user ESP sits at "Apps (Identifying)" for days. Observational only; payload carries the full provider list. See EspPolicyProviderProbe.
            public const string ConfigMgrClientDetected         = "configmgr_client_detected";         // Info when the ConfigMgr client is first seen and again when its reported state changes (CCM key, CCMSetup version, assigned site code, %windir%\CCM, CcmExec state; V1 confidence score), capped per run. The V1 check, restored in V2 and opt-in per tenant (AnalyzerConfiguration.EnableConfigMgrWatcher, D-382).
            public const string KeepAwakeEngaged                = "keep_awake_engaged";                // Info (state-change, NOT periodic) emitted by the opt-in UserEspKeepAwake host when it holds the device awake (system + display) on entering the User-ESP/AccountSetup phase, so idle standby cannot stall app installs / account provisioning. Reboots are unaffected. Per-tenant toggle (AnalyzerConfiguration.KeepAwakeDuringUserEsp, default off).
            public const string KeepAwakeReleased               = "keep_awake_released";               // Info (Warning when reason=safety_cap) emitted when the keep-awake hold is released — reason = user_esp_exited (Shell-Core 62407 after AccountSetup progress, i.e. the user-ESP page closed; agents before 2026-09-04 wrote account_setup_complete for the synthesized completion, which fired minutes early) | realmjoin_started (RealmJoin left Blank; with the RealmJoin Watcher on, the hold waits for that after the page closed, D-413; waitedSeconds counts from the page exit) | realmjoin_not_started (RealmJoin stayed Blank for 30 min after the page closed; waitMinutes) | host_stop | safety_cap. Brackets KeepAwakeEngaged; the OS also auto-clears the hold on process exit/reboot.

            // IME log tracker — app / device / script telemetry (V2 single-rail plan §5.9)
            public const string EspPhaseChanged           = "esp_phase_changed";
            public const string ImeAgentVersion           = "ime_agent_version";
            public const string ImeTokenFailure           = "ime_token_failure";     // Warning, once per distinct errorCode: IME token acquisition failed (IntuneTokenManager "Failed to get AAD token ... errorCode = N"). Complements IME-TOKEN-SUCCESS: an auth outage previously left every check-in silently doing nothing with no timeline evidence.
            // Registry second pillar (ImeRegistryAppStateObserver, audit 2026-08-17): IME's authoritative
            // per-app state read straight from HKLM\...\IntuneManagementExtension. Observability only —
            // never consumed by the DecisionEngine.
            public const string RegistryAppState          = "registry_app_state";        // Info, state-change-only (snapshot-diff vs silent startup baseline; capped 200/session, cap announced once as Warning): per-app EnforcementState/ErrorCode/ExitCode/StatusService status/ESP-tracking from the registry.
            public const string RegistryAppBaseline       = "registry_app_baseline";     // Info, one-shot at agent start (only when non-empty): summary of the Win32Apps state that PREDATES this agent run. Closes the WDP pre-agent gap — DPP-policy apps install in Batch 1 before the bootstrap-script agent exists, so their outcomes live only in this baseline (typed payload capped at 50 apps).
            public const string AppStateReconciliation    = "app_state_reconciliation";  // Warning, once per app, immediate upload: registry terminal outcome (settled >= 90 s) diverges from the IME-log-derived app state — the built-in log-pattern drift alarm (registry = truth, logs = narrative).
            public const string ImeTrackerDegraded        = "ime_tracker_degraded";      // Warning, one-shot per session, immediate upload: a log-tracker pass skipped work (oversized lines dropped, regex timeouts, per-line budget breaks). Expected value in the fleet is "never" — any occurrence means hostile or malformed input in the IME Logs folder.
            public const string ImePatternHits            = "ime_pattern_hits";          // Debug (operator signal, hidden from the default timeline), once per session at termination: per-pattern match counts for every enabled IME log pattern (zeros included) + tracker health counters. Backend aggregates per IME version (ImePatternStats) — the pattern-drift signal.
            public const string ImeUserSessionCompleted   = "ime_user_session_completed";
            public const string DoTelemetry               = "do_telemetry";
            public const string AllAppsCompleted          = "all_apps_completed";
            public const string AppTrackingSummary        = "app_tracking_summary";  // Plan §5 Fix 4b — terminal per-session app summary
            // Session-level internet-bandwidth estimate derived PASSIVELY from the DO byte counters
            // the DeliveryOptimizationCollector already polls — no synthetic traffic, no extra load.
            // At most twice per session (snapshotTrigger disambiguates): an interim snapshot at the
            // first AccountSetup sighting (device_setup_end — survives sessions that starve in the
            // account phase) and the authoritative final at collector stop (collector_stop).
            // WAN (HTTP + internet peers) and LAN
            // (LAN/group/link-local peers + Connected Cache) are reported separately so peer-fed
            // downloads cannot inflate the WAN figure; p90 of per-poll rates ≈ lower bound of the
            // effective line capacity during enrollment ("DSL 16 vs 250").
            public const string NetworkBandwidthEstimate  = "network_bandwidth_estimate";

            // Microsoft 365 Apps (Office Click-to-Run) install lifecycle — emitted by the V2
            // OfficeInstallDetector which watches the C2R client (registry + process) directly.
            // The Intune "integrated" Microsoft 365 Apps app reports done to IME within 1-2 min
            // while C2R keeps streaming/installing in the background; these events surface the
            // REAL install progress (phase-granular — no percentage is exposed by Office) plus
            // products, channel, version reached, duration and a best-effort failure code.
            public const string OfficeInstallStarted      = "office_install_started";
            public const string OfficeInstallProgress     = "office_install_progress";
            public const string OfficeInstallCompleted    = "office_install_completed";
            public const string OfficeInstallFailed       = "office_install_failed";
            // Emitted instead of a started/failed pair when the C2R activity is on an Office that is
            // ALREADY fully resident on disk at the first signal (OEM/consumer inbox Office running a
            // background CLIENTUPDATE/maintenance scenario). Informational — NOT an enrollment failure.
            public const string OfficePreinstalledDetected = "office_preinstalled_detected";

            // Stall detection (Ebene 2 — StallProbeCollector)
            public const string StallProbeCheck           = "stall_probe_check";   // Trace heartbeat from Probe 2 (15 min) when no anomaly found
            public const string StallProbeResult          = "stall_probe_result";  // Warning when a probe found an anomaly
            public const string SessionStalled            = "session_stalled";     // Fire-once after Probe 4 (60 min) — triggers backend Stalled status

            // ModernDeployment EventLog Watcher (Ebene 1 — live capture)
            public const string ModernDeploymentLog       = "modern_deployment_log";      // Info-level live capture
            public const string ModernDeploymentWarning   = "modern_deployment_warning";  // Level 3 (Warning)
            public const string ModernDeploymentError     = "modern_deployment_error";    // Level 1-2 (Critical/Error)

            // Windows Update during OOBE (WindowsUpdateTracker — Microsoft-Windows-WindowsUpdateClient
            // live watchers + startup backfill). Surfaces quality/cumulative updates that install DURING
            // enrollment — a blind spot no other tool (Intune console included) covers. The provider
            // manifest splits the IDs across two channels: 19=success, 20=failure (HRESULT), 43=install
            // started, 44=download started live in the System log; 25=scan failed, 26=scan found N,
            // 31=download failed, 41=downloaded live in the Operational channel. Only Windows/.NET
            // updates (Data.updateClass: os) are emitted one by one; Store/Defender/other activity is
            // counted into windows_update_activity_summary (D-310).
            public const string WindowsUpdateSucceeded    = "windows_update_succeeded";      // WU Client EventID 19
            public const string WindowsUpdateFailed       = "windows_update_failed";         // WU Client EventID 20 (install) / 31 (download) / 25 (scan) — Data.hresult(hex)+hresultSymbol(decoded)+wuPhase+updateTitle+updateGuid
            public const string WindowsUpdateStarted      = "windows_update_started";        // WU Client EventID 44 (download started) / 41 (downloaded) / 43 (install started) / 26 (scan found N) — Data.wuPhase
            public const string WindowsUpdateServicing    = "windows_update_servicing";      // CBS servicing step of an OS update (Setup log, Microsoft-Windows-Servicing 1/2/3/4/6) — Data.step+package+targetState+client
            public const string WindowsUpdateActivitySummary = "windows_update_activity_summary"; // Counted non-OS update activity (Store/Defender/other) + suppressed repeats, emitted when the watchers stop
            // OOBE update page measurement (D-310, ShellCoreTracker, Debug). The CloudExperienceHost
            // update page (CXID OobeNDUP / RebootNDUP) and its ExpeditedUpdate_* event names, plus the
            // registry state behind it (NDUP keys and both ESP "Install Windows quality updates"
            // policy paths). Bounded per agent run.
            public const string OobeUpdatePage            = "oobe_update_page";              // Shell-Core 62404/62405 of an NDUP page, 62406/62407 update-page names — Data.cxhEvent+page+result+name(+value: boolean/integer/HRESULT only); cxhEvent names_capped = the run's later names were not sent
            public const string OobeUpdateState           = "oobe_update_state";             // NDUP + ESP-policy registry values at agent start/stop and at the update page — Data.moment + one entry per key alias; only when values exist and changed
            // Corroboration snapshots (gather rules, config-delivered). Secondary evidence that an
            // update landed during enrollment even when the watcher's backfill window missed it.
            public const string WindowsUpdateRebootPending = "windows_update_reboot_pending"; // CBS / WU Auto-Update pending-reboot regkey snapshot
            public const string WindowsUpdateHistory       = "windows_update_history";        // Get-HotFix installed-updates snapshot (QFE-registered only)
            // Deterministic update corroboration + blind-spot self-diagnosis (session 7443317c:
            // OS build jumped 26200.8037→.8655 across a mid-OOBE reboot, yet the WU channel carried
            // none of the targeted EventIDs — the update installed via a path the watcher is blind to).
            public const string OsBuildChanged             = "os_build_changed";               // OS build (CurrentBuild.UBR) differs across an agent restart — an update was installed during enrollment
            public const string WindowsUpdateChannelCensus = "windows_update_channel_census";  // One-shot EventID histogram of WU Client + UpdateOrchestrator channels when os_build_changed but zero targeted WU events captured

            // MDM reboot-required policy flags (MdmRebootPolicyTracker; PMPC "unexpected reboot /
            // second sign-in" research). DM-Enterprise EventID 2800 fires once per policy URI that
            // matches the OS reboot-required catalog ("The following URI has triggered a reboot:
            // (./Device/...)."; verified session b2e890c1). Only URIs applied DURING ESP DeviceSetup
            // cause the coalesced mid-ESP reboot — later syncs (AccountSetup+) merely flag, no forced
            // reboot. The tracker therefore emits ONE aggregated Info event per burst with the URI
            // list; the reboot CLAIM lives in ANALYZE-ESP-005, gated on an actually-observed
            // system_reboot_detected. Deliberately DISTINCT from system_reboot_detected: the backend
            // RebootCount matches that string exactly (EventIngestProcessor.Classification + terminal
            // recount) — this attribution event must never inflate the reboot count.
            public const string MdmPolicyRebootRequired    = "mdm_policy_reboot_required";     // Aggregated per burst — Data.rebootUris[] + uriCount + firstRebootUri

            // TEMPORARY: shadow SM rollout verification — remove when CompletionStateMachine is promoted to primary
            public const string ShadowDiscrepancy         = "shadow_discrepancy";

            // Hybrid User-Driven enrollment observability (V2 — Hybrid completion gaps, 2026-05-01).
            // Pure observability — never consumed by the DecisionEngine, no DecisionSignalKind wired up.
            public const string AadPlaceholderUserDetected = "aad_placeholder_user_detected"; // foouser@/autopilot@ first appearance in JoinInfo
            // Hybrid: 10 min after a reboot still no real-user desktop — the sign-in is overdue. Measures
            // desktop absence only (2026-09-04, session a7140f98): on a Hybrid join the AD sign-in never
            // replaces the JoinInfo placeholder, so the placeholder is reported as a fact, not as evidence.
            public const string HybridLoginPending         = "hybrid_login_pending";
            // Entra user affinity after the real-user desktop (2026-09-04). IME acquires the signed-in
            // user's token through WAM ("Successfully get the token", IntuneTokenManager) — that line is
            // the only SYSTEM-visible proof that the user session has an Entra identity (PRT). The
            // counterpart fires when no such token follows the desktop within the delay; the payload
            // carries the IME token-failure codes observed since the desktop. Observability only.
            public const string ImeUserTokenAcquired       = "ime_user_token_acquired";       // Info, 1x per agent run: first IME user-token success after the real-user desktop
            public const string EntraUserAffinityPending   = "entra_user_affinity_pending";   // Warning, 1x per agent run: N min after the real-user desktop still no IME user token
            // User Device Registration/Admin 304/305 (automatic registration failed at join /
            // authentication phase) — surfaced so the hybrid affinity diagnosis has the OS-side
            // failure record on the timeline instead of sending the operator to Event Viewer.
            public const string DeviceRegistrationEvent    = "device_registration_event";

            // Real-user join — companion to AadPlaceholderUserDetected. The DecisionEngine consumes
            // these as DecisionSignalKind only (HandleAadUserJoinedLateV1 is observation-only and
            // emits no timeline effect), so the AadJoinWatcherAdapter dual-emits them as
            // informational events too. Without this the FailureSnapshotBuilder cannot tell that
            // the real AAD user was ever observed (Codex review 2026-05-01).
            public const string AadUserJoinedObserved      = "aad_user_joined_observed";     // Real user observed in JoinInfo — synchronous startup-read OR mid-session watcher fire

            // RealmJoin (RJ) deployment tracking — driven by HKLM\SYSTEM\...\realmjoin\Parameters
            // + HKLM/HKU \SOFTWARE\RealmJoin\Packages\<id>. Detection extends the V2 enrollment
            // session lifetime until DeploymentPhase reaches CompletedFirstDeployment (110) or
            // the 60-min timeout fires. Per-package events surface install lifecycle in
            // the same shape as IME app_install_started / app_install_completed.
            public const string RealmJoinDetected         = "realmjoin_detected";
            public const string RealmJoinPhaseChanged    = "realmjoin_phase_changed";
            public const string RealmJoinResolved        = "realmjoin_resolved";
            public const string RealmJoinTimeout         = "realmjoin_timeout";
            // Info: the timeout deadline fired while the first deployment was demonstrably
            // still active (phase 100/101, deployment activity inside the last 60 min) —
            // the monitoring window was re-armed instead of timing out (capped at 4 h from
            // detection). Report 55e6afd61c9d.
            public const string RealmJoinTimeoutExtended = "realmjoin_timeout_extended";
            // Warning: DeploymentPhase left the first-deployment window (100/101) for 200/210
            // without CompletedFirstDeployment (110) — the RJ ESP was aborted (typically an
            // interactive logon during the first deployment reclassified the run as
            // secondary-user). The completion gate releases at this point.
            public const string RealmJoinFirstDeploymentIncomplete = "realmjoin_first_deployment_incomplete";
            public const string RealmJoinPackageStarted  = "realmjoin_package_started";
            public const string RealmJoinPackageCompleted = "realmjoin_package_completed";
            // Info: RJ replaced its own binary after realmjoin_detected (tray AppUpdater on
            // first start). Data: previousVersion, newVersion, releaseChannel. Source of truth
            // for the version that ran the deployment — realmjoin_detected carries the
            // MSI-shipped build.
            public const string RealmJoinAutoUpdateDetected = "realmjoin_autoupdate_detected";

            // =====================================================================
            // Single-source consolidation (2026-05-29): event-type string literals
            // that were previously emitted inline across V2 collectors/trackers are
            // now defined here so Constants.EventTypes is the ONE canonical catalog.
            // Values are byte-identical to the former literals (persisted strings —
            // rules/UI/MCP match on them). A drift guard test enforces that no V2
            // emit site uses a raw literal not defined here.
            // =====================================================================

            // Device info / environment (DeviceInfoCollector + StartupEnvironmentProbes)
            public const string OsInfo                    = "os_info";
            public const string BootTime                  = "boot_time";
            public const string HardwareSpec              = "hardware_spec";
            public const string NetworkAdapters           = "network_adapters";
            public const string DnsConfiguration          = "dns_configuration";
            public const string ProxyConfiguration        = "proxy_configuration";
            public const string AutopilotProfile          = "autopilot_profile";
            public const string AutopilotProfileMissing   = "autopilot_profile_missing";
            public const string EnrollmentTypeDetected    = "enrollment_type_detected";
            public const string SecureBootStatus          = "secureboot_status";
            public const string BitLockerStatus           = "bitlocker_status";
            public const string TpmStatus                 = "tpm_status";
            public const string AadJoinStatus             = "aad_join_status";
            public const string EspConfigDetected         = "esp_config_detected";
            public const string NetworkInterfaceInfo      = "network_interface_info";
            public const string WifiSignalInfo            = "wifi_signal_info";
            public const string DeviceLocation            = "device_location";
            public const string OutboundIp                = "outbound_ip";
            public const string TimezoneAutoSet           = "timezone_auto_set";
            public const string DoGroupIdAutoSet          = "do_group_id_auto_set";
            public const string NtpTimeCheck              = "ntp_time_check";
            public const string PowerStateCheck           = "power_state_check";
            public const string PowerStateChange          = "power_state_change";
            public const string SystemClockChanged        = "system_clock_changed";   // Kernel-General EventID 1: OS clock stepped (oldTime/newTime/timeDeltaMs in Data are authoritative — the event's own Timestamp may be clamped server-side).
            public const string SystemSleepEpisode        = "system_sleep_episode";   // Completed sleep/hibernate/modern-standby episode (Power-Troubleshooter 1 / Kernel-Power 507), emitted retroactively at wake.
            public const string AgentTrace                = "agent_trace";

            // Crash / process lifecycle
            public const string PreviousCrashDetected     = "previous_crash_detected";
            public const string ImeProcessExited          = "ime_process_exited";

            // White Glove / pre-provisioning
            public const string WhiteGloveStarted         = "whiteglove_started";
            public const string WhiteGloveResumed         = "whiteglove_resumed";
            public const string WhiteGlovePart1Complete   = "whiteglove_part1_complete";

            // Windows Hello for Business provisioning
            public const string HelloPolicyDetected           = "hello_policy_detected";
            public const string HelloPolicyDetectionMismatch  = "hello_policy_detection_mismatch";
            public const string HelloWaitTimeout              = "hello_wait_timeout";
            public const string HelloCompletionTimeout        = "hello_completion_timeout";
            public const string HelloWizardStarted            = "hello_wizard_started";
            public const string HelloProcessingStarted        = "hello_processing_started";
            public const string HelloProcessingStopped        = "hello_processing_stopped";
            public const string HelloProvisioningCompleted    = "hello_provisioning_completed";
            public const string HelloProvisioningFailed       = "hello_provisioning_failed";
            public const string HelloProvisioningBlocked      = "hello_provisioning_blocked";
            public const string HelloPinStatus                = "hello_pin_status";
            public const string HelloSkipped                  = "hello_skipped";

            // ESP provisioning detail
            public const string EspFailureSettleStarted   = "esp_failure_settle_started";
            public const string EspFailureSettleRecovered = "esp_failure_settle_recovered"; // The failed subcategory left the "failed" state during the settle window (e.g. ESP "Try again" retry, session c071e92b) — the terminal EspFailureDetected fire is suppressed and monitoring continues; a subsequent failure re-arms a fresh settle window.
            public const string EspAppxFailureAnalysis    = "esp_appx_failure_analysis"; // One-shot AppXDeploymentServer/Operational scan during the ESP failure settle window: candidate MSIX/Store packages behind an "Apps (0x…)" subcategory failure invisible to ImeLogTracker (session 2bc884b6). Assessment, not a confirmed root cause.
            public const string EspProvisioningRaw        = "esp_provisioning_raw";
            // Recovery story AFTER a terminally fired ESP failure (session 4910a5a5, 2026-07-23 —
            // DeviceSetup/Apps failed, user pressed "Try again" ~23 min later, apps re-ran to
            // 10/10). Distinct from EspFailureSettleRecovered, which covers recovery INSIDE the
            // 30s settle window (terminal fire suppressed); these fire when the failure already
            // went terminal (advisory/enrollment_failed) and the registry later disproves it.
            public const string EspFailureRetryDetected   = "esp_failure_retry_detected";   // failed subcategory left "failed" post-terminal — consistent with the user pressing "Try again"
            public const string EspFailureRecovered       = "esp_failure_recovered";        // previously failed category reached all-subcategories-succeeded post-terminal
            // DecisionEngine counterpart (survives reboots via snapshot, unlike the in-run tracker
            // pair above): the category behind a defanged esp_failure_advisory later resolved to
            // success — the advisory no longer blocks; re-arm/rebase guards apply again.
            public const string EspFailureAdvisoryResolved = "esp_failure_advisory_resolved";
            public const string EspFailure                = "esp_failure";
            public const string EspExiting                = "esp_exiting";

            // Security / inventory analyzers
            public const string IntegrityBypassAnalysis   = "integrity_bypass_analysis";
            public const string LocalAdminAnalysis        = "local_admin_analysis";
            public const string SecurityWarning           = "security_warning";
            // Per-device provisioning-package scan. Carries an `artifacts[]` array (one element per
            // registry package / .ppkg file / Recovery\Customizations residue, each with a scalar
            // `identity`). The PPKG analyze rules iterate this array via an event_data_array
            // condition + allow-list regex — no per-package event spam (a clean Win11 device ships
            // ~22 OS-inbox .ppkg). A large artifact set is split across MULTIPLE such events
            // (chunkIndex/chunkCount); the rule engine evaluates the array across all of them.
            // PPKGs can be legitimate (bulk/OEM) or a manipulation vector.
            public const string ProvisioningPackageScan   = "provisioning_package_scan";
            // AutoLogon scan — runs at DeviceSetup-phase completion and at final shutdown. Reports
            // raw facts only (Winlogon registry indicators; DefaultPassword presence-only, never the
            // value) at Info severity. AutoLogon-enabled alone is NOT graded — it is the fingerprint
            // of Windows' own ESP auto-logon on every normal Autopilot enrollment. Backend analyze-
            // rules grade only the unambiguous case: a plaintext DefaultPassword on disk (ANALYZE-
            // SEC-003, escalated). AutoLogon may be legitimate (kiosk) OR an enrollment/OOBE
            // manipulation vector.
            public const string AutoLogonAnalysis         = "autologon_analysis";
            // OOBE-console / Shift+F10 detection (per-tenant opt-OUT, AnalyzerConfiguration.
            // EnableConsoleBypassDetection, default ON). Two complementary Warning signals and one count:
            //   oobe_console_spawned    — LIVE: an interactive-session cmd.exe (SessionID != 0) that is
            //                             still running when probed, with a bare, non-scripted command
            //                             line (no /c|/k) — an interactive console a human can type
            //                             into. confidence=high; one that stays open after its command
            //                             (/k), or whose command line WMI does not return, is
            //                             confidence=low. Stopped on real-user desktop arrival (Shift+F10
            //                             gone). NOT parent-based: the Shift+F10 cmd's parent is a
            //                             short-lived non-winlogon launcher (field 24H2), so
            //                             parentProcessName is "unknown" there. Misses presses BEFORE the
            //                             agent installed.
            //   console_prefetch_detected — STARTUP FORENSIC: a CMD.EXE-*.pf prefetch artifact whose
            //                             last-run is after boot. Covers the pre-agent OOBE window the
            //                             live watcher cannot see, but cannot attribute the run to
            //                             Shift+F10 vs. a legitimate install-launched cmd once ESP runs
            //                             (cmd.exe shares one .pf). Both carry coverageComplete=false +
            //                             an honest coverageNote — detection is best-effort, not gapless.
            //   console_script_activity — Info: interactive-session cmd.exe that had already exited when
            //                             probed (script children), counted per 60 s window instead of
            //                             listed: count, Windows sessions, owner SIDs and the parents
            //                             with their image name (never a command line). Not a console.
            public const string OobeConsoleSpawned        = "oobe_console_spawned";
            public const string ConsolePrefetchDetected   = "console_prefetch_detected";
            public const string ConsoleScriptActivity     = "console_script_activity";

            // Termination / diagnostics / server actions
            public const string EnrollmentSummaryShown    = "enrollment_summary_shown";
            public const string DiagnosticsCollecting     = "diagnostics_collecting";
            public const string DiagnosticsUploaded       = "diagnostics_uploaded";
            public const string DiagnosticsUploadFailed   = "diagnostics_upload_failed";
            public const string RebootTriggered           = "reboot_triggered";
            public const string ServerActionReceived      = "server_action_received";
            public const string ServerActionExecuted      = "server_action_executed";
            public const string ServerActionFailed        = "server_action_failed";
            public const string AdminMarkedSession        = "admin_marked_session";
            // Server-authored: emitted by the maintenance sweep when a stalled session crosses the
            // SessionTimeoutHours (5h default) window and graduates to terminal Failed. Gives the
            // analyze pipeline a terminal event to fire on (parity with the agent's enrollment_failed).
            public const string SessionTimeout            = "session_timeout";
            // Server-authored: written when the platform blocks the session's device (event limit or
            // the platform operator). Marks the point after which the session's telemetry was refused.
            public const string DeviceBlocked             = "device_blocked";
            public const string RemoteConfigFetchFailed   = "remote_config_fetch_failed";
            // The agent left its preferred backend address for the rest of the process: at start
            // or while running. At most one per agent process; Data names reason and phase.
            public const string EndpointFallback          = "endpoint_fallback";
            public const string AgentUnrestrictedModeChanged = "agent_unrestricted_mode_changed";

            // Gather-rules collection mode
            public const string GatherRulesCollectionStarted   = "gather_rules_collection_started";
            public const string GatherRulesCollectionCompleted = "gather_rules_collection_completed";

            // Agent self-metrics / back-pressure
            public const string SpoolPressureDetected     = "spool_pressure_detected";
            public const string AgentMetricsSnapshot      = "agent_metrics_snapshot";
            public const string IngressBackpressure       = "ingress_backpressure";

            // ---------------------------------------------------------------------
            // V1 (legacy) event types — emitted ONLY by the decommissioning V1 agent
            // (Agent.Core / Agent). Defined here so the canonical catalog and the MCP
            // search/catalog stay complete for historical V1 session analysis. V1 emit
            // sites are intentionally NOT refactored to use these (V1 is going away).
            // ---------------------------------------------------------------------
            public const string EnrollmentTypeMismatch        = "enrollment_type_mismatch";
            public const string DecisionProcessCompletion     = "decision_process_completion";
            public const string WhiteGloveClassification      = "whiteglove_classification";
            public const string EspResumed                    = "esp_resumed";
            public const string WaitingForHello               = "waiting_for_hello";
            public const string EspProvisioningSettleStarted  = "esp_provisioning_settle_started";
            public const string ImeSessionChange              = "ime_session_change";
            public const string SecurityAudit                 = "security_audit";
            public const string AgentShutdown                 = "agent_shutdown"; // distinct from V2 AgentShuttingDown
        }

        // -----------------------------------------------------------------------
        // Event sources
        // -----------------------------------------------------------------------

        /// <summary>
        /// Event source identifiers for EnrollmentEvent.Source
        /// </summary>
        public static class EventSources
        {
            public const string Agent    = "Agent";
            public const string IME      = "IME";
            public const string Registry = "Registry";
            public const string WMI      = "WMI";
            public const string Network  = "Network";

            /// <summary>
            /// Stamped on every event the agent's gather-rule pipeline emits (executor, guard
            /// events, collectors). Backend and MCP key off it to treat the payload as
            /// author-defined (no error-code enrichment unless <see cref="GatherRuleDataKeys.EnrichErrorCodes"/>).
            /// </summary>
            public const string GatherRuleExecutor = "GatherRuleExecutor";

            /// <summary>Clock steps and sleep episodes from the Windows System log.</summary>
            public const string SystemTimelineWatcher = "SystemTimelineWatcher";

            /// <summary>Windows Update client events (System and Operational log).</summary>
            public const string WindowsUpdateWatcher = "WindowsUpdateWatcher";

            /// <summary>CBS servicing steps from the Setup log.</summary>
            public const string ServicingWatcher = "ServicingWatcher";

            /// <summary>
            /// The OOBE update page telemetry from the Shell-Core log (<c>oobe_update_page</c>,
            /// <c>oobe_update_state</c>). The ESP and Hello signals read from the same log carry
            /// the source "EspAndHelloTracker".
            /// </summary>
            public const string ShellCoreTracker = "ShellCoreTracker";

            /// <summary>
            /// Sources whose rows never set a session's start. Their watchers backfill the Windows
            /// event logs with the original event time — clock steps and sleep up to 24 h, update
            /// and servicing activity and the update page up to 60 min before the agent started —
            /// so their earliest row is environment observation from before the enrollment, not
            /// its first step. Every place that derives the start from events applies this list:
            /// backend ingest and the Events-table probe, and the portal's session duration via
            /// shared-manifests.json.
            /// </summary>
            public static readonly string[] SessionAnchorIneligible =
            {
                SystemTimelineWatcher,
                WindowsUpdateWatcher,
                ServicingWatcher,
                ShellCoreTracker,
            };

            /// <summary>
            /// False for <see cref="SessionAnchorIneligible"/> sources; true otherwise, including a
            /// row without a source.
            /// </summary>
            public static bool IsSessionAnchorEligible(string? source) =>
                System.Array.IndexOf(SessionAnchorIneligible, source) < 0;
        }

        /// <summary>
        /// Well-known keys the agent injects into gather-rule event data next to the
        /// collector's own fields.
        /// </summary>
        public static class GatherRuleDataKeys
        {
            /// <summary>
            /// <c>true</c> when the rule opted into <see cref="Models.GatherRule.EnrichErrorCodes"/>;
            /// absent otherwise. Lets the read-time error-code enricher honour the rule setting
            /// without knowing the rule.
            /// </summary>
            public const string EnrichErrorCodes = "enrichErrorCodes";
        }

        /// <summary>
        /// The keys of the <c>endpoint_fallback</c> event data that the backend reads for the endpoint
        /// row of a tenant. The agent writes further keys beside them.
        /// </summary>
        public static class EndpointFallbackDataKeys
        {
            /// <summary>Why the agent left its preferred address: a word of <see cref="Models.EndpointFallbackReason"/>.</summary>
            public const string Reason = "reason";

            /// <summary>Host of the address the agent reports to since it left the preferred one.</summary>
            public const string FallbackEndpoint = "fallbackEndpoint";
        }

        // -----------------------------------------------------------------------
        // App failure types
        // -----------------------------------------------------------------------

        /// <summary>
        /// Canonical failure-type identifiers carried on <c>app_install_failed</c>
        /// events (DataJson.failureType) and on <see cref="Models.AppInstallSummary.FailureCode"/>.
        /// Stable strings — UI and rule engine match on these.
        /// </summary>
        public static class AppFailureTypes
        {
            /// <summary>
            /// The Enrollment Status Page Apps-subcategory failed with no per-app HRESULT
            /// available, so the agent cannot tell whether the install ultimately would have
            /// succeeded, failed, or hung. UI renders these as "likely stuck" rather than
            /// confirmed failures.
            /// <para>
            /// Emitted only by the V2 EnrollmentTerminationHandler on the terminal-ESP-failure
            /// path when <see cref="ClassifyEspAppsFailure"/> falls through to this fallback.
            /// Apps with this failureType always carry <c>confidence: "presumed"</c> in their
            /// event payload.
            /// </para>
            /// </summary>
            public const string EspAppsTimeout = "esp_apps_timeout";

            /// <summary>
            /// The ESP Apps-subcategory failed with HRESULT <c>0x87D1041C</c> — "Application
            /// not detected after installation completed successfully". The installer ran
            /// (often to completion) but the Intune detection rule could not verify the app.
            /// This is a confirmed detection failure, NOT a timeout — UI renders these in red
            /// ("Detection failed") instead of orange ("Likely stuck").
            /// </summary>
            public const string EspAppsDetectionFailure = "esp_apps_detection_failure";

            /// <summary>
            /// The ESP Apps-subcategory failed with a non-detection HRESULT (anything other
            /// than <c>0x87D1041C</c>). The app install itself reported an error. UI renders
            /// these as a confirmed "Install failed" in red.
            /// </summary>
            public const string EspAppsInstallFailure = "esp_apps_install_failure";

            /// <summary>
            /// Windows HRESULT for "Application not detected after installation completed
            /// successfully" — the canonical marker for an Intune detection-rule mismatch
            /// surfacing on the ESP Apps subcategory. Lower-case so equality checks against
            /// <see cref="ProvisioningStatusTracker.TryExtractErrorCode"/> output line up.
            /// </summary>
            public const string DetectionFailureHResult = "0x87d1041c";

            /// <summary>
            /// Whether an app failure code says IME did not detect the app after its installer
            /// finished: HRESULT <c>0x87D1041C</c> in any form (the IME log writes
            /// <c>-2016345060</c>) or the ESP promotion's <see cref="EspAppsDetectionFailure"/>.
            /// </summary>
            public static bool IsDetectionFailure(string? failureCode)
                => string.Equals(failureCode?.Trim(), EspAppsDetectionFailure, System.StringComparison.OrdinalIgnoreCase)
                   || string.Equals(Services.ErrorCodeCatalog.NormalizeCode(failureCode), DetectionFailureHResult, System.StringComparison.Ordinal);

            /// <summary>
            /// Maps an ESP Apps-subcategory failure to a canonical <see cref="AppFailureTypes"/>
            /// identifier + a human-readable app-install message based on the HRESULT carried
            /// by the failed subcategory.
            /// <list type="bullet">
            ///   <item><c>0x87D1041C</c> → <see cref="EspAppsDetectionFailure"/> (install
            ///         ran but Intune could not detect the app afterwards).</item>
            ///   <item>Any other non-empty HRESULT → <see cref="EspAppsInstallFailure"/>
            ///         (the install itself reported an error).</item>
            ///   <item>No HRESULT available → <see cref="EspAppsTimeout"/> (fallback for
            ///         genuine timeout cases; the ESP gave up without a per-app verdict).
            ///         <paramref name="espTimeoutMinutes"/> is only mentioned in the message
            ///         on this branch — quoting it elsewhere is misleading because the ESP
            ///         did not necessarily run out the configured clock.</item>
            /// </list>
            /// </summary>
            public static (string FailureType, string Message) ClassifyEspAppsFailure(
                string? errorCode, int? espTimeoutMinutes)
            {
                // netstandard2.0's IsNullOrEmpty lacks [NotNullWhen(false)], so the compiler can't
                // see that the else branch is non-null (CS8602) — assert it.
                var normalised = string.IsNullOrEmpty(errorCode) ? null : errorCode!.ToLowerInvariant();

                if (string.Equals(normalised, DetectionFailureHResult, System.StringComparison.Ordinal))
                {
                    return (
                        EspAppsDetectionFailure,
                        $"Install completed but Intune detection rule did not find the app afterwards (HRESULT {normalised}).");
                }

                if (!string.IsNullOrEmpty(normalised))
                {
                    return (
                        EspAppsInstallFailure,
                        $"ESP reported an Apps-subcategory failure (HRESULT {normalised}) before this app finished installing.");
                }

                if (espTimeoutMinutes.HasValue)
                {
                    return (
                        EspAppsTimeout,
                        $"Install status unconfirmed — ESP gave up while this app was still installing " +
                        $"(ESP timeout was configured at {espTimeoutMinutes.Value} min; actual elapsed time may be lower).");
                }

                return (
                    EspAppsTimeout,
                    "Install status unconfirmed — ESP gave up while this app was still installing.");
            }
        }

        // -----------------------------------------------------------------------
        // Tenant Roles
        // -----------------------------------------------------------------------

        /// <summary>
        /// Roles for tenant members stored in the TenantAdmins table.
        /// Null/missing Role on existing entities is treated as Admin for backward compatibility.
        /// </summary>
        public static class TenantRoles
        {
            public const string Admin = "Admin";
            public const string Operator = "Operator";
            public const string Viewer = "Viewer";
        }

        /// <summary>
        /// Platform-wide roles stored in the GlobalAdmins table (Role column).
        /// Empty/missing Role on existing entities is treated as GlobalAdmin for backward compatibility.
        /// GlobalReader = read-only platform tier: cross-tenant read of telemetry + config (config secrets
        /// redacted) but performs NO mutating operation and cannot write global settings. Raw table/log
        /// access stays GlobalAdminOnly (it could dump secret-bearing tables, bypassing redaction).
        /// </summary>
        public static class GlobalRoles
        {
            public const string GlobalAdmin = "GlobalAdmin";
            public const string GlobalReader = "GlobalReader";
        }

        /// <summary>
        /// Per-tenant roles stored in the DelegatedAdmins table (Role column). A delegated admin is scoped
        /// to a SUBSET of tenants (its assignment rows) rather than the whole platform — the "scoped global"
        /// tier between a single-tenant member and a GlobalAdmin. Mirrors <see cref="GlobalRoles"/>:
        /// DelegatedReader = cross-tenant READ over the assigned tenants only (no mutation, secrets redacted);
        /// DelegatedAdmin = read + (later) scoped write over the assigned tenants. Externally surfaced as
        /// "MSP mode". An unrecognized Role string is treated as no role (fail-closed).
        /// </summary>
        public static class DelegatedRoles
        {
            public const string DelegatedReader = "DelegatedReader";
            public const string DelegatedAdmin = "DelegatedAdmin";
        }

        /// <summary>
        /// The key every role table (TenantAdmins, McpUsers, DelegatedAdmins, TenantGroupAssignments,
        /// AdminIdentityBindings) stores a principal under. For a person it is the lowercase UPN; for an
        /// application (service principal presenting an app-only token) it is <c>app:&lt;client-id&gt;</c>,
        /// so a service is granted, bound (tid + oid) and audited through exactly the same rows and UI as a
        /// person. A colon is not a legal UPN character, so the two key spaces cannot collide.
        /// </summary>
        public static class PrincipalKeys
        {
            public const string ApplicationPrefix = "app:";

            /// <summary>Builds the key for an application by its Entra application (client) id.</summary>
            public static string ForApplication(string applicationId)
                => ApplicationPrefix + applicationId.Trim().ToLowerInvariant();

            public static bool IsApplication(string? principalKey)
                => principalKey != null && principalKey.StartsWith(ApplicationPrefix, System.StringComparison.OrdinalIgnoreCase);

            /// <summary>The application (client) id behind an application key, or null for a person's key.</summary>
            public static string? TryGetApplicationId(string? principalKey)
                => IsApplication(principalKey) ? principalKey!.Substring(ApplicationPrefix.Length) : null;
        }

        /// <summary>
        /// Application permissions (Entra app roles with <c>allowedMemberTypes = ["Application"]</c>) the API
        /// app registration exposes. An app-only token is accepted only when its <c>roles</c> claim carries
        /// <see cref="AccessAsApplication"/>: the admin consent that assigns it in the caller's tenant is the
        /// Entra-side half of the grant, the role rows keyed on <see cref="PrincipalKeys"/> are ours.
        /// </summary>
        public static class ApplicationPermissions
        {
            public const string AccessAsApplication = "access_as_application";
        }

        // -----------------------------------------------------------------------
        // SignalR message names
        // -----------------------------------------------------------------------

        /// <summary>
        /// The complete catalog of SignalR message (target) names sent by the backend and
        /// subscribed by the web portal. Exported into shared-manifests.json by
        /// SharedManifestParityTests; the web's SignalRContext types its on/off event names
        /// against the generated manifest, so adding/renaming a name here without regenerating
        /// the manifest fails xUnit, and a web subscription to an unknown name fails tsc.
        /// NOTE: "newevents" predates the camelCase convention the other names follow — it is
        /// a persisted wire name, do not "fix" the casing.
        /// </summary>
        public static class SignalRMessages
        {
            public const string NewSession = "newSession";
            public const string NewEvents = "newevents";
            public const string EventStream = "eventStream";
            public const string RuleResultsReady = "ruleResultsReady";
            public const string VulnerabilityReportReady = "vulnerabilityReportReady";
            public const string SessionDeleted = "sessionDeleted";
            public const string TenantNotification = "tenantNotification";
            public const string TenantNotificationDismissed = "tenantNotificationDismissed";
            public const string TenantNotificationsDismissedAll = "tenantNotificationsDismissedAll";
            public const string GlobalNotification = "globalNotification";
            public const string GlobalNotificationDismissed = "globalNotificationDismissed";
            public const string GlobalNotificationsDismissedAll = "globalNotificationsDismissedAll";
            public const string AccessRevoked = "accessRevoked";
        }

        /// <summary>
        /// Lifecycle status of a DelegatedAdmins assignment row. Only <see cref="Active"/> rows confer scope;
        /// <see cref="PendingApproval"/> (customer-delegation awaiting tenant-admin approval) and
        /// <see cref="Revoked"/> rows are retained for audit but grant nothing.
        /// </summary>
        public static class DelegatedStatus
        {
            public const string Active = "Active";
            public const string PendingApproval = "PendingApproval";
            public const string Revoked = "Revoked";
        }

        /// <summary>
        /// How a DelegatedAdmins assignment was created: <see cref="OperatorGranted"/> (a platform
        /// GlobalAdmin assigned it centrally) or <see cref="CustomerDelegated"/> (the customer's own
        /// tenant admin delegated access to an external party — self-service).
        /// </summary>
        public static class DelegatedSource
        {
            public const string OperatorGranted = "OperatorGranted";
            public const string CustomerDelegated = "CustomerDelegated";
        }

        /// <summary>Delegated ("MSP") tenant slots — the per-home-tenant limit on distinct managed tenants.</summary>
        public static class DelegatedSlots
        {
            /// <summary>Machine-readable <c>code</c> on the 409 a slot-limited mutation returns (DelegatedSlotLimitReachedResponse).</summary>
            public const string LimitReachedCode = "DelegatedSlotLimitReached";
        }

        /// <summary>Lifecycle of a DelegationInvitations row. <see cref="Expired"/> is derived (Pending past ExpiresDate), never stored.</summary>
        public static class DelegationInvitationStatus
        {
            public const string Pending = "Pending";
            public const string Accepted = "Accepted";
            public const string Cancelled = "Cancelled";
            /// <summary>The managed tenant left again; the slot stays occupied until HoldUntilDate.</summary>
            public const string Released = "Released";
            public const string Expired = "Expired";
        }

        /// <summary>
        /// Deterministic ids of the implicit self-service Tenant Group every managing (MSP) tenant owns:
        /// <c>msp-{homeTenantId}</c>. Its members are the customers that accepted an invitation; its assignees are
        /// the managing tenant's own users, and an assignment confers scope only while its assignee is an enabled
        /// member of that tenant (checked at every scope resolution). Operator-created groups carry GUID ids and
        /// never match the prefix.
        /// </summary>
        public static class TenantGroupIds
        {
            public const string SelfServicePrefix = "msp-";
            public static string ForHomeTenant(string homeTenantId) => SelfServicePrefix + homeTenantId.ToLowerInvariant();
            public static bool IsSelfService(string? groupId) => groupId != null && groupId.StartsWith(SelfServicePrefix, System.StringComparison.Ordinal);

            /// <summary>The managing tenant that owns a self-service group (the inverse of <see cref="ForHomeTenant"/>), or null for any other group id.</summary>
            public static string? OwnerOf(string? groupId)
                => IsSelfService(groupId) && groupId!.Length > SelfServicePrefix.Length
                    ? groupId.Substring(SelfServicePrefix.Length)
                    : null;
        }

        /// <summary>Machine-readable <c>code</c> values of the self-service delegation 4xx bodies.</summary>
        public static class DelegationCodes
        {
            public const string InvalidInvitation = "InvalidInvitation";
            public const string InvitationNotFound = "InvitationNotFound";
            public const string InvitationExpired = "InvitationExpired";
            public const string InvitationAlreadyUsed = "InvitationAlreadyUsed";
            public const string InvitationCancelled = "InvitationCancelled";
            public const string CannotAcceptOwnInvitation = "CannotAcceptOwnInvitation";
            public const string AlreadyManaged = "AlreadyManaged";
            public const string ManagerNotEntitled = "ManagerNotEntitled";
            public const string DelegatedAdminNotAllowed = "DelegatedAdminNotAllowed";
            public const string NotManagedBySelfService = "NotManagedBySelfService";
            public const string NotATenantMember = "NotATenantMember";
            public const string AssigneeNotFound = "AssigneeNotFound";
            public const string IdentityBindingConflict = "IdentityBindingConflict";
        }

        /// <summary>
        /// Placeholder substituted for secret-bearing string fields (SAS URLs, webhook URLs, API keys,
        /// custom webhook headers) when a config object is served to a read-only GlobalReader. Non-empty
        /// secrets become this sentinel so the UI shows "configured but hidden"; empty stays empty.
        /// </summary>
        public const string RedactedSecretPlaceholder = "***REDACTED***";

        /// <summary>
        /// Snapshots kept per partition in <see cref="TableNames.ConfigurationBackups"/>.
        /// Two, not one: a revert first snapshots the current state itself, and a single
        /// interleaved portal save would otherwise evict the state still needed — two slots
        /// cover "undo the last two real changes". Noise-only and no-op saves never snapshot,
        /// so both slots always hold genuine change states.
        /// </summary>
        public const int ConfigBackupKeepCount = 2;

        // -----------------------------------------------------------------------
        // Audit logging
        // -----------------------------------------------------------------------

        /// <summary>
        /// Partition key used for audit log entries that have no tenant context
        /// (e.g. AdminConfiguration updates, VersionBlock rules).
        /// Uses a null-GUID so it passes EnsureValidGuid validation.
        /// </summary>
        public const string AuditGlobalTenantId = "00000000-0000-0000-0000-000000000000";

        // -----------------------------------------------------------------------
        // Azure Table Storage table names
        // All table names are defined here centrally and initialized at application startup
        // -----------------------------------------------------------------------

        /// <summary>
        /// Azure Table Storage table names
        /// </summary>
        public static class TableNames
        {
            // Core data tables
            public const string Sessions       = "Sessions";
            public const string SessionsIndex  = "SessionsIndex";
            public const string Events         = "Events";
            public const string AuditLogs      = "AuditLogs";
            public const string UsageMetrics   = "UsageMetrics";
            public const string UserActivity   = "UserActivity";
            // Live presence: ONE row per user (PK=TenantId, RowKey=SHA-256(lowercase UPN) hex), overwritten
            // on each authenticated web request. Self-maintaining (size = distinct users); "active now"
            // is a read-time LastSeen window filter, not row deletion. See UserPresenceMiddleware.
            public const string UserPresence   = "UserPresence";

            // Rules engine tables
            public const string RuleResults    = "RuleResults";
            public const string GatherRules    = "GatherRules";
            public const string AnalyzeRules   = "AnalyzeRules";
            public const string ImeLogPatterns = "ImeLogPatterns";
            public const string RuleStates     = "RuleStates";

            // App metrics tables
            public const string AppInstallSummaries = "AppInstallSummaries";
            public const string PlatformStats       = "PlatformStats";

            // Rule telemetry (daily per-rule fire/evaluation counters)
            public const string RuleStats           = "RuleStats";

            // F1 time attribution (insights spec §F1). Breakdowns: PK=TenantId, RK=SessionId —
            // one row per terminal session, computed once at the terminal transition (plus the
            // 30d self-healing maintenance backfill); deleted with the session via the deletion
            // manifest cascade + tenant offboarding partition wipe. Aggregates: PK=TenantId
            // (or "global"), RK="{yyyy-MM-dd}|{enrollmentClass}" — daily fleet rollups
            // (median/p75/p90 per segment, top blocking apps, what-if bounds), recomputed by the
            // rolling maintenance sweep; 180d retention like UsageMetrics.
            public const string SessionTimeBreakdowns    = "SessionTimeBreakdowns";
            public const string TimeAttributionAggregates = "TimeAttributionAggregates";

            // F2 device history / First-Time-Right (insights spec §F2). DeviceHistories:
            // PK=TenantId, RK=encoded normalized serial — one row per device key holding the
            // terminal-session chain (cap 20) + derived journey counts; written inline at the
            // session-terminal seam, healed by the rolling maintenance sweep (which also drops
            // refs of deleted sessions tombstone-driven and deletes emptied rows). Deliberately
            // NOT in the per-session deletion manifest (the row spans many sessions); wiped on
            // tenant offboarding. DeviceJourneyAggregates: PK=TenantId (or "global"),
            // RK="{yyyy-MM-dd}" — daily FTR rollups (completed journeys, first-time-right count,
            // attempt histogram, junk-serial disclosure), additive across days; 180d retention
            // like UsageMetrics.
            public const string DeviceHistories         = "DeviceHistories";
            public const string DeviceJourneyAggregates = "DeviceJourneyAggregates";
            // VerdictCalibrationAggregates: PK=TenantId (or "global"), RK="{yyyy-MM-dd}" — daily
            // per-verdict-path buckets (count, derived, re-enrolled-within-7d, overridden-by-admin/
            // late-completion) the operator calibration matrix + drift radar read
            // (internal/docs/backend/verdict-calibration.md). Additive across days; 180d retention; regenerable.
            public const string VerdictCalibrationAggregates = "VerdictCalibrationAggregates";
            // Peer benchmark, computed once a day by the maintenance task peerBenchmark. Both tables:
            // PK=TenantId, RK=group key (PeerBenchmarkGroups) plus RK "tenant" for the figures that
            // belong to no group. TenantStats holds one organization's own figures per group (step A),
            // Results its comparison with the other organizations (step B, read by the route). Current
            // state only: every run rewrites a tenant's partition and deletes the rows of tenants
            // without sessions in the window or with PeerBenchmarkExcluded; offboarding wipes both.
            public const string PeerBenchmarkTenantStats = "PeerBenchmarkTenantStats";
            public const string PeerBenchmarkResults     = "PeerBenchmarkResults";
            // Peer benchmark over the months: each organization's comparison as it stood at the end of each finished
            // month, written once by the task peerBenchmark. PK=TenantId with RK "{yyyy-MM}|own|{group}" (own value
            // and position; follows the tenant's retention) and RK "{yyyy-MM}|others|{group}" (the other
            // organizations' typical value and middle half; 12 months). PK "global" holds one marker per finished
            // month (RK "{yyyy-MM}"). Every row ends with the outer bound at 365 days; offboarding and the exclusion
            // delete the tenant's partition.
            public const string PeerBenchmarkHistory     = "PeerBenchmarkHistory";

            // Configuration tables
            public const string TenantConfiguration = "TenantConfiguration";
            public const string AdminConfiguration  = "AdminConfiguration";

            // Admin tables
            public const string GlobalAdmins = "GlobalAdmins";
            public const string TenantAdmins   = "TenantAdmins";
            public const string McpUsers       = "McpUsers";

            // Delegated (scoped-global) admin assignments — "MSP mode". PK=delegated-admin UPN (lowercase),
            // RK=TenantId (lowercase). One row per (admin, managed-tenant) pair.
            public const string DelegatedAdmins = "DelegatedAdmins";

            // Tenant Groups — app-internal named bundles of tenants for delegated admins ("MSP mode").
            // Two row layouts share this table (RowKey discriminates):
            //   PK=groupId, RK="meta"     → group metadata (display name, creator).
            //   PK=groupId, RK=tenantId   → one membership row per tenant in the group (lowercase).
            // A delegated UPN assigned to a group (see TenantGroupAssignments) gains read scope to
            // every tenant in it. Tenant offboarding purges the membership rows (RowKey == tenantId).
            public const string TenantGroups = "TenantGroups";

            // Tenant Group assignments — which delegated-admin UPN is assigned to which group.
            // PK=UPN (lowercase), RK=groupId. Hot path: GetScopeAsync point-scans by PK to expand the
            // UPN's groups into the effective tenant set. NOT tenant-id-keyed: offboarding removes only the
            // assignments to the tenant's own self-service group (RowKey == "msp-{tenantId}").
            public const string TenantGroupAssignments = "TenantGroupAssignments";

            // Self-service delegation invitations + slot release holds of a managing (MSP) tenant.
            // PK=home (managing) tenant id, RK=invitationId. Lifecycle Pending → Accepted → Released (hold)
            // or Pending → Cancelled; "Expired" is derived. TenantId = the managed tenant once accepted, so
            // the offboarding property wipe purges rows for an offboarded MANAGED tenant; the home tenant's
            // own offboarding wipes the partition (exact-PK bucket).
            public const string DelegationInvitations = "DelegationInvitations";

            // Admin identity bindings — the immutable Entra identity (tid + oid) behind every UPN that holds a
            // cross-tenant role (GlobalAdmins, DelegatedAdmins, TenantGroupAssignments). PK="Bindings",
            // RK=UPN (lowercase). The API accepts tokens from ANY Entra tenant and upn/preferred_username are
            // mutable and reusable across tenants, so a role row alone must never confer access: the role
            // services resolve a role ONLY when the caller's JWT tid (and, once pinned, oid) match this row.
            // TenantId = the admin's HOME tenant; tenant offboarding purges bindings homed in that tenant.
            public const string AdminIdentityBindings = "AdminIdentityBindings";

            // Preview gating (temporary — remove after GA)
            public const string PreviewWhitelist = "PreviewWhitelist";
            public const string PreviewConfig    = "PreviewConfig";

            // User-submitted feedback. Survives tenant offboarding by design (NOT in any
            // wipe list) — feedback from offboarded tenants is exactly the data we want to
            // keep for product learning. Two partition layouts share this table:
            //   PK="InApp",       RK=upn               → in-app star rating + comment.
            //   PK="Offboarding", RK=historyRowKey     → free-form farewell comment
            //                                            captured during the drain barrier.
            public const string Feedback         = "Feedback";

            // Device blocking
            public const string BlockedDevices = "BlockedDevices";

            // Version-based blocking
            public const string BlockedVersions = "BlockedVersions";

            // Session reports (feedback from Tenant Admins)
            public const string SessionReports = "SessionReports";

            // Custom rules submitted for the community pool. PK = "submissions" for every tenant,
            // RK = {invertedTicks}_{submissionId} (the SessionReports layout); tenant views and the
            // point lookup are property filters — a submission is a rare, deliberate act, so the
            // partition stays small enough that a second key layout would cost more than it saves.
            public const string RuleSubmissions = "RuleSubmissions";

            // MCP client registrations of a tenant (Tenant Admin, portal). PK = "registrations" for every
            // tenant, RK = registration id (32 hex); the MCP proxy's anonymous lookup is a point read, the
            // tenant list a TenantId property filter (at most ten rows per tenant).
            public const string McpClientRegistrations = "McpClientRegistrations";

            // Bootstrap sessions (OOBE pre-enrollment agent deployment)
            public const string BootstrapSessions = "BootstrapSessions";

            // Global Admin in-app notifications (persistent until dismissed)
            public const string GlobalNotifications = "GlobalNotifications";

            // Tenant-scoped in-app notifications (persistent until dismissed, PartitionKey = tenantId)
            public const string TenantNotifications = "TenantNotifications";

            // Per-tenant per-model dedup tracker for hardware-rejection bell notifications.
            // PartitionKey = tenantId, RowKey = "{manufacturer-lower}|{model-lower}". Lifetime dedup.
            public const string HardwareRejectionNotificationTracker = "HardwareRejectionNotificationTracker";

            // Delivery record per notification channel (PartitionKey = lowercase tenant id or the
            // platform scope for ops channels, RowKey = channel id). Written on every channel send;
            // also the dedup of the "channel failing" bell (one per failing episode).
            public const string NotificationChannelHealth = "NotificationChannelHealth";

            // Vulnerability data cache (CPE mappings, CVE data)
            public const string VulnerabilityCache = "VulnerabilityCache";

            // Vulnerability reports per session (like RuleResults but for CVE correlation)
            public const string VulnerabilityReports = "VulnerabilityReports";

            // Persistent software inventory per tenant (aggregated from enrollment snapshots)
            public const string SoftwareInventory = "SoftwareInventory";

            // One side-row per inventory-correlated session, keyed by (tenantId, sessionId).
            // Drives at-most-once-per-session inventory counter increments via delta-update,
            // and gives the cascade-delete the exact decrement keys at preflight time.
            // Written by VulnerabilityCorrelationService (PR2); read by DeletionManifestBuilder (PR1).
            public const string SessionInventoryContributions = "SessionInventoryContributions";

            // SLA breach status per tenant (one row per tenant, RowKey = "status").
            // Persists across host recycles so SLA-breach notifications can be throttled
            // reliably and a GA cross-tenant overview can be served without re-aggregation.
            public const string SlaTenantStatus = "SlaTenantStatus";

            // Agent-queryable indexes (for MCP API)
            public const string EventTypeIndex = "EventTypeIndex";
            public const string DeviceSnapshot = "DeviceSnapshot";
            public const string CveIndex = "CveIndex";

            // Pre-auth distress reports (unverified agent error signals)
            public const string DistressReports = "DistressReports";

            // User usage tracking (per-user, per-day, per-endpoint)
            public const string UserUsageLog = "UserUsageLog";

            // MCP tenant usage counters for the organization-wide quota (PK = tenantId,
            // RK = {yyyyMMdd}_{oid}): one partition read per quota check, no hot row.
            public const string McpTenantUsage = "McpTenantUsage";

            // Operational events (vital infrastructure signals for Global Admin Ops dashboard)
            public const string OpsEvents = "OpsEvents";

            // The last run of every maintenance task and of the run as a whole (D-460): PartitionKey "task"
            // (RowKey = task name) or "run" (RowKey "last" / "lastSkipped"). No tenant rows, no backup: an
            // empty table only means every scheduled task is due once.
            public const string MaintenanceTaskState = "MaintenanceTaskState";

            // IME version history (permanent archive, survives data retention)
            public const string ImeVersionHistory = "ImeVersionHistory";

            // Per-IME-version pattern hit statistics (PartitionKey = IME version, RowKey = patternId),
            // fed by the agent's session-end ime_pattern_hits event. Permanent platform statistic:
            // the drift baseline needs the established versions to stay comparable.
            public const string ImePatternStats = "ImePatternStats";

            // Lightweight index of sessions that have events (for orphan detection)
            public const string EventSessionIndex = "EventSessionIndex";

            // Short-lived "session was deleted" markers, written by the cascade-delete worker
            // immediately before the FINAL tombstone removes the Sessions row. Read by
            // SessionDeletionGuard when a writer (register / ingest) sees a missing Sessions row:
            // marker present → reject with 410 Gone. Pruned by SessionDeletionMaintenanceFunction
            // after the tombstone-retention window expires (default 7 days). PartitionKey =
            // {TenantId}, RowKey = {SessionId}.
            public const string SessionTombstones = "SessionTombstones";

            // V2 Decision Engine primary tables (Plan §M5).
            // SignalLog (input-truth) and Journal (decision-truth) projected to the backend for
            // operator analysis (read directly, no API reader). Both partitioned by {TenantId}_{SessionId}.
            public const string Signals             = "Signals";
            public const string DecisionTransitions = "DecisionTransitions";

            // Tenant offboarding audit (cascade-worker plan, Rev 9). Houses three
            // PartitionKey patterns side-by-side:
            //   - "OffboardingMarker"   (1 row/tenant,  RK=tenantId) active 403-gate marker
            //   - "OffboardingHistory"  (N rows/tenant, RK="{yyyyMMddHHmmssfff}_{tenantId}") audit trail
            //   - "OffboardingByTenant" (1 row/tenant,  RK=tenantId) O(1) re-onboarding pointer
            // Marker survives the Completed transition for at least 15min so that warm
            // function-instance caches of TenantConfiguration cannot leak auth after wipe.
            // See OffboardingPartitionKeys for the canonical PK string literals.
            public const string OffboardingAudit = "OffboardingAudit";

            // Tenant offboarding customs archive (PR3.B). Phase 2.D-archive writes a
            // snapshot of every GatherRules / AnalyzeRules / ImeLogPatterns row keyed by
            // PK=tenantId before the originals are safe-wiped, so a Global Admin can
            // review them post-offboarding from the /admin/customs-archive page.
            //   - PartitionKey = "{normalizedTenantId}_{historyRowKey}" (one partition per offboarding run)
            //   - RowKey       = "{originalTable}_{base64url(originalRowKey)}"
            // Lives forever; cleanup is operator-driven via the admin UI.
            public const string TenantOffboardingCustomsArchive = "TenantOffboardingCustomsArchive";

            // Graph add-on permission feature — cache for Intune script display names.
            // PartitionKey = tenantId, RowKey = "{Kind}_{ScriptId}" or "{Kind}_$meta".
            // Daily cleanup function evicts entries older than the TTL.
            public const string ScriptNameCache = "ScriptNameCache";

            // Pre-write snapshots of the two single-row config entities, taken by
            // TableConfigRepository immediately before an overwriting save so any config
            // change can be reverted. NOT a generic mechanism — only TenantConfiguration
            // and AdminConfiguration share the single-row-overwrite pattern this protects.
            //   - PartitionKey = normalized tenantId (tenant config)
            //                    or AdminConfiguration's "GlobalConfig" (admin config)
            //   - RowKey       = "{DateTime.MaxValue.Ticks - nowTicks:D19}_{8-char guid}" (newest first)
            // Pruned to the newest ConfigBackupKeepCount per partition on every write;
            // the tenant partition is wiped by the offboarding cascade.
            public const string ConfigurationBackups = "ConfigurationBackups";

            // Critical-table backup/restore job tracking (plan §PR1). Single-partition
            // PK="BackupJobs", RK={jobId}. Persists per-job state machine
            // (Queued / Running / Completed / Failed / Skipped / BlockedTerminal),
            // backupOutcome (Success / Partial) for Kind=Backup jobs, and lastHeartbeatUtc
            // for the watchdog (5min staleness threshold for Running, 60min for Queued).
            public const string BackupJobs = "BackupJobs";

            // Human-entered per-session verdict + note, role-separated into lanes
            // (operator / tenantadmin / globaladmin — the globaladmin lane is
            // platform-internal and filtered out for tenant callers).
            //   - PartitionKey = tenantId
            //   - RowKey       = "{sessionId}_{lane}"
            // One row per session + lane, edited in place. Wiped on tenant offboarding,
            // cascade-deleted with the session, and in the critical-backup set because
            // annotations are hand-labeled rule-quality data.
            public const string SessionAnnotations = "SessionAnnotations";

            // Point-read lookup sessionId → tenantId (Fragilitätsaudit P6.1). Replaces the
            // cross-partition SessionsIndex scan the global-scope endpoints paid to resolve a
            // session's owning tenant.
            //   - PartitionKey = sessionId, RowKey = "tenant", property TenantId
            // Written on session registration; legacy sessions are healed lazily (scan
            // fallback writes the row on first resolve). Cascade-deleted with the session
            // (manifest step right before the tombstone); rebuildable from Sessions, so
            // NOT in the critical-backup set.
            public const string SessionTenantLookup = "SessionTenantLookup";

            // Web Push channel (plan push-relay). PushDevices and PushPairingGrants are credentials
            // (CredentialBearing: denied on the raw table surface, TableQueryFunction); none of the
            // four is in the critical-table backup (re-pairing is the recovery path) and none
            // carries anything the portal did not already show the owner.
            //   PushDevices       PK = scope ("platform" or tenantId), RK = deviceId. One paired
            //                     device: endpoint + keys (RFC 8291), owner (UPN/oid/home tenant),
            //                     hashed device secret, VAPID kid, status, delivery + flood counters.
            //   PushOwners        PK = owner's HOME tenant, RK = oid. LastSignInUtc stamped once per
            //                     portal sign-in — the freshness source that retires devices of
            //                     people who stopped signing in (roles are app-internal, never
            //                     Entra-synchronized) — with ClaimRole, the Entra app-role member
            //                     role of a person without a TenantAdmins row. Never pruned on its own.
            //   PushPairingGrants PK = "grant", RK = SHA-256(code). Ten-minute one-shot pairing
            //                     codes; TenantId property for the offboarding property wipe;
            //                     expired lazily on redeem and by the maintenance sweep.
            //   PushSessionWatches PK = tenantId, RK = "{sessionId}_{oid}". "Notify me when this
            //                     session ends"; consumed at the terminal status.
            public const string PushDevices = "PushDevices";
            public const string PushOwners = "PushOwners";
            public const string PushPairingGrants = "PushPairingGrants";
            public const string PushSessionWatches = "PushSessionWatches";

            // E-mail updates (plan email-updates-subscription). CredentialBearing: the main row holds a
            // person's address and the plain unsubscribe token. Not in the critical-table backup:
            // subscribing again is the recovery path.
            //   PK = the person's HOME tenant (lowercase), RK = oid. One subscription: address,
            //        topics, Pending/Confirmed, hashed confirmation code with its expiry, the
            //        confirmation-mail counter of the last 24 hours, consent timestamps, and the
            //        unsubscribe token of this address (a new address gets a new one). Ending a
            //        subscription while the counter window is open leaves a rest row (status none,
            //        counter only), so ending and subscribing again does not reset the limit.
            //   PK = "confirm", RK = SHA-256(code)  } lookup rows of the anonymous routes, each with
            //   PK = "unsub",   RK = SHA-256(token) } TenantId (lowercase) and Oid. Written before and
            //        deleted after the main row, so an orphan only ever points at nothing; the
            //        emailUpdates maintenance task removes orphans, lapsed requests and closed rests.
            public const string EmailUpdateSubscriptions = "EmailUpdateSubscriptions";

            // Change signals between backend processes. A row says "the rows behind this per-process
            // read cache changed" and nothing else: no values, no device identifiers, no codes.
            //   PK = "s", RK = zero-padded UTC ticks of the write + a random suffix, so "everything
            //        since" is one short range read however many rows the table holds. Area (which
            //        cache), Scope (a tenant id, "global" or "*"), Origin (the writing process), Role.
            // Rows older than a day are deleted by the maintenance run. Not in the critical-table
            // backup: a lost signal only means a cached copy lives out its own lifetime.
            public const string CacheSignals = "CacheSignals";

            /// <summary>
            /// Returns all table names for initialization
            /// </summary>
            public static string[] All => new[]
            {
                Sessions,
                SessionsIndex,
                Events,
                AuditLogs,
                UsageMetrics,
                UserActivity,
                UserPresence,
                RuleResults,
                GatherRules,
                AnalyzeRules,
                ImeLogPatterns,
                RuleStates,
                AppInstallSummaries,
                PlatformStats,
                SessionTimeBreakdowns,
                TimeAttributionAggregates,
                DeviceHistories,
                DeviceJourneyAggregates,
                VerdictCalibrationAggregates,
                PeerBenchmarkTenantStats,
                PeerBenchmarkResults,
                PeerBenchmarkHistory,
                TenantConfiguration,
                AdminConfiguration,
                GlobalAdmins,
                TenantAdmins,
                McpUsers,
                DelegatedAdmins,
                DelegationInvitations,
                TenantGroups,
                TenantGroupAssignments,
                AdminIdentityBindings,
                PreviewWhitelist,
                PreviewConfig,
                Feedback,
                BlockedDevices,
                BlockedVersions,
                SessionReports,
                RuleSubmissions,
                McpClientRegistrations,
                BootstrapSessions,
                GlobalNotifications,
                TenantNotifications,
                HardwareRejectionNotificationTracker,
                NotificationChannelHealth,
                VulnerabilityCache,
                VulnerabilityReports,
                SoftwareInventory,
                SessionInventoryContributions,
                SlaTenantStatus,
                EventTypeIndex,
                DeviceSnapshot,
                CveIndex,
                DistressReports,
                UserUsageLog,
                McpTenantUsage,
                OpsEvents,
                MaintenanceTaskState,
                ImeVersionHistory,
                ImePatternStats,
                RuleStats,
                EventSessionIndex,
                SessionTombstones,
                Signals,
                DecisionTransitions,
                OffboardingAudit,
                TenantOffboardingCustomsArchive,
                ScriptNameCache,
                BackupJobs,
                ConfigurationBackups,
                SessionAnnotations,
                SessionTenantLookup,
                PushDevices,
                PushOwners,
                PushPairingGrants,
                PushSessionWatches,
                EmailUpdateSubscriptions,
                CacheSignals,
            };

            /// <summary>
            /// Tables whose rows are credentials (push endpoints, key material, hashed secrets,
            /// unsubscribe tokens). Denied on the raw table surface (GET global/raw/tables, MCP
            /// query_table) so a Global Admin's AI assistant can never receive a send capability for
            /// someone's phone, nor a subscriber's address and the token that ends the subscription.
            /// </summary>
            public static readonly string[] CredentialBearing = new[]
            {
                PushDevices,
                PushPairingGrants,
                EmailUpdateSubscriptions,
            };
        }

        /// <summary>
        /// Canonical PartitionKey strings stored in <see cref="TableNames.OffboardingAudit"/>.
        /// All three patterns coexist in the same table; consumers must always read by
        /// (PartitionKey, RowKey) point-lookup, never by table scan.
        /// </summary>
        public static class OffboardingPartitionKeys
        {
            /// <summary>Active 403 sperrmarker. RowKey = normalized tenantId. 1 row per active offboarding.</summary>
            public const string Marker = "OffboardingMarker";

            /// <summary>Chronological audit history. RowKey = "{yyyyMMddHHmmssfff}_{normalizedTenantId}". N rows per tenant.</summary>
            public const string History = "OffboardingHistory";

            /// <summary>O(1) pointer index for re-onboarding lookup. RowKey = normalized tenantId. 1 row per tenant.</summary>
            public const string ByTenant = "OffboardingByTenant";
        }

        /// <summary>
        /// Azure Blob Storage container names. Single source of truth for container strings
        /// so that storage helpers, cascade workers, and offboarding workers all agree.
        /// </summary>
        public static class BlobContainers
        {
            /// <summary>
            /// Houses cascade-deletion manifests (snapshot + progress blobs) under prefix
            /// <c>{tenantId}/{sessionId}/{manifestId}.{snapshot.json.gz | progress.json}</c>.
            /// 30d lifecycle delete + 3d soft delete = ~33d effective retention.
            /// Phase 2.E of tenant offboarding wipes this container by <c>{tenantId}/</c> prefix.
            /// </summary>
            public const string DeletionManifests = "deletion-manifests";

            /// <summary>
            /// Houses tenant-offboarding state blobs that MUST survive the deletion-manifests wipe.
            /// Currently: per-tenant Expectations-Blob written at the first handler pickup
            /// (<c>{tenantId}/{historyRowKey}.expectations.json</c>). Phase 2.E intentionally
            /// skips this container; Phase 2.G deletes the blob explicitly as its last step,
            /// with <see cref="Functions.Maintenance.OffboardingMarkerCleanupFunction"/> as a
            /// defense-in-depth second-pass.
            /// </summary>
            public const string OffboardingState = "offboarding-state";

            /// <summary>
            /// Hosted diagnostics destination: tenant agents may upload their diagnostics
            /// package directly into the backend's own storage account when the tenant admin
            /// opts in via <see cref="Models.TenantConfiguration.DiagnosticsUploadDestination"/>
            /// = <c>"Hosted"</c>. Blobs are tenant-scoped via a <c>{tenantId}/</c> prefix
            /// (<c>{tenantId}/AgentDiagnostics-{sessionId}-{ts}.zip</c>) so per-tenant
            /// enumeration + retention deletion can iterate exactly one tenant without
            /// cross-tenant exposure. The opposite destination, <c>"CustomerSas"</c>, leaves
            /// the blob in the customer's own storage and never touches this container.
            /// </summary>
            public const string HostedDiagnostics = "diagnostics";

            /// <summary>
            /// Operator-side session reports: the report ZIP a tenant admin submitted
            /// (<c>{tenantId}_{sessionId}_diag_request_{ts}.zip</c>), the preserved copy of the
            /// session's diagnostics archive (<c>…_diag_archive_{ts}.zip</c>) and diag-files
            /// reports (<c>{tenantId}_diag_files_{ts}.zip</c>). Flat namespace, never pruned.
            /// Read by the portal (SAS URL) and the MCP (HMAC ticket, proxied stream).
            /// </summary>
            public const string SessionReports = "session-reports";

            /// <summary>
            /// Critical-table backup destination. Daily timer + manual GA trigger write
            /// per-table NDJSON dumps under <c>{backupId}/{tableName}.ndjson</c> plus a
            /// final <c>{backupId}/manifest.json</c>. Maintenance lease sentinel lives
            /// at <c>_lock/maintenance.lock</c> in the same container — coordinates
            /// backup + restore jobs across worker/timer/single-row paths.
            /// Retention: the daily backup timer deletes runs older than 90 days but keeps the
            /// newest complete ones (<c>DataLifetimes</c> in the Functions project); there is no
            /// storage lifecycle rule. Account soft-delete keeps deleted blobs recoverable for a while.
            /// </summary>
            public const string CriticalTableBackups = "critical-table-backups";

            /// <summary>
            /// Permanent platform archive of IME (Intune Management Extension) installer
            /// binaries, one virtual folder per version:
            /// <c>{version}/IntuneWindowsAgent.msi</c> + <c>{version}/provenance.json</c>.
            /// Written by <c>ImeMsiArchiver</c> when a new IME version is first seen across
            /// the fleet (companion of <see cref="TableNames.ImeVersionHistory"/>, which is
            /// equally KeptByDesign). NOT tenant-scoped — blob paths are version-keyed, so
            /// tenant offboarding (Phase 2.E) deliberately never touches this container.
            /// No lifecycle rule: the archive is the point (build-to-build diffs of
            /// Microsoft's rollouts). Private by default (SDK CreateIfNotExists).
            /// </summary>
            public const string ImeArchive = "ime-archive";
        }

        /// <summary>
        /// Azure Storage Queue names. Queues feed async fan-out / reconciliation paths
        /// that would otherwise block the hot ingest loop.
        /// </summary>
        public static class QueueNames
        {
            /// <summary>
            /// Name of the host connection every <c>[QueueTrigger]</c> function binds to
            /// (<c>Connection = TriggerConnection</c>). Resolved by the Functions HOST, not by the
            /// worker's DI, so it is its own app setting: in Azure the identity form
            /// <c>DataStorage__queueServiceUri</c> pointing at the data storage account (the
            /// Managed Identity holds Storage Queue Data Contributor there); locally a plain
            /// connection string under <c>DataStorage</c>. Producers keep using
            /// <c>QueueClientFactory</c> — same account, same queues.
            /// </summary>
            public const string TriggerConnection = "DataStorage";

            /// <summary>
            /// Durable channel notifications from the agent hot paths (terminal enrollment alerts
            /// in ingest, hardware rejection in distress). Producer = <c>INotificationDispatchProducer</c>;
            /// consumer = <c>NotificationDispatchQueueFunction</c>, which re-resolves the envelope's
            /// channel ids against the tenant config and sends. Replaced fire-and-forget sends the
            /// host did not count as open work at shutdown. Poison suffix <c>-poison</c>,
            /// max-dequeue 5.
            /// </summary>
            public const string NotificationDispatch = "notification-dispatch";

            /// <summary>
            /// Auto-analyze fan-out at session end (enrollment_complete / enrollment_failed)
            /// and after async vulnerability correlation. Replaces the in-function
            /// fire-and-forget Task.Run that could be killed mid-flight by Functions
            /// scale-in. Consumer runs <c>RuleEngine.AnalyzeSessionAsync</c> and persists
            /// rule results. Manual "Analyze Now" remains the user-side fallback.
            /// </summary>
            public const string AnalyzeOnEnrollmentEnd = "analyze-on-enrollment-end";

            /// <summary>
            /// Vulnerability correlation fan-out triggered by the shutdown <c>software_inventory_analysis</c>
            /// event. Replaces the in-function fire-and-forget <c>Task.Run</c> in
            /// <c>EventIngestProcessor</c> that could be killed by Functions scale-in, leaving the
            /// session without a vulnerability report (manual "Analyze Now" was the only recovery).
            /// Consumer runs <c>VulnerabilityCorrelationService.CorrelateAsync</c>, stores the report,
            /// emits the synthetic <c>vulnerability_report</c> event, and enqueues a downstream
            /// re-analyze on <see cref="AnalyzeOnEnrollmentEnd"/> with
            /// <c>ReasonVulnerabilityCorrelated</c> so vulnerability-driven analyze rules can fire.
            /// </summary>
            public const string VulnerabilityCorrelate = "vulnerability-correlate";

            /// <summary>
            /// Cascade-delete worker queue (PR3+). Producer (admin click or maintenance retention
            /// fan-out) writes one envelope per session-to-delete after acquiring the
            /// <c>DeletionState=Preparing</c> CAS lock and uploading the snapshot blob. Worker
            /// (PR4) drains the queue, deletes by exact (PK, RK) per the manifest, and tombstones
            /// the Sessions row. Poison suffix <c>-poison</c>, max-dequeue 5.
            /// </summary>
            public const string SessionDeletion = "session-deletion";

            /// <summary>
            /// Tenant offboarding cascade-worker queue. Producer (TenantOffboardFunction) writes
            /// one envelope per tenant after inserting the History/Pointer/Marker rows in
            /// <see cref="TableNames.OffboardingAudit"/>. Worker (TenantOffboardingWorker)
            /// enumerates sessions, enqueues per-session cascades, drains against an
            /// Expectations-Blob in <see cref="BlobContainers.OffboardingState"/>, then safe-wipes
            /// all remaining tenant-scoped rows. Max-dequeue 5, paired with
            /// <see cref="TenantOffboardingPoison"/>.
            /// </summary>
            public const string TenantOffboarding = "tenant-offboarding";

            /// <summary>Poison sibling of <see cref="TenantOffboarding"/>.</summary>
            public const string TenantOffboardingPoison = "tenant-offboarding-poison";

            /// <summary>
            /// Delayed tenant auto-approve queue. Producer (AuthFunction first-login signup
            /// handler) enqueues one envelope per new tenant with a ~1-minute visibility delay;
            /// consumer (<c>TenantAutoApproveQueueFunction</c>) activates the tenant via the shared
            /// approval path if <c>AdminConfiguration.AutoApproveNewTenants</c> is enabled at
            /// processing time — otherwise the message is dropped and the tenant waits for
            /// manual approval. Poison suffix <c>-poison</c>, max-dequeue 5.
            /// </summary>
            public const string TenantAutoApprove = "tenant-auto-approve";

            /// <summary>
            /// Critical-table backup job queue. Producer = HTTP trigger
            /// <c>/api/global/backups/trigger</c> (fail-hard); consumer =
            /// <c>CriticalTableBackupQueueWorker</c> (self-managed BackgroundService, one message
            /// per receive, VisibilityTimeout=60min with 25min PopReceipt-renewal). Carries a small
            /// envelope <c>{ jobId }</c> — full state lives in <see cref="TableNames.BackupJobs"/>.
            /// Poison-suffix <c>-poison</c>, max-dequeue 5; Failed-state is persisted on
            /// Poison-Move (NOT on first throw — that would defeat retry).
            /// </summary>
            public const string CriticalTableBackup = "critical-table-backup-jobs";

            /// <summary>Poison sibling of <see cref="CriticalTableBackup"/>.</summary>
            public const string CriticalTableBackupPoison = "critical-table-backup-jobs-poison";

            /// <summary>
            /// Manual-trigger queue for the session-deletion maintenance run. Producer = HTTP
            /// trigger <c>/api/global/session-deletions/maintenance/trigger</c> (fail-hard);
            /// consumer = <c>SessionDeletionMaintenanceQueueWorker</c> (self-managed
            /// BackgroundService, VisibilityTimeout=60min — the run budget is 50min plus cushion).
            /// Carries a tiny envelope <c>{ triggeredBy }</c>; concurrency against the 12h timer
            /// is serialized by the session-deletion maintenance blob lease, not the queue.
            /// Poison-suffix <c>-poison</c>, max-dequeue 5.
            /// </summary>
            public const string SessionDeletionMaintenance = "session-deletion-maintenance";

            /// <summary>Poison sibling of <see cref="SessionDeletionMaintenance"/>.</summary>
            public const string SessionDeletionMaintenancePoison = "session-deletion-maintenance-poison";

            /// <summary>
            /// Queue of requested platform maintenance runs (D-460). Producer = HTTP trigger
            /// <c>/api/maintenance/trigger</c> (fail-hard, answers 202); consumer =
            /// <c>MaintenanceTriggerQueueFunction</c> (host-managed queue trigger that never throws,
            /// so a run is not delivered twice). Envelope <c>{ runId, triggeredBy, tasks, targetDate }</c>;
            /// concurrency against the 2h timer is serialized by the maintenance-run blob lease, not the
            /// queue. Poison-suffix <c>-poison</c>, max-dequeue 5.
            /// </summary>
            public const string MaintenanceTrigger = "maintenance-trigger";

            /// <summary>Poison sibling of <see cref="MaintenanceTrigger"/>.</summary>
            public const string MaintenanceTriggerPoison = "maintenance-trigger-poison";

            /// <summary>
            /// IME-MSI archive fan-out. Producer = <c>EventIngestProcessor</c> when
            /// <c>RecordImeVersionAsync</c> reports a genuinely NEW IME version (first sighting
            /// across the fleet — roughly monthly); consumer = <c>ImeMsiArchiveQueueFunction</c>,
            /// which downloads the installer from the CSP-reported
            /// <c>msiDownloadUrl</c> (host-allowlisted, size-capped) into
            /// <see cref="BlobContainers.ImeArchive"/> and merges the outcome into the
            /// <see cref="TableNames.ImeVersionHistory"/> row. Poison suffix <c>-poison</c>,
            /// max-dequeue 5.
            /// </summary>
            public const string ImeMsiArchive = "ime-msi-archive";
        }

        /// <summary>
        /// Critical tables that the daily backup feature snapshots. Order matters only for
        /// deterministic test output; the per-table loop is independent so a failure in
        /// one table does NOT block the others (Outcome=Partial covers that case).
        /// Four of these (<c>GlobalAdmins</c>, <c>TenantAdmins</c>, <c>McpUsers</c>,
        /// <c>DelegatedAdmins</c>) are gated to single-row restore in the API layer — full-table
        /// restore would reactivate disabled or re-create removed identities.
        /// <c>OffboardingAudit</c> additionally blocks replace-all (append-only audit).
        /// </summary>
        public static class CriticalBackupTables
        {
            public static readonly string[] All = new[]
            {
                TableNames.AdminConfiguration,
                TableNames.AdminIdentityBindings,
                TableNames.AnalyzeRules,
                TableNames.ConfigurationBackups,
                TableNames.DelegatedAdmins,
                TableNames.Feedback,
                TableNames.GatherRules,
                TableNames.GlobalAdmins,
                TableNames.ImeLogPatterns,
                TableNames.ImeVersionHistory,
                TableNames.McpUsers,
                TableNames.OffboardingAudit,
                TableNames.PreviewConfig,
                TableNames.PreviewWhitelist,
                TableNames.RuleStates,
                TableNames.SessionAnnotations,
                TableNames.TenantAdmins,
                TableNames.TenantConfiguration,
                TableNames.TenantGroupAssignments,
                TableNames.TenantGroups,
                TableNames.TenantOffboardingCustomsArchive,
            };

            /// <summary>
            /// Full-table restore is API-blocked on these — their rows grant access (an IsEnabled
            /// flag, or for a tenant group's membership rows their mere presence), so an accidental
            /// re-activation is a security incident. Single-row restore (with mandatory diff preview)
            /// remains allowed.
            /// </summary>
            public static readonly string[] AuthTablesFullRestoreForbidden = new[]
            {
                TableNames.GlobalAdmins,
                TableNames.TenantAdmins,
                TableNames.McpUsers,
                TableNames.DelegatedAdmins,
                TableNames.AdminIdentityBindings,
                TableNames.TenantGroupAssignments,
                TableNames.TenantGroups,
            };

            /// <summary>
            /// replace-all strategy is API-blocked on these — append-only audit semantics
            /// (orphan-deletion would erase audit history added after the backup).
            /// upsert-only remains allowed.
            /// </summary>
            public static readonly string[] AuditTablesReplaceAllForbidden = new[]
            {
                TableNames.OffboardingAudit,
            };
        }
    }
}
