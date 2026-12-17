using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace AutopilotMonitor.Shared.Models
{
    /// <summary>
    /// Tenant-specific configuration stored in Azure Table Storage
    /// PartitionKey = TenantId
    /// RowKey = "config"
    /// </summary>
    public class TenantConfiguration : IApiRequest
    {
        /// <summary>
        /// Tenant ID (PartitionKey in Table Storage)
        /// </summary>
        public string TenantId { get; set; } = default!;

        /// <summary>
        /// Domain of the onboarding member's UPN (e.g. contoso.com), seeded once by the first member
        /// login and never from an external identity. The name the tenant is shown under and that
        /// transactional mails render. It decides nothing about identity: which tenant a sign-in name
        /// belongs to is asked of Microsoft Entra.
        /// </summary>
        public string DomainName { get; set; } = default!;

        /// <summary>
        /// When the configuration was last updated
        /// </summary>
        public DateTime LastUpdated { get; set; }

        /// <summary>
        /// Updated by (user email or system)
        /// </summary>
        public string UpdatedBy { get; set; } = default!;

        /// <summary>
        /// UPN of the member whose first login onboarded this tenant. Set once in
        /// <c>HandleNewTenantDomainAsync</c> alongside <see cref="DomainName"/> and never
        /// overwritten; an external identity (guest) never sets it. Activation promotes this UPN,
        /// and only this one, to Tenant Admin, so background jobs that mutate
        /// <see cref="UpdatedBy"/> (e.g. global rate-limit sync) cannot leak a sentinel or a last
        /// writer into the TenantAdmins table. Null on rows that pre-date the field: such a tenant
        /// gets no promotion on activation.
        /// </summary>
        public string? OnboardedBy { get; set; }

        /// <summary>
        /// Version of the data processing agreement this tenant accepted —
        /// <see cref="Constants.CurrentDpaVersion"/> at that moment. Written once: with the onboarding
        /// when the first sign-in came through the get-started tick, otherwise when the portal's
        /// acceptance dialog is confirmed (<see cref="DpaAcceptancePending"/>). Never client-writable.
        /// Null on tenants onboarded before the field existed.
        /// </summary>
        public string? DpaVersion { get; set; }

        /// <summary>
        /// True while a tenant whose first sign-in skipped the get-started Terms + DPA tick has not
        /// confirmed them in the portal yet; the portal asks before anything else. Set only by the
        /// onboarding write, cleared by the acceptance endpoint. Tenants onboarded before the field
        /// existed never carry it, so they are never asked.
        /// </summary>
        public bool DpaAcceptancePending { get; set; }

        /// <summary>UPN of the user who accepted the Terms + DPA for this tenant; null when <see cref="DpaVersion"/> is null.</summary>
        public string? DpaAcceptedBy { get; set; }

        /// <summary>When the Terms + DPA were accepted for this tenant; null when <see cref="DpaVersion"/> is null.</summary>
        public DateTime? DpaAcceptedAt { get; set; }

        /// <summary>
        /// When a tenant admin finished the setup guide's recommended-settings step, applied or
        /// skipped. Written only by the setup-guide endpoint, never through the field patch.
        /// </summary>
        public DateTime? SetupGuideSettingsReviewedAt { get; set; }

        /// <summary>When a tenant admin finished the setup guide's hardware step; written like <see cref="SetupGuideSettingsReviewedAt"/>.</summary>
        public DateTime? SetupGuideHardwareReviewedAt { get; set; }

        /// <summary>
        /// When a tenant admin hid the setup guide from the dashboard for the whole tenant; null
        /// while it shows. The guide stays reachable from the help menu, which can bring it back.
        /// </summary>
        public DateTime? SetupGuideDismissedAt { get; set; }

        /// <summary>UPN of the admin who hid the setup guide; null when <see cref="SetupGuideDismissedAt"/> is null.</summary>
        public string? SetupGuideDismissedBy { get; set; }

        /// <summary>
        /// Address used to reach this tenant about the service itself — a technical problem,
        /// a security matter, or a change that needs an administrator's attention. Editable by
        /// the tenant's own admins under Settings → Tenant → Contact.
        /// <para>
        /// Seeded once at onboarding from the tenant's notification address if one was
        /// given, and never re-synced afterwards: from that point the value belongs to the
        /// tenant, and a later edit must not be overwritten by the onboarding source.
        /// </para>
        /// <para>
        /// Purpose-limited by design — service communication only. It is never used for
        /// marketing and never disclosed. Null means we have no way to reach this tenant,
        /// which is why enforcement actions cannot promise prior warning.
        /// </para>
        /// </summary>
        public string? ContactEmail { get; set; }

        /// <summary>
        /// Organization name behind this tenant, as the tenant's admins want it read by a
        /// support engineer — the counterpart of <see cref="ContactEmail"/> in the tenant's
        /// contact profile. Editable under Settings → Tenant → Contact.
        /// <para>
        /// Optional on Community. Together with <see cref="ContactEmail"/> it is required at
        /// the self-service Pro entry point (trial start) so a paying tenant is reachable and
        /// identifiable for support; it is never a runtime gate on Pro features, and a GA plan
        /// assignment does not require it (the admin UI warns instead).
        /// </para>
        /// <para>
        /// Never derived from <see cref="DomainName"/>: the domain is a technical label, the
        /// company name is what the tenant tells us. Null means not provided.
        /// </para>
        /// </summary>
        public string? CompanyName { get; set; }

        // ===== TENANT STATUS =====

        /// <summary>
        /// When this tenant was first onboarded: set to UtcNow when the tenant is created.
        /// Used for feedback eligibility checks (tenant must be old enough before prompting).
        /// </summary>
        public DateTime? OnboardedAt { get; set; }

        // ===== ENTRA APP REGISTRATION HOMING =====

        /// <summary>
        /// Client id of the Entra app registration this tenant is homed on. Drives which app
        /// mints Graph client-credential tokens and admin-consent URLs for the tenant, and which
        /// app the portal signs the tenant's users in with (via the auth/me "homedApp" field).
        /// Null = the legacy (pre-migration) app registration — the invariant for every tenant
        /// onboarded before the C4A8 move. Set to the primary client id at onboarding when the
        /// first login arrived via the primary app; flipped by a Global Admin after a tenant
        /// re-consents to the new app. Written only by onboarding and the app-homing flow; never
        /// writable through the field patch (TenantConfigPatchService.BaseDeniedFields).
        /// </summary>
        public string? HomedAppClientId { get; set; }

        /// <summary>
        /// Client id observed in the most recent portal login token's audience — pure
        /// observability for the app-reg migration (which app a tenant's users actually
        /// arrive through), never used for routing decisions. Written on change only.
        /// </summary>
        public string? LastAuthClientId { get; set; }

        /// <summary>
        /// When <see cref="LastAuthClientId"/> last changed (i.e. logins arrive via that app
        /// since this instant). Null on rows that pre-date the field.
        /// </summary>
        public DateTime? LastAuthClientIdSince { get; set; }

        // ===== ENTRA TENANT REGION =====

        /// <summary>
        /// The region Microsoft Entra ID publishes for this tenant in its sign-in metadata
        /// (<c>tenant_region_scope</c>, for example EU, NA or OC). Microsoft documents no fixed list of
        /// values, so the raw code is stored and nothing routes or gates on it. System-owned: written by
        /// the first login and the maintenance fill, never through the field patch. Null until looked up.
        /// </summary>
        public string? TenantRegionScope { get; set; }

        /// <summary>
        /// Microsoft's <c>tenant_region_sub_scope</c> next to <see cref="TenantRegionScope"/>: set only
        /// for US government community tenants (for example GCC), null otherwise. System-owned.
        /// </summary>
        public string? TenantRegionSubScope { get; set; }

        /// <summary>
        /// When Microsoft Entra ID first answered that it knows no tenant with this id (AADSTS90002 on
        /// the sign-in metadata), UTC. Operator metadata like the region: nothing gates on it. System-owned:
        /// set by the maintenance fill and the Global Admin tenant check, cleared by the next answer with
        /// metadata or a portal sign-in of the tenant's own users. Null while Entra knows the tenant.
        /// </summary>
        public DateTime? EntraTenantNotFoundSince { get; set; }

        /// <summary>
        /// When Microsoft Entra first refused this tenant's app token on an agent request, in the
        /// current episode. Only a suspicion: nothing is shown until
        /// <see cref="GraphAccessRejectionConfirmedAt"/> is set. System-owned, cleared by the next
        /// freshly issued token that carries an application permission.
        /// </summary>
        public DateTime? GraphAccessRejectedSince { get; set; }

        /// <summary>
        /// The Entra error of the rejection (for example AADSTS7000229), or NoApplicationRole for a
        /// token without any application permission; null when the response carried no code. System-owned.
        /// </summary>
        public string? GraphAccessRejectedCode { get; set; }

        /// <summary>
        /// When a later rejection confirmed the suspicion: the tenant's agents get no validation
        /// and the portal shows its notice. System-owned, cleared by the next freshly issued token
        /// that carries an application permission.
        /// </summary>
        public DateTime? GraphAccessRejectionConfirmedAt { get; set; }

        /// <summary>
        /// When Intune Enrollment Validation first held back a device in the current episode because
        /// the optional DeviceManagementManagedDevices.Read.All permission is not granted. Only a
        /// suspicion: nothing is shown until <see cref="IntuneDeviceBindingPermissionMissingConfirmedAt"/>
        /// is set. System-owned, cleared by the next freshly issued token that carries the permission.
        /// </summary>
        public DateTime? IntuneDeviceBindingPermissionMissingSince { get; set; }

        /// <summary>
        /// When the missing DeviceManagementManagedDevices.Read.All permission was confirmed at least
        /// 15 minutes after the first held device: the portal shows its notice. System-owned, cleared
        /// by the next freshly issued token that carries the permission or once the validation is off.
        /// </summary>
        public DateTime? IntuneDeviceBindingPermissionMissingConfirmedAt { get; set; }

        /// <summary>
        /// When Cloud PC validation first rejected a device in the current episode because the
        /// optional CloudPC.Read.All permission is not granted. Only a suspicion: nothing is shown
        /// until <see cref="CloudPcPermissionMissingConfirmedAt"/> is set. System-owned, cleared by
        /// the next freshly issued token that carries the permission.
        /// </summary>
        public DateTime? CloudPcPermissionMissingSince { get; set; }

        /// <summary>
        /// When the missing CloudPC.Read.All permission was confirmed at least 15 minutes after the
        /// first rejected device: the portal shows its notice. System-owned, cleared by the next
        /// freshly issued token that carries the permission or once the validation is off.
        /// </summary>
        public DateTime? CloudPcPermissionMissingConfirmedAt { get; set; }

        /// <summary>
        /// Whether this tenant is disabled/suspended
        /// If true, users from this tenant cannot log in
        /// Default: false
        /// </summary>
        public bool Disabled { get; set; } = false;

        /// <summary>
        /// Optional reason why the tenant was disabled
        /// Displayed to users attempting to log in
        /// </summary>
        public string? DisabledReason { get; set; }

        /// <summary>
        /// Optional date/time until which the tenant is disabled
        /// If set and in the past, the tenant can be automatically re-enabled
        /// If null, the tenant remains disabled until manually re-enabled
        /// </summary>
        public DateTime? DisabledUntil { get; set; }

        /// <summary>
        /// Operator control: when true, the MCP (AI assistant) surface is closed for this tenant — its
        /// members cannot open an MCP session and no MCP call may read it as a target, delegated (MSP)
        /// reads included. Platform roles bypass it. Blocks only requests marked X-Client-Source: mcp;
        /// portal and direct API use with a personal token are unaffected. Global Admin only.
        /// Default: false
        /// </summary>
        public bool McpDisabled { get; set; } = false;

        /// <summary>
        /// Optional reason why MCP access was disabled. Shown to the caller in the 403 response.
        /// </summary>
        public string? McpDisabledReason { get; set; }

        /// <summary>
        /// How many MCP client registrations this tenant may hold. Null = the platform default
        /// (one); set by a Global Admin on request, 1-10. Global-Admin-only (TenantConfigPatchService.GaOnlyFields).
        /// </summary>
        public int? McpClientRegistrationLimit { get; set; } = null;

        /// <summary>
        /// Operator control: the tenant withdrew its instruction for detection-improvement analysis (DPA
        /// purpose 4). Platform-role reads without a tenant filter leave its sessions out (DetectionOptOutService);
        /// a read that names the tenant or one of its sessions still works and is marked support-only.
        /// Aggregates, retention and maintenance are unaffected. Global Admin only.
        /// Default: false
        /// </summary>
        public bool DetectionImprovementOptOut { get; set; } = false;

        /// <summary>
        /// Optional operator note for <see cref="DetectionImprovementOptOut"/>, e.g. the support ticket and its date.
        /// </summary>
        public string? DetectionImprovementOptOutReason { get; set; }

        /// <summary>
        /// Operator control: the tenant is out of the peer benchmark. It sees no comparison, Global Admins
        /// included, and contributes no values to the comparisons of other organizations; the next
        /// computation removes its stored figures. For a contract that requires it and for operator, demo
        /// and test tenants. Global Admin only.
        /// Default: false
        /// </summary>
        public bool PeerBenchmarkExcluded { get; set; } = false;

        /// <summary>
        /// Operator control: the tenant sees its own peer benchmark but contributes no values to the comparisons
        /// of other organizations. Its own figures include its virtual machines, and every group uses the 60-day
        /// window with at least 10 succeeded enrollments. For a demo tenant whose enrollments run on virtual
        /// machines. <see cref="PeerBenchmarkExcluded"/> wins when both are set. Global Admin only.
        /// Default: false
        /// </summary>
        public bool PeerBenchmarkViewOnly { get; set; } = false;

        /// <summary>
        /// Optional operator note for <see cref="PeerBenchmarkExcluded"/> or <see cref="PeerBenchmarkViewOnly"/>,
        /// e.g. the contract, the ticket or the demo.
        /// </summary>
        public string? PeerBenchmarkExcludedReason { get; set; }

        // ===== SECURITY SETTINGS =====

        /// <summary>
        /// Optional per-tenant override for the device (agent/cert) API rate limit.
        /// If null, the effective limit is the global <c>AdminConfiguration.GlobalRateLimitRequestsPerMinute</c>.
        /// If set, this value takes precedence. Global-Admin-only (TenantConfigPatchService.GaOnlyFields).
        /// </summary>
        public int? CustomRateLimitRequestsPerMinute { get; set; } = null;

        /// <summary>
        /// Optional per-tenant override for the user (portal/JWT) API rate limit applied to
        /// standard users (Tenant Admins, Operators, Viewers). If null, the effective limit is the
        /// global <c>AdminConfiguration.UserRateLimitRequestsPerMinute</c>. Global-Admin-only.
        /// Note: Global Admins are rate-limited by the global GlobalAdminRateLimitRequestsPerMinute
        /// (cross-tenant), so this override does not apply to them.
        /// </summary>
        public int? CustomUserRateLimitRequestsPerMinute { get; set; } = null;

        /// <summary>
        /// Tenant plan tier. Determines default API rate limits and feature gates.
        /// Write-side values: "community", "pro". The legacy stored values "enterprise" (resolves
        /// to Pro) and "free" (resolves to Community) remain readable — see
        /// FeatureEntitlementCatalog. Managed by Global Admins.
        /// </summary>
        public string PlanTier { get; set; } = "free";

        /// <summary>
        /// End of the tenant's Pro trial (UTC). While this is in the future the tenant's
        /// effective edition is Pro regardless of <see cref="PlanTier"/>. Null = no trial.
        /// Expiry degrades the tenant to Community at read time — no timer involved.
        /// </summary>
        public DateTime? TrialExpiresUtc { get; set; }

        /// <summary>
        /// When the tenant's Pro trial was started (UTC). Informational/audit only.
        /// </summary>
        public DateTime? TrialStartedUtc { get; set; }

        /// <summary>
        /// Whether the tenant has used its one self-service trial. Once true, further trials can
        /// only be granted by a Global Admin via the plan management endpoint (which does not
        /// reset this flag).
        /// </summary>
        public bool TrialConsumed { get; set; }

        /// <summary>
        /// Who granted/started the trial (UPN of the self-service caller or the Global Admin).
        /// </summary>
        public string? TrialGrantedBy { get; set; }

        /// <summary>
        /// When the tenant's EFFECTIVE edition last dropped Pro → Community via the plan
        /// endpoint (UTC). Anchors the retention downgrade grace period: for
        /// RetentionDowngradeGraceDays after losing Pro the retention cap stays at the Pro
        /// value so a downgrade (e.g. non-payment) does not immediately hard-delete data
        /// older than the Community cap. Trial expiry needs no write — TrialExpiresUtc
        /// itself is the anchor there. Cleared whenever the tenant becomes effectively Pro
        /// again. Backend-only: not delivered to the agent (no ConfigVersion impact).
        /// </summary>
        public DateTime? ProDowngradedUtc { get; set; }

        /// <summary>
        /// Global-Admin override of the delegated ("MSP") tenant slot limit — how many distinct customer
        /// tenants users homed in this tenant may manage. Null = the plan entitlement applies
        /// (Community 0, Pro 2); a value applies regardless of edition (pre-provisioning a package),
        /// while USING delegation still requires Pro. Mutable only via the plan endpoint. Backend-only:
        /// not delivered to the agent (no ConfigVersion impact).
        /// </summary>
        public int? MaxDelegatedTenantsOverride { get; set; }

        /// <summary>
        /// Global-Admin override of the tenant's MCP usage plan — the NAME of a SectionUsagePlans plan
        /// (AdminConfiguration.PlanTierDefinitionsJson), e.g. "msp". Applies to the WHOLE tenant: every
        /// member's default user plan (a per-user McpUsers override still wins) AND the organization-wide
        /// windows. Null/blank = the edition default (community/pro). Does NOT change the edition — Pro
        /// feature gates stay on PlanTier. Mutable only via the plan endpoint (validated against the plan
        /// definitions there). Backend-only: not delivered to the agent (no ConfigVersion impact).
        /// </summary>
        public string? McpUsagePlanOverride { get; set; }

        /// <summary>
        /// Sales/support bookkeeping: whether this tenant PAYS for its plan (as opposed to a Pro tier
        /// assigned by support, a trial, or Pro conferred by a managing tenant). Carries NO entitlement
        /// — the effective edition is resolved from PlanTier/TrialExpiresUtc/ManagedByProTenantId
        /// only. Mutable only via the plan endpoint (Global Admin); shown in the operator tenant list,
        /// never in feature flags or any customer-facing surface. Backend-only: not delivered to the
        /// agent (no ConfigVersion impact).
        /// </summary>
        public bool PayingCustomer { get; set; }

        /// <summary>
        /// READ-TIME PROJECTION, NEVER STORED: the permanent-Pro tenant that currently manages this
        /// tenant through a self-service delegation (member of that tenant's owned <c>msp-{tid}</c>
        /// Tenant Group), or null. Populated by the backend's configuration loader on every read path
        /// from the Tenant Groups index; the table repository has no column for it and the patch
        /// endpoint denies it. While set, the tenant's effective edition is Pro with source "msp"
        /// (no delegation right of its own) — the delegation ending, the managing tenant losing its
        /// permanent Pro tier, or its offboarding all revert this automatically because nothing is
        /// written here. Not delivered to the agent (no ConfigVersion impact).
        /// </summary>
        public string? ManagedByProTenantId { get; set; }

        /// <summary>
        /// Hardware whitelist: Allowed manufacturers (supports wildcards like "Dell*")
        /// Comma-separated list
        /// </summary>
        public string ManufacturerWhitelist { get; set; } = "Dell*,HP*,Lenovo*,Microsoft Corporation";

        /// <summary>
        /// Hardware whitelist: Allowed models (supports wildcards like "Latitude*")
        /// Comma-separated list
        /// Default: "*" (all models allowed)
        /// </summary>
        public string ModelWhitelist { get; set; } = "*";

        /// <summary>
        /// Whether to validate devices against Intune Autopilot device registration
        /// Requires Graph API integration (admin consent for DeviceManagementServiceConfig.Read.All)
        /// </summary>
        public bool ValidateAutopilotDevice { get; set; } = false;

        /// <summary>
        /// Whether to validate devices against Intune Corporate Device Identifiers
        /// (manufacturer + model + serial number, read from importedDeviceIdentities).
        /// Requires Graph API integration (admin consent for DeviceManagementServiceConfig.Read.All)
        /// </summary>
        public bool ValidateCorporateIdentifier { get; set; } = false;

        /// <summary>
        /// Whether to validate devices against the Windows Autopilot device preparation "Device association"
        /// catalog via Graph (<c>tenantAssociatedDevices</c>, serial number match). One of the accepting methods
        /// of the device-validation gate, evaluated after the Autopilot and Corporate Identifier lookups
        /// (see SecurityValidator). Device association is GA since 2026-08-25; associated devices are marked
        /// corporate-owned by Intune itself, so no corporate identifier exists for them.
        /// Requires the same Graph permission as the other validators (DeviceManagementServiceConfig.Read.All).
        /// </summary>
        public bool ValidateDeviceAssociation { get; set; } = false;

        /// <summary>
        /// Whether to validate Windows 365 Cloud PCs as a fallback when the Autopilot /
        /// Corporate Identifier lookups miss. Cloud PCs are provisioned by the Windows 365
        /// service and are structurally never Autopilot-registered; this validator instead
        /// resolves the Intune device id from the (chain-validated) MDM client certificate's
        /// Subject CN and requires a matching <c>cloudPC</c> object
        /// (<c>virtualEndpoint/cloudPCs</c>, <c>managedDeviceId eq CN</c>) in the tenant.
        /// Only service-provisioned Cloud PCs have such an object, so no other enrolled
        /// device can pass this stage. Requires the optional Graph permission
        /// CloudPC.Read.All (feature "W365CloudPcValidation" in the grant script).
        /// </summary>
        public bool ValidateCloudPcDevice { get; set; } = false;

        /// <summary>
        /// Intune Enrollment Validation: the last accepting method of the device-validation gate.
        /// Resolves the Intune managedDevice id carried in the agent client certificate's Subject
        /// CN against this tenant's own managedDevices inventory and admits the device when it is
        /// an enrolled device of the tenant, without any pre-registration (Autopilot hash,
        /// corporate identifier, device association). Evaluated only when no earlier validator
        /// admitted the device. Requires the optional Graph permission
        /// DeviceManagementManagedDevices.Read.All (feature "IntuneDeviceBinding" in the grant script).
        /// </summary>
        public bool ValidateIntuneDeviceBinding { get; set; } = false;

        /// <summary>
        /// Emergency bypass for agent security gate (Global Admin use only).
        /// If true, agent requests are accepted even when no device validation is enabled
        /// (see <see cref="HasAnyDeviceValidation"/>).
        /// Default: false
        /// </summary>
        public bool AllowInsecureAgentRequests { get; set; } = false;

        // ===== DATA MANAGEMENT SETTINGS =====

        /// <summary>
        /// Data retention period in days
        /// Sessions and events older than this will be deleted by the daily maintenance job
        /// Default: 90 days
        /// </summary>
        public int DataRetentionDays { get; set; } = 90;

        /// <summary>
        /// Session inactivity timeout in hours. Once an "InProgress" session is idle past this, the
        /// maintenance sweep reclassifies it out of "InProgress" (see
        /// tasks/enrollment-status-reclassification.md): if Device Setup already finished it
        /// becomes AwaitingUser (non-terminal), otherwise it eventually settles as the terminal,
        /// non-failure Incomplete state once <see cref="SessionGraceHours"/> elapses — it is NOT
        /// counted as a failure. This prevents stalled sessions from running indefinitely and skewing statistics.
        /// Recommended: Use the same value as your ESP (Enrollment Status Page) timeout
        /// Default: 5 hours
        /// </summary>
        public int SessionTimeoutHours { get; set; } = 5;

        /// <summary>
        /// Grace window in hours for a session that reached the inactivity timeout with Device Setup
        /// already provisioned but no completion signal yet (tasks/enrollment-status-reclassification.md).
        /// At <see cref="SessionTimeoutHours"/> such a session becomes AwaitingUser (non-terminal) instead
        /// of Failed; only after this window elapses without a completion does it graduate to the terminal,
        /// non-failure Incomplete state.
        /// <para>
        /// 0 (default) = auto-derive: <c>AbsoluteMaxSessionHours + buffer</c> (= 48h + 3h = 51h with defaults). The
        /// grace is always floored at the agent's absolute session-age cap plus buffer — until that cap fires
        /// the agent may still be legitimately enrolling, and because the cap is silent to the backend anything
        /// still quiet past cap+buffer is provably dead. A non-zero value acts as an override but can only
        /// raise the effective grace above that floor, never below it (see EnrollmentTimeoutClassifier.ResolveGraceHours).
        /// </para>
        /// </summary>
        public int SessionGraceHours { get; set; } = 0;

        // ===== PAYLOAD SETTINGS =====

        /// <summary>
        /// Maximum decompressed ingest-batch payload size in MB, enforced on the JSON-array
        /// ingest path (<c>/api/agent/telemetry</c>) — DoS/memory-exhaustion protection.
        /// The property name is historical (from the removed V1 NDJSON path); scope is
        /// shape-agnostic. Default: 5 MB.
        /// Table-only setting (not editable via the tenant-config public API).
        /// </summary>
        public int MaxNdjsonPayloadSizeMB { get; set; } = 5;

        // ===== AGENT COLLECTOR SETTINGS =====

        /// <summary>
        /// Enable Performance Collector (CPU, memory, disk, network monitoring)
        /// Generates ~1 event per interval - can create significant traffic
        /// Default: true
        /// </summary>
        public bool EnablePerformanceCollector { get; set; } = true;

        /// <summary>
        /// Performance collector interval in seconds
        /// Default: 30 seconds
        /// </summary>
        public int PerformanceCollectorIntervalSeconds { get; set; } = 30;

        /// <summary>
        /// Seconds to wait for the Windows Hello wizard after ESP exit (range 30..3600). Values up
        /// to 300 keep the built-in 300 s Hello window; larger values extend it.
        /// Default: 300 seconds
        /// </summary>
        public int HelloWaitTimeoutSeconds { get; set; } = HelloWaitTimeout.DefaultSeconds;

        // ===== AGENT AUTH CIRCUIT BREAKER =====

        /// <summary>
        /// Maximum consecutive authentication failures (401/403) before the agent shuts down.
        /// null = use default (5). 0 = disabled (retry forever).
        /// </summary>
        public int? MaxAuthFailures { get; set; }

        /// <summary>
        /// Maximum time in minutes the agent keeps retrying after the first auth failure.
        /// null = use default (0 = disabled, only MaxAuthFailures applies).
        /// </summary>
        public int? AuthFailureTimeoutMinutes { get; set; }

        /// <summary>
        /// Maximum agent lifetime in minutes. Safety net to prevent zombie agents.
        /// null = use default (360 = 6 hours). 0 = disabled (no lifetime limit).
        /// </summary>
        public int? AgentMaxLifetimeMinutes { get; set; }

        /// <summary>
        /// Absolute per-session age cap in hours enforced by the agent's emergency break
        /// (Program.Guards.CheckSessionAgeEmergencyBreak → AgentConfiguration.AbsoluteMaxSessionHours).
        /// null = agent default (48). Mirrored here so the backend can derive the session-grace floor from
        /// the same value: the timeout grace is never shorter than this cap + buffer. NOTE: the agent still
        /// reads its own AbsoluteMaxSessionHours today; wiring this override down to the agent config
        /// response is a follow-up so the two stay in lockstep.
        /// </summary>
        public int? AbsoluteMaxSessionHours { get; set; }

        // ===== AGENT BEHAVIOR OVERRIDES =====

        /// <summary>
        /// Whether to self-destruct after enrollment completion (remove Scheduled Task and all files).
        /// null = use agent default (true).
        /// </summary>
        public bool? SelfDestructOnComplete { get; set; } = true;

        /// <summary>
        /// Preserve logs during self-destruct.
        /// null = use agent default (false).
        /// </summary>
        public bool? KeepLogFile { get; set; } = false;

        /// <summary>
        /// Whether to reboot the device after enrollment completes.
        /// null = use agent default (false).
        /// </summary>
        public bool? RebootOnComplete { get; set; }

        /// <summary>
        /// Delay in seconds before the reboot is initiated (shutdown.exe /r /t X).
        /// null = use agent default (10 seconds).
        /// </summary>
        public int? RebootDelaySeconds { get; set; }

        /// <summary>
        /// Whether to enable geo-location detection (queries external IP service).
        /// null = use agent default (true).
        /// </summary>
        public bool? EnableGeoLocation { get; set; }

        /// <summary>
        /// NTP server address for time check during enrollment. The initializer is the same
        /// value the table read maps a blank cell to and the agent falls back to, so a fresh
        /// configuration, a stored one and the manifest default agree (D-216).
        /// </summary>
        public string NtpServer { get; set; } = "time.windows.com";

        /// <summary>
        /// Whether to automatically set the device timezone based on IP geolocation.
        /// Requires EnableGeoLocation to be true. Uses tzutil /s to apply.
        /// null = use agent default (false).
        /// </summary>
        public bool? EnableTimezoneAutoSet { get; set; }

        /// <summary>
        /// Whether to set the Delivery Optimization group ID (DOGroupId policy value) from a
        /// network fingerprint: a deterministic GUID derived from the default gateway's IP and
        /// MAC address, so devices on the same local network peer with each other (byte layout
        /// is RealmJoin-compatible). Only takes effect with DO Download Mode = Group (2);
        /// existing DOGroupId/DOGroupIdSource policies (Intune/GPO) are never overwritten.
        /// null = use agent default (false).
        /// </summary>
        public bool? EnableDoGroupIdAutoSet { get; set; }

        /// <summary>
        /// Whether to write a match log for every IME log line matched by a pattern.
        /// When true, the agent writes to the default path Constants.ImeMatchLogPath.
        /// null = use agent default (false).
        /// </summary>
        public bool? EnableImeMatchLog { get; set; }

        /// <summary>
        /// Whether the agent writes a local gather-rule evaluation trace file so customers
        /// can diagnose rules that produce no timeline events (scope skips, on_change
        /// suppression, empty collector results, logparser details). When true, the agent
        /// writes to Constants.GatherRuleDebugLogPath. The trace never leaves the device.
        /// null = use agent default (false).
        /// </summary>
        public bool? EnableGatherRuleDebugLog { get; set; }

        /// <summary>
        /// Continue-Anyway observation mode: when true AND the ESP profile allows
        /// "Continue anyway", a Device-phase ESP terminal failure (AccountSetup never
        /// entered) does not fail the session immediately — the agent keeps monitoring for
        /// up to 60 minutes and completes with an esp-soft-failure marker once the
        /// DAD-validated real-user desktop (plus the Hello gate) proves the user continued;
        /// an expired window fails with the original esp_terminal_failure. Operator-set only
        /// (not exposed in the tenant admin UI). null = use agent default (false).
        /// </summary>
        public bool? EnableEspContinueAnywayObservation { get; set; }

        /// <summary>
        /// Log verbosity level override for this tenant's agents.
        /// null = use agent default ("Info"). Values: "Info", "Debug", "Verbose", "Trace".
        /// </summary>
        public string LogLevel { get; set; } = default!;

        /// <summary>
        /// Maximum events per upload batch.
        /// null = use agent default (100).
        /// </summary>
        public int? MaxBatchSize { get; set; }

        /// <summary>
        /// Whether to show a visual enrollment summary dialog to the end user
        /// after enrollment completes (success or failure).
        /// null = use agent default (false).
        /// </summary>
        public bool? ShowEnrollmentSummary { get; set; }

        /// <summary>
        /// Auto-close timeout in seconds for the enrollment summary dialog.
        /// null = use agent default (60). 0 = no auto-close.
        /// </summary>
        public int? EnrollmentSummaryTimeoutSeconds { get; set; }

        /// <summary>
        /// Optional URL to a branding image displayed as a banner at the top of the enrollment summary dialog.
        /// Expected size: 540 x 80 px. Larger images will be center-cropped.
        /// </summary>
        public string EnrollmentSummaryBrandingImageUrl { get; set; } = default!;

        /// <summary>
        /// Maximum time in seconds the agent retries launching the enrollment summary dialog
        /// when the user's desktop is locked by a credential UI (e.g. Windows Hello).
        /// null = use agent default (120). 0 = no retry (single attempt).
        /// </summary>
        public int? EnrollmentSummaryLaunchRetrySeconds { get; set; }

        /// <summary>
        /// Whether to show PowerShell script stdout in the web UI.
        /// When false, only stderr (error output) is visible for troubleshooting.
        /// stdout may contain sensitive data (credentials, tokens).
        /// Default true (show stdout). Data is always collected regardless of this setting.
        /// </summary>
        public bool? ShowScriptOutput { get; set; } = true;

        // ===== AGENT ANALYZER SETTINGS =====

        /// <summary>
        /// Whether the LocalAdminAnalyzer is enabled for this tenant's devices.
        /// null = use agent default (true).
        /// </summary>
        public bool? EnableLocalAdminAnalyzer { get; set; } = null;

        /// <summary>
        /// Whether the SoftwareInventoryAnalyzer is enabled for this tenant's devices.
        /// null = off (the agent config and the feature flags both read null as false).
        /// </summary>
        public bool? EnableSoftwareInventoryAnalyzer { get; set; } = null;

        /// <summary>
        /// Whether the IntegrityBypassAnalyzer is enabled for this tenant's devices.
        /// null = use agent default (true).
        /// </summary>
        public bool? EnableIntegrityBypassAnalyzer { get; set; } = null;

        /// <summary>
        /// Whether the RealmJoin watcher is enabled for this tenant's devices.
        /// RealmJoin enrollment-package tracking is off by default; enable only for
        /// tenants that deploy via RealmJoin. null = use agent default (false).
        /// </summary>
        public bool? EnableRealmJoinWatcher { get; set; } = null;

        /// <summary>
        /// Whether the ConfigMgr watcher is enabled for this tenant's devices: the agent reports
        /// whether the Configuration Manager client is installed (service state, version, site
        /// code). Off by default; enable for tenants that co-manage with ConfigMgr.
        /// null = use agent default (false).
        /// </summary>
        public bool? EnableConfigMgrWatcher { get; set; } = null;

        /// <summary>
        /// Whether to keep the device awake during the User-ESP (AccountSetup) phase for this
        /// tenant's devices. Prevents idle standby/sleep from stalling app installs / account
        /// provisioning; reboots are unaffected. Off by default. null = use agent default (false).
        /// </summary>
        public bool? KeepAwakeDuringUserEsp { get; set; } = null;

        /// <summary>
        /// Whether to detect a SYSTEM console opened during enrollment (Shift+F10 OOBE bypass) for
        /// this tenant's devices. Gates the live ConsoleBypass watcher + the startup prefetch scanner.
        /// On by default (opt-out); tenants that knowingly use Shift+F10 for support can disable it.
        /// null = use agent default (true).
        /// </summary>
        public bool? EnableConsoleBypassDetection { get; set; } = null;

        /// <summary>
        /// JSON-serialized list of additional local accounts that are expected on a newly enrolled
        /// device (merged with the built-in entries on the agent). An entry is an account name or a
        /// glob (<c>*</c>, <c>?</c>), allowed in any role; <c>name|user</c> allows the account only
        /// while it is not a member of the local Administrators group. Grammar and built-ins:
        /// <see cref="LocalAdminAllowList"/>.
        /// Example: ["SupportAdmin", "adm-*", "kiosk|user"]
        /// </summary>
        public string LocalAdminAllowedAccountsJson { get; set; } = default!;

        /// <summary>
        /// Returns the deserialized list of additional allowed local account entries.
        /// </summary>
        public List<string> GetLocalAdminAllowedAccounts()
        {
            if (string.IsNullOrEmpty(LocalAdminAllowedAccountsJson))
                return new List<string>();
            try
            {
                return JsonSerializer.Deserialize<List<string>>(LocalAdminAllowedAccountsJson,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? new List<string>();
            }
            catch
            {
                return new List<string>();
            }
        }

        // ===== BOOTSTRAP TOKEN =====

        /// <summary>
        /// Per-tenant ADDITIVE enable for OOBE Bootstrap Sessions (Global Admin only). The Pro
        /// plan includes the feature regardless of this flag; for Community tenants this is the
        /// on-request escape hatch. Effective value = plan-included OR this flag — resolved via
        /// TenantEntitlementService.IsBootstrapEnabled (backend); when effectively false, the
        /// feature is hidden in the UI and all bootstrap API endpoints reject requests.
        /// </summary>
        public bool BootstrapTokenEnabled { get; set; } = false;

        // ===== UNRESTRICTED MODE =====

        /// <summary>
        /// Whether the Unrestricted Mode feature is available for this tenant (the Pro-plan
        /// on-request gate). When false (default), the Unrestricted Mode section is hidden in the
        /// tenant settings UI and UnrestrictedMode cannot be activated by tenant admins.
        /// Only configurable by Global Admins.
        /// </summary>
        public bool UnrestrictedModeEnabled { get; set; } = false;

        /// <summary>
        /// When effective, agent guardrails are relaxed: all registry paths, WMI queries, and commands
        /// are allowed via GatherRules. File paths and diagnostics paths are allowed except C:\Users.
        /// Default: false. Can only be toggled by tenant admins when UnrestrictedModeEnabled is true.
        /// EFFECTIVE only while the tenant's edition is Pro (read-time re-gate, fail-closed on
        /// trial expiry/downgrade) — see TenantEntitlementService.IsUnrestrictedModeActive.
        /// </summary>
        public bool UnrestrictedMode { get; set; } = false;

        // ===== ENTRA APP ROLES (RBAC) =====

        /// <summary>
        /// When enabled, tenant member roles (Admin / Operator / Viewer) may also be granted via Entra ID
        /// app-role assignments on the application's Enterprise App (the "roles" claim in the user's
        /// token), in addition to the TenantAdmins table. Resolution is table-first: an explicit
        /// TenantAdmins entry always overrides a claim-derived role (e.g. to grant an Operator
        /// CanManageBootstrapTokens). The platform-wide GlobalAdmin role is never derived from
        /// claims. Off by default — per-tenant opt-in.
        /// Backend-only setting: not delivered to the agent (no ConfigVersion impact).
        /// </summary>
        public bool EntraAppRolesEnabled { get; set; } = false;

        // ===== DIAGNOSTICS LOG PATHS =====

        /// <summary>
        /// JSON-serialized list of tenant-specific additional log paths/wildcards
        /// to include in the diagnostics ZIP package (additive to global paths).
        /// Each entry: { "path": "...", "description": "...", "isBuiltIn": false }
        /// </summary>
        public string DiagnosticsLogPathsJson { get; set; } = default!;

        /// <summary>
        /// Returns the deserialized list of tenant-specific diagnostics log paths.
        /// </summary>
        public List<DiagnosticsLogPath> GetDiagnosticsLogPaths()
        {
            if (string.IsNullOrEmpty(DiagnosticsLogPathsJson))
                return new List<DiagnosticsLogPath>();
            try
            {
                return JsonSerializer.Deserialize<List<DiagnosticsLogPath>>(DiagnosticsLogPathsJson,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? new List<DiagnosticsLogPath>();
            }
            catch
            {
                return new List<DiagnosticsLogPath>();
            }
        }

        // ===== DIAGNOSTICS SETTINGS =====

        /// <summary>
        /// Azure Blob Storage Container SAS URL for diagnostics package upload.
        /// Used only when <see cref="DiagnosticsUploadDestination"/> is <c>"CustomerSas"</c>.
        /// Each tenant provides their own container — data stays in the customer's storage.
        /// If null or empty (and destination is CustomerSas), diagnostics upload is disabled.
        /// </summary>
        public string DiagnosticsBlobSasUrl { get; set; } = default!;

        /// <summary>
        /// When to upload diagnostics packages: "Off", "Always", "OnFailure".
        /// Applies to both destinations. Default: "Off"
        /// </summary>
        public string DiagnosticsUploadMode { get; set; } = "Off";

        /// <summary>
        /// Where diagnostics packages should be uploaded:
        /// <list type="bullet">
        ///   <item><c>"CustomerSas"</c> (default) — customer's own storage account via the SAS URL
        ///         in <see cref="DiagnosticsBlobSasUrl"/>. Preserves existing behaviour; no data
        ///         leaves the customer's Azure tenant boundary.</item>
        ///   <item><c>"Hosted"</c> — opt-in only. Blobs land in the backend's storage account
        ///         under <c>{tenantId}/AgentDiagnostics-...zip</c> in the
        ///         <see cref="Constants.BlobContainers.HostedDiagnostics"/> container. Requires
        ///         an explicit admin click in the tenant settings UI with a clearly-marked
        ///         "data leaves your tenant" disclosure — never set silently.</item>
        /// </list>
        /// Default <c>"CustomerSas"</c> so existing tenants without the field set behave
        /// identically to today and customer data is never silently routed to hosted storage.
        /// </summary>
        public string DiagnosticsUploadDestination { get; set; } = "CustomerSas";

        // ===== TRACE EVENTS =====

        /// <summary>
        /// Whether the agent should send Trace-severity events to the backend.
        /// Trace events capture key agent decisions for backend-side troubleshooting.
        /// Default: true (on in preview). Can be disabled per tenant to reduce traffic.
        /// </summary>
        public bool SendTraceEvents { get; set; } = true;

        // ===== WEBHOOK NOTIFICATIONS =====

        /// <summary>
        /// Provider of the legacy single webhook (int form of <see cref="Notifications.WebhookProviderType"/>,
        /// 0 = none). Only read when <see cref="NotificationChannelsJson"/> is empty — see
        /// <see cref="GetNotificationChannels"/>.
        /// </summary>
        public int WebhookProviderType { get; set; } = 0;

        /// <summary>
        /// URL of the legacy single webhook. Only read when <see cref="NotificationChannelsJson"/> is empty.
        /// </summary>
        public string WebhookUrl { get; set; } = default!;

        /// <summary>
        /// Send a webhook notification when enrollment succeeds. Default: true.
        /// </summary>
        public bool WebhookNotifyOnSuccess { get; set; } = true;

        /// <summary>
        /// Send a webhook notification when enrollment fails. Default: true.
        /// </summary>
        public bool WebhookNotifyOnFailure { get; set; } = true;

        /// <summary>
        /// Send a webhook notification when a device is rejected by the hardware whitelist.
        /// Default: false (opt-in).
        /// </summary>
        public bool WebhookNotifyOnHardwareRejection { get; set; } = false;

        /// <summary>
        /// Send a webhook notification when an enrollment starts (session registration on the backend).
        /// Opt-in: default false to avoid surprising existing tenants with a notification storm.
        /// </summary>
        public bool WebhookNotifyOnStart { get; set; } = false;

        /// <summary>
        /// Custom HTTP request headers (JSON object: { "Header-Name": "value", ... }) sent with every
        /// generic-webhook POST. Used for API-key authentication against ticketing systems / SMTP gateways.
        /// Only applied when the provider is <see cref="Notifications.WebhookProviderType.GenericJson"/>.
        /// Restricted headers (Host, Content-Length, Content-Type, etc.) are ignored — see
        /// <see cref="Notifications.NotificationChannel.GetCustomHeaders"/>.
        /// </summary>
        public string WebhookCustomHeadersJson { get; set; } = default!;

        /// <summary>
        /// Named notification channels as a JSON array (camelCase, see
        /// <see cref="Notifications.NotificationChannel"/>). Supersedes the single
        /// WebhookUrl/WebhookProviderType pair: each channel carries its own provider, URL,
        /// custom headers and per-event opt-in toggles, and analyze rules can target specific
        /// channels by id. Null/empty = tenant not migrated yet — <see cref="GetNotificationChannels"/>
        /// then synthesizes one channel from the legacy fields so existing tenants keep their
        /// exact behavior without a data migration.
        /// </summary>
        public string NotificationChannelsJson { get; set; } = default!;

        // ===== SLA TARGETS =====

        /// <summary>
        /// Target enrollment success rate as a percentage (e.g. 95.0 = 95%).
        /// null = SLA tracking disabled for this tenant.
        /// </summary>
        public decimal? SlaTargetSuccessRate { get; set; }

        /// <summary>
        /// Target maximum enrollment duration in minutes (P95 threshold).
        /// Sessions exceeding this are considered SLA violators.
        /// </summary>
        public int? SlaTargetMaxDurationMinutes { get; set; }

        /// <summary>
        /// Target app install success rate as a percentage (e.g. 98.0 = 98%).
        /// Only evaluated when enough installs exist (20+).
        /// </summary>
        public decimal? SlaTargetAppInstallSuccessRate { get; set; }

        // ===== SLA NOTIFICATION SUBSCRIPTIONS (granular) =====

        /// <summary>
        /// Send notification when enrollment success rate drops below threshold.
        /// </summary>
        public bool SlaNotifyOnSuccessRateBreach { get; set; } = false;

        /// <summary>
        /// Warning threshold for success rate notifications.
        /// Defaults to SlaTargetSuccessRate when null.
        /// Allows a separate warning level (e.g. target 99%, notify at 95%).
        /// </summary>
        public decimal? SlaSuccessRateNotifyThreshold { get; set; }

        /// <summary>
        /// Send notification when P95 enrollment duration exceeds SlaTargetMaxDurationMinutes.
        /// </summary>
        public bool SlaNotifyOnDurationBreach { get; set; } = false;

        /// <summary>
        /// Send notification when app install success rate drops below SlaTargetAppInstallSuccessRate.
        /// </summary>
        public bool SlaNotifyOnAppInstallBreach { get; set; } = false;

        /// <summary>
        /// Send notification when consecutive enrollment failures reach the threshold.
        /// </summary>
        public bool SlaNotifyOnConsecutiveFailures { get; set; } = false;

        /// <summary>
        /// Number of consecutive enrollment failures that triggers a notification.
        /// Default: 5.
        /// </summary>
        public int SlaConsecutiveFailureThreshold { get; set; } = 5;

        // ===== HELPER METHODS =====

        /// <summary>
        /// Returns a shallow copy with all secret-bearing string fields replaced by
        /// <see cref="Constants.RedactedSecretPlaceholder"/> (empty values are left empty). Used when
        /// serving a tenant config to a read-only GlobalReader so SAS URLs / webhook URLs / custom
        /// webhook headers (which could enable external mutations) never leave the backend. The original
        /// (cached) instance is never mutated.
        ///
        /// SECURITY: this is a deny-list — every new secret string field MUST be added here.
        /// <c>TenantConfigurationRedactionTests</c> guards against drift.
        /// </summary>
        public TenantConfiguration RedactedCopyForReader()
        {
            var copy = (TenantConfiguration)MemberwiseClone();
            copy.DiagnosticsBlobSasUrl = Redact(copy.DiagnosticsBlobSasUrl);
            copy.WebhookUrl = Redact(copy.WebhookUrl);
            copy.WebhookCustomHeadersJson = Redact(copy.WebhookCustomHeadersJson);
            copy.NotificationChannelsJson = RedactChannels(copy.NotificationChannelsJson);
            return copy;

            static string Redact(string? value)
                => string.IsNullOrEmpty(value) ? (value ?? string.Empty) : Constants.RedactedSecretPlaceholder;

            // Channels: redact the secret fields per channel but keep the list structure visible.
            // Shared with the platform ops channel list — see NotificationChannel.RedactList.
            static string RedactChannels(string? json)
                => Notifications.NotificationChannel.RedactList(json);
        }

        /// <summary>
        /// Defense-in-depth for the redacted read-only view: for each secret string field, if THIS object
        /// carries the <see cref="Constants.RedactedSecretPlaceholder"/> sentinel (i.e. a redacted config
        /// was round-tripped back on a save), restore the real value from <paramref name="existing"/>.
        /// Mutates this instance. Must mirror the field set in <see cref="RedactedCopyForReader"/>.
        /// </summary>
        public void RestoreRedactedSecretsFrom(TenantConfiguration existing)
        {
            if (existing == null) return;
            if (DiagnosticsBlobSasUrl == Constants.RedactedSecretPlaceholder) DiagnosticsBlobSasUrl = existing.DiagnosticsBlobSasUrl;
            if (WebhookUrl == Constants.RedactedSecretPlaceholder) WebhookUrl = existing.WebhookUrl;
            if (WebhookCustomHeadersJson == Constants.RedactedSecretPlaceholder) WebhookCustomHeadersJson = existing.WebhookCustomHeadersJson;
            RestoreRedactedChannelsFrom(existing);
        }

        /// <summary>
        /// Channel counterpart of <see cref="RestoreRedactedSecretsFrom"/>: per-channel secret
        /// fields carrying the redaction sentinel are restored from the existing channel with the
        /// same id (whole-string sentinel restores the whole list). Unmatched sentinels are left
        /// in place — an unresolvable placeholder URL simply fails SSRF validation at dispatch.
        /// </summary>
        private void RestoreRedactedChannelsFrom(TenantConfiguration existing)
            => NotificationChannelsJson = Notifications.NotificationChannel.RestoreRedactedList(
                NotificationChannelsJson, existing.NotificationChannelsJson);

        /// <summary>
        /// Stable id of the channel synthesized from the legacy single-webhook fields. The web UI
        /// materializes the synthesized channel under the same id on first save, so rule → channel
        /// references made before the tenant migrates stay valid afterwards.
        /// </summary>
        public const string LegacyChannelId = "legacy";

        /// <summary>
        /// Returns the tenant's notification channels. Prefers <see cref="NotificationChannelsJson"/>;
        /// when unset, synthesizes a single channel from the legacy single-webhook fields
        /// (<see cref="WebhookUrl"/> + <see cref="WebhookProviderType"/>) so existing tenants keep
        /// their exact pre-channels behavior without a data migration. Tenants with no webhook
        /// configured at all get an empty list.
        /// </summary>
        public IReadOnlyList<Notifications.NotificationChannel> GetNotificationChannels()
        {
            var channels = Notifications.NotificationChannel.ParseList(NotificationChannelsJson);
            if (channels.Count > 0)
                return channels;

            if (string.IsNullOrEmpty(WebhookUrl) || WebhookProviderType == 0)
                return channels;

            channels.Add(new Notifications.NotificationChannel
            {
                Id = LegacyChannelId,
                Name = "Default",
                ProviderType = WebhookProviderType,
                Url = WebhookUrl,
                CustomHeadersJson = WebhookCustomHeadersJson,
                Enabled = true,
                NotifyOnStart = WebhookNotifyOnStart,
                NotifyOnSuccess = WebhookNotifyOnSuccess,
                NotifyOnFailure = WebhookNotifyOnFailure,
                NotifyOnHardwareRejection = WebhookNotifyOnHardwareRejection,
                // Legacy behavior: SLA notifications always went to the single webhook (gated
                // upstream by the tenant-level SlaNotifyOn* evaluation flags).
                NotifyOnSlaEvents = true,
            });

            return channels;
        }

        /// <summary>
        /// True when at least one device-validation method is enabled. The single definition of
        /// the agent gate's precondition: without one (and without AllowInsecureAgentRequests)
        /// the agent ingestion endpoints reject every request.
        /// </summary>
        public bool HasAnyDeviceValidation()
            => ValidateAutopilotDevice
               || ValidateCorporateIdentifier
               || ValidateDeviceAssociation
               || ValidateCloudPcDevice
               || ValidateIntuneDeviceBinding;

        /// <summary>
        /// True when Microsoft Entra's refusal of the tenant's app token is confirmed
        /// (<see cref="GraphAccessRejectionConfirmedAt"/>) while a device validation is switched on:
        /// no validator can get a token. The agent gate refuses on it without asking Entra, and the
        /// portal shows its notice on it. A suspicion alone (only <see cref="GraphAccessRejectedSince"/>)
        /// is not enough.
        /// </summary>
        public bool IsGraphAccessConfirmedLost()
            => GraphAccessRejectionConfirmedAt != null && HasAnyDeviceValidation();

        /// <summary>
        /// Checks if the tenant is currently disabled
        /// Takes into account DisabledUntil if set
        /// </summary>
        public bool IsCurrentlyDisabled()
        {
            if (!Disabled)
                return false;

            // If DisabledUntil is set and in the past, tenant is no longer disabled
            if (DisabledUntil.HasValue && DisabledUntil.Value <= DateTime.UtcNow)
                return false;

            return true;
        }

        /// <summary>
        /// Gets manufacturer whitelist as array (empty/whitespace = allow all)
        /// </summary>
        public string[] GetManufacturerWhitelist() => ParseWhitelist(ManufacturerWhitelist);

        /// <summary>
        /// Gets model whitelist as array (empty/whitespace = allow all)
        /// </summary>
        public string[] GetModelWhitelist() => ParseWhitelist(ModelWhitelist);

        /// <summary>
        /// Splits a stored hardware whitelist CSV into individual match patterns: trimmed, empty
        /// entries dropped. The CSV is the ONLY storage format, so a ',' can never be part of a
        /// pattern — writers (web editor, <c>TenantConfigValidation</c>) must guarantee each
        /// intended entry lands as exactly one CSV item.
        /// </summary>
        public static string[] ParseWhitelist(string? csv)
        {
            if (string.IsNullOrWhiteSpace(csv))
                return new[] { "*" };

            var entries = csv!.Split(',')
                .Select(e => e.Trim())
                .Where(e => e.Length > 0)
                .ToArray();

            return entries.Length == 0 ? new[] { "*" } : entries;
        }

        /// <summary>
        /// Creates default configuration for a tenant
        /// </summary>
        public static TenantConfiguration CreateDefault(string tenantId)
        {
            return new TenantConfiguration
            {
                TenantId = tenantId,
                DomainName = "",
                LastUpdated = DateTime.UtcNow,
                UpdatedBy = "System",
                Disabled = false,
                DisabledReason = null,
                DisabledUntil = null,
                McpDisabled = false,
                McpDisabledReason = null,
                McpClientRegistrationLimit = null,
                DetectionImprovementOptOut = false,
                DetectionImprovementOptOutReason = null,
                PeerBenchmarkExcluded = false,
                PeerBenchmarkViewOnly = false,
                PeerBenchmarkExcludedReason = null,
                CustomRateLimitRequestsPerMinute = null,
                CustomUserRateLimitRequestsPerMinute = null,
                ManufacturerWhitelist = "Dell*,HP*,Lenovo*,Microsoft Corporation",
                ModelWhitelist = "*",
                ValidateAutopilotDevice = false,
                AllowInsecureAgentRequests = false,
                DataRetentionDays = 90,
                SessionTimeoutHours = 5,
                SessionGraceHours = 0, // auto-derive: AbsoluteMaxSessionHours + buffer (= 48h + 3h = 51h)
                MaxNdjsonPayloadSizeMB = 5,
                EnablePerformanceCollector = true,
                PerformanceCollectorIntervalSeconds = 30,
                SelfDestructOnComplete = true,
                KeepLogFile = false,
                ShowScriptOutput = true,
                OnboardedAt = DateTime.UtcNow,
                NtpServer = "time.windows.com"
            };
        }
    }
}
