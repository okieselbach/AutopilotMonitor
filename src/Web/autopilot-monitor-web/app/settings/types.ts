export type { DiagnosticsLogPath } from "@/types/diagnostics";

/**
 * A named outbound notification channel (Teams / Slack / generic JSON webhook).
 * Stored as a JSON array string in TenantConfiguration.notificationChannelsJson
 * (camelCase contract shared with the backend NotificationChannel model).
 */
export interface NotificationChannel {
  /** Stable id (UUID, generated on creation). Rules reference channels by this id. */
  id: string;
  name: string;
  /** 2=Teams Workflow, 10=Slack, 20=Generic JSON, 30=Discord, 50=Push (paired devices), 60=E-mail */
  providerType: number;
  /** Webhook URL, or the recipients for E-mail; absent/empty for Push (the backend refuses a destination on it). */
  url?: string;
  /** JSON object string { "Header-Name": "value" }; generic provider only. */
  customHeadersJson?: string;
  /** HMAC key for X-AutopilotMonitor-Signature request signing; generic provider only. */
  signingSecret?: string;
  enabled: boolean;
  notifyOnStart?: boolean;
  notifyOnSuccess?: boolean;
  notifyOnFailure?: boolean;
  notifyOnHardwareRejection?: boolean;
  /** Receive SLA breach/resolved/consecutive-failure alerts (evaluation gated by tenant-level SLA flags). */
  notifyOnSlaEvents?: boolean;
  /** Receive "What's new" product updates (one digest per batch of new changelog entries). */
  notifyOnWhatsNew?: boolean;
  /** Receive service announcements (one message per new entry on the docs' Service Announcements page). */
  notifyOnServiceAnnouncements?: boolean;
}

/** Backend cap (NotificationChannel.MaxChannelsPerTenant) — excess entries are ignored at parse time. */
export const MAX_NOTIFICATION_CHANNELS = 10;

/** Id of the channel synthesized from the legacy single-webhook fields (kept stable across migration). */
export const LEGACY_CHANNEL_ID = "legacy";

export interface TenantConfiguration {
  tenantId: string;
  lastUpdated: string;
  updatedBy: string;
  manufacturerWhitelist: string;
  modelWhitelist: string;
  validateAutopilotDevice: boolean;
  validateCorporateIdentifier?: boolean;
  /**
   * Device preparation "Device association" validation: matches the serial against Graph
   * `tenantAssociatedDevices`. An accepting agent gate like the other validations.
   */
  validateDeviceAssociation?: boolean;
  /**
   * Windows 365 Cloud PC validation (fallback after Autopilot/Corporate Identifier).
   * Cloud PCs are never Autopilot-registered; the backend instead matches the Intune device
   * id from the agent's MDM client certificate against the tenant's Cloud PC inventory
   * (Graph virtualEndpoint/cloudPCs). Requires the optional CloudPC.Read.All add-on
   * permission ("W365CloudPcValidation" in Optional Graph capabilities).
   */
  validateCloudPcDevice?: boolean;
  /**
   * Intune Enrollment Validation: the last accepting gate — admits any device of the tenant's
   * Intune inventory, matched by the Intune device id in the agent's MDM certificate, with no
   * pre-registration. Requires the optional DeviceManagementManagedDevices.Read.All add-on
   * ("IntuneDeviceBinding" in Optional Graph capabilities).
   */
  validateIntuneDeviceBinding?: boolean;
  allowInsecureAgentRequests?: boolean;
  /**
   * Dual app-reg window: client id of the Entra app registration this tenant is homed on.
   * Null/absent = the previous (pre-migration) app registration. GA-only writable; drives the
   * passive re-consent hint in the Autopilot validation section.
   */
  homedAppClientId?: string | null;
  /** First Entra refusal of the tenant's app token in the current episode. System-owned, shown on the repair card. */
  graphAccessRejectedSince?: string | null;
  /** The Entra error of that refusal, for example AADSTS7000229. System-owned, shown on the repair card. */
  graphAccessRejectedCode?: string | null;
  /** First device kept out by the missing IntuneDeviceBinding grant in the current episode. System-owned. */
  intuneDeviceBindingPermissionMissingSince?: string | null;
  /** Set once that missing grant is confirmed; the notice at the switch then names the date. System-owned. */
  intuneDeviceBindingPermissionMissingConfirmedAt?: string | null;
  /** First device rejected by the missing W365CloudPcValidation grant in the current episode. System-owned. */
  cloudPcPermissionMissingSince?: string | null;
  /** Set once that missing grant is confirmed; the notice at the switch then names the date. System-owned. */
  cloudPcPermissionMissingConfirmedAt?: string | null;
  dataRetentionDays: number;
  sessionTimeoutHours: number;
  // Agent collector settings
  enablePerformanceCollector: boolean;
  performanceCollectorIntervalSeconds: number;
  helloWaitTimeoutSeconds?: number;
  // Agent behavior
  selfDestructOnComplete?: boolean;
  keepLogFile?: boolean;
  rebootOnComplete?: boolean;
  rebootDelaySeconds?: number;
  contactEmail?: string;
  companyName?: string;
  enableGeoLocation?: boolean;
  enableTimezoneAutoSet?: boolean;
  enableDoGroupIdAutoSet?: boolean;
  enableImeMatchLog?: boolean;
  enableGatherRuleDebugLog?: boolean;
  logLevel?: string;
  // Legacy single webhook (read only while notificationChannelsJson is empty)
  webhookProviderType?: number;
  webhookUrl?: string;
  webhookNotifyOnSuccess?: boolean;
  webhookNotifyOnFailure?: boolean;
  webhookNotifyOnHardwareRejection?: boolean;
  webhookNotifyOnStart?: boolean;
  webhookCustomHeadersJson?: string;
  // Named notification channels (JSON array of NotificationChannel; supersedes the single
  // webhook fields above — backend synthesizes one channel from them while this is unset)
  notificationChannelsJson?: string;
  // SLA targets
  slaTargetSuccessRate?: number;
  slaTargetMaxDurationMinutes?: number;
  slaTargetAppInstallSuccessRate?: number;
  // SLA notification subscriptions (granular)
  slaNotifyOnSuccessRateBreach?: boolean;
  slaSuccessRateNotifyThreshold?: number;
  slaNotifyOnDurationBreach?: boolean;
  slaNotifyOnAppInstallBreach?: boolean;
  slaNotifyOnConsecutiveFailures?: boolean;
  slaConsecutiveFailureThreshold?: number;
  // Diagnostics package
  diagnosticsBlobSasUrl?: string;
  diagnosticsUploadMode?: string;
  // "CustomerSas" (default — agents upload to the tenant's own SAS-backed container)
  // or "Hosted" (opt-in — agents upload to the AutopilotMonitor backend's storage).
  diagnosticsUploadDestination?: string;
  diagnosticsLogPathsJson?: string;
  // Enrollment summary dialog
  showEnrollmentSummary?: boolean;
  enrollmentSummaryTimeoutSeconds?: number;
  enrollmentSummaryBrandingImageUrl?: string;
  enrollmentSummaryLaunchRetrySeconds?: number;
  // Script output visibility
  showScriptOutput?: boolean;
  // Agent analyzer settings
  enableLocalAdminAnalyzer?: boolean;
  localAdminAllowedAccountsJson?: string;
  enableSoftwareInventoryAnalyzer?: boolean;
  enableIntegrityBypassAnalyzer?: boolean;
  enableRealmJoinWatcher?: boolean;
  enableConfigMgrWatcher?: boolean;
  keepAwakeDuringUserEsp?: boolean;
  enableConsoleBypassDetection?: boolean;
  // Bootstrap token
  bootstrapTokenEnabled?: boolean;
  // Unrestricted mode
  unrestrictedModeEnabled?: boolean;
  unrestrictedMode?: boolean;
  /** Roles may also come from Entra app-role assignments. GA-only, read-only here (Access Management hint). */
  entraAppRolesEnabled?: boolean;
  // Plan / edition (read-only here — mutated only via the dedicated plan/trial endpoints)
  planTier?: string;
  trialExpiresUtc?: string | null;
  trialConsumed?: boolean;
  /** Delegated (MSP) tenant slot override; null = plan entitlement. GA-only, via PATCH plan. */
  maxDelegatedTenantsOverride?: number | null;
  /** MCP usage-plan override (a SectionUsagePlans plan name); null = edition default. GA-only, via PATCH plan. */
  mcpUsagePlanOverride?: string | null;
}

// Wire type is generated from the backend DTO ("role" is absent for legacy pre-role rows).
export type { TenantAdminRow as TenantAdmin } from "@/lib/generated/wire-types.generated";
