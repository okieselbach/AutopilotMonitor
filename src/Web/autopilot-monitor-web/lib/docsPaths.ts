/**
 * Documentation page for each portal section that links to the customer docs, as a path below DOCS_URL.
 *
 * GitBook publishes the first path segment as the slugified SUMMARY.md group heading, not the
 * folder name: `troubleshooting/` → `/troubleshooting-and-support/`, `trust/` → `/trust-and-security/`.
 * Anchors are GitBook heading slugs (single hyphens). `docsPaths.test.ts` guards the shape.
 */
export const DOCS_PATHS = {
  // Settings → Tenant
  enrollmentDeviceValidation: "/reference/settings#enrollment-device-validation",
  hardwareWhitelist: "/reference/settings#hardware-whitelist",
  notifications: "/integrations/notifications",
  pushNotifications: "/integrations/push-notifications",
  accessManagement: "/concepts/roles-and-permissions",
  delegatedAccess: "/concepts/roles-and-permissions#msp-fleet-access",
  slaTargets: "/portal-guide/sla-compliance#configuring-targets",
  plan: "/plans",
  contact: "/reference/settings#contact",
  bootstrapSessions: "/reference/bootstrap-script-and-tokens",
  mcpUsers: "/integrations/ai-integration-mcp",
  registeredAiClients: "/integrations/ai-integration-mcp#registered-ai-clients",
  // Settings → Agent
  agentParameters: "/reference/settings#agent-parameters",
  agentCollectors: "/reference/settings#agent-collectors",
  agentAnalyzers: "/reference/settings#agent-analyzers",
  diagnosticsPackage: "/troubleshooting-and-support/diagnostics-and-log-collection",
  unrestrictedMode: "/reference/settings#unrestricted-mode-pro-plan-on-request",
  // Settings → Maintenance
  dataManagement: "/reference/settings#data-management",
  dangerZone: "/reference/settings#danger-zone",
  // Settings → Reporting
  mcpUsage: "/integrations/ai-integration-mcp#rate-limits-and-usage-plans",
  // Rules
  analyzeRules: "/rules/analyze-rules",
  gatherRules: "/rules/gather-rules",
  contributeRule: "/rules/contribute-a-rule",
  aiRuleAuthoring: "/rules/ai-assisted-rule-authoring",
  imeLogPatterns: "/rules/ime-log-patterns",
  // Portal pages (page-header "Docs" link)
  sessionDetails: "/portal-guide/session-details-and-diagnosis",
  guidedDiagnosis: "/portal-guide/session-details-and-diagnosis#guided-diagnosis",
  annotations: "/portal-guide/session-details-and-diagnosis#annotations",
  fleetHealth: "/portal-guide/fleet-health",
  fleetHealthHowYouCompare: "/portal-guide/fleet-health#how-you-compare",
  geographicPerformance: "/portal-guide/geographic-performance",
  geographicPerformanceNumbers: "/portal-guide/geographic-performance#how-the-numbers-are-calculated",
  statistics: "/concepts/averages-medians-and-percentiles",
  // Session page block card (event limit / platform operator)
  protectiveLimits: "/concepts/protective-limits",
  slaCompliance: "/portal-guide/sla-compliance",
  softwareInventory: "/portal-guide/software-inventory-and-vulnerabilities",
  usageMetrics: "/portal-guide/usage-metrics",
  auditLog: "/portal-guide/audit-log-and-system-health#audit-log",
  systemHealth: "/portal-guide/audit-log-and-system-health#system-health",
  // Navbar help menu / What's new panel
  platformChangelog: "/changelog/platform-changelog",
  agentChangelog: "/changelog/agent-changelog",
  serviceAnnouncements: "/troubleshooting-and-support/service-announcements",
  // Help page, About page
  faq: "/troubleshooting-and-support/faq",
  // Dual app-registration window (sign-in banners, failed-sign-in screen)
  appRegistrationMigration: "/troubleshooting-and-support/app-registration-migration",
  appRegistrationMigrationAfter: "/troubleshooting-and-support/app-registration-migration#after-the-migration",
  appRegistrationMigrationAddOns: "/troubleshooting-and-support/app-registration-migration#optional-graph-add-on-permissions",
  optionalGraphPermissions: "/reference/optional-graph-permissions",
  // Rejected Graph access (dashboard banner, settings card)
  enrollmentMonitoringInterrupted: "/troubleshooting-and-support/enrollment-monitoring-interrupted",
  // Switched-on validation without its add-on permission (dashboard banner, settings card)
  deviceValidationPermissionMissing: "/troubleshooting-and-support/device-validation-permission-missing",
  // TLS inspection reported by devices (dashboard notice, Autopilot Validation list, setup checklist)
  tlsInspection: "/troubleshooting-and-support/tls-inspection-blocks-devices",
  networkEndpointsTlsInspection: "/reference/network-endpoints#tls-inspection",
  // Live connection blocked by the browser's network (notice above every portal page, System Health card)
  liveUpdates: "/troubleshooting-and-support/live-updates-dont-arrive",
  // API address blocked by the browser's network (notice above every portal page)
  apiUnreachable: "/reference/network-endpoints#the-portal-cant-reach-the-api",
  // Progress Portal access hint (members without a role)
  progressPortalOnly: "/troubleshooting-and-support/progress-portal-only",
  // Setup guide (dashboard checklist, guide dialog, empty-dashboard note)
  deployTheAgent: "/getting-started/deploy-the-agent",
  autopilotDevicePreparation: "/getting-started/autopilot-device-preparation",
} as const;

/** Top-level URL segments GitBook publishes for docs.autopilotmonitor.com (SUMMARY.md groups + root pages). */
export const DOCS_TOP_LEVEL_SEGMENTS = [
  "getting-started",
  "concepts",
  "portal-guide",
  "rules",
  "integrations",
  "reference",
  "trust-and-security",
  "troubleshooting-and-support",
  "changelog",
  "plans",
] as const;
