// GENERATED — do not edit by hand. Second copy for the MCP server.
// Source: src/Web/autopilot-monitor-web/lib/generated/shared-manifests.json.
// Regenerate: npm run generate:manifests in src/Web/autopilot-monitor-web.
//
// Vocabularies reflected from AutopilotMonitor.Shared. These are VALUES (not just types)
// so tool input schemas can derive their z.enum() from the backend truth instead of
// retyping it — a hand-typed list drifts silently and the tool then advertises a
// vocabulary the backend no longer has (or omits one it gained).


/** Enrollment session statuses (C# SessionStatus). */
export const SESSION_STATUSES = [
  "InProgress",
  "Pending",
  "Stalled",
  "Succeeded",
  "Failed",
  "Unknown",
  "AwaitingUser",
  "Incomplete",
] as const;
export type SessionStatusName = (typeof SESSION_STATUSES)[number];

/** Telemetry event severities (C# EventSeverity) — includes Debug and Trace. */
export const EVENT_SEVERITIES = [
  "Debug",
  "Info",
  "Warning",
  "Error",
  "Critical",
  "Trace",
] as const;
export type EventSeverityName = (typeof EVENT_SEVERITIES)[number];

/** Ops event categories = OpsEvents partition keys (C# OpsEventCategory). */
export const OPS_EVENT_CATEGORIES = [
  "Consent",
  "Maintenance",
  "Security",
  "Tenant",
  "Agent",
  "SLA",
  "Platform",
] as const;
export type OpsEventCategoryName = (typeof OPS_EVENT_CATEGORIES)[number];

/** Ops event severities, ascending (C# OpsEventSeverity) — the order IS the ladder. */
export const OPS_EVENT_SEVERITIES = [
  "Info",
  "Warning",
  "Error",
  "Critical",
] as const;
export type OpsEventSeverityName = (typeof OPS_EVENT_SEVERITIES)[number];

/** Every ops event type the backend can write (C# OpsEventTypes). */
export const OPS_EVENT_TYPES = [
  "ConsentFlowStarted",
  "ConsentFlowSuccess",
  "ConsentFlowFailed",
  "ConsentRedirectUriMismatch",
  "AppHomingFlipped",
  "AppHomingFlippedWithEntraRoles",
  "GraphAccessRejected",
  "GraphAccessRecovered",
  "GraphAppCredentialRejected",
  "AddOnPermissionMissing",
  "AddOnPermissionResolved",
  "MaintenanceCompleted",
  "MaintenanceFailed",
  "MaintenanceLongRunning",
  "MaintenanceStarted",
  "MaintenanceSkippedLocked",
  "SessionSweepCompleted",
  "SessionSweepFailed",
  "OpsEventCleanup",
  "OrphanEventsCleaned",
  "OrphanSweepCompleted",
  "OrphanSweepFailed",
  "OrphanSweepSkippedLocked",
  "OrphanReconcileCompleted",
  "SessionDeletionMaintenanceStarted",
  "SessionDeletionMaintenanceBudgetExceeded",
  "SessionDeletionMaintenanceSkippedLocked",
  "SessionDeletionMaintenanceLongRunning",
  "SessionDeletionMaintenanceLongRunningSevere",
  "SessionDeletionMaintenanceFailed",
  "SessionDeletionStrandedQueued",
  "SessionDeletionPoisoned",
  "SessionDeletionSnapshotFailed",
  "SessionDeletionMaintenanceCompleted",
  "SessionDeletionMaintenanceFanoutSkipped",
  "CriticalTableBackupCompleted",
  "CriticalTableBackupPartial",
  "CriticalTableBackupFailed",
  "CriticalTableBackupSkippedLocked",
  "BackupRowRestored",
  "VerdictCalibrationDrift",
  "SoftwareInventoryCounterWriteFailed",
  "VulnerabilityDataSyncDegraded",
  "CpeMappingUnavailable",
  "CpeAutoMappingsCreated",
  "EntraTenantCheckCompleted",
  "PeerBenchmarkCompleted",
  "DeviceBlocked",
  "VersionBlocked",
  "SessionTenantConflict",
  "SessionOwnerMismatch",
  "KillSignalDelivered",
  "EmbeddedCertExpiringSoon",
  "EmbeddedCertExpiringUrgent",
  "EmbeddedCertExpired",
  "EmbeddedCertBundleEmpty",
  "SignalRConnectionsHigh",
  "SignalRConnectionsCritical",
  "SignalRMessagesHigh",
  "SignalRMessagesCritical",
  "PoisonQueueBacklogHigh",
  "PoisonQueueBacklogCritical",
  "ExcessiveSessionEventsAutoActioned",
  "PrivilegedRouteDenied",
  "McpServicePrincipalFirstSeen",
  "ReportUploadLimitReached",
  "RuleEvaluationLimitReached",
  "EmailUpdatesConfirmationLimited",
  "PrincipalRenamed",
  "PrincipalRenameRefused",
  "PlatformRoleChanged",
  "MemberEntryBoundToOtherAccount",
  "OffboardingFeedbackReceived",
  "FeedbackReceived",
  "FeedbackRatingReceived",
  "TenantSignup",
  "SessionReportSubmitted",
  "DiagFilesReportSubmitted",
  "RuleSubmissionReceived",
  "TenantOffboarded",
  "TenantOffboardingFailed",
  "TenantAutoApproved",
  "WelcomeEmailSent",
  "WelcomeEmailSkipped",
  "WelcomeEmailFailed",
  "FarewellEmailSent",
  "FarewellEmailSkipped",
  "FarewellEmailFailed",
  "TenantTrialStarted",
  "TenantTrialExpiring",
  "TenantTrialExpired",
  "TenantPlanDowngraded",
  "TenantRetentionGraceExpiring",
  "TenantRetentionGraceEnded",
  "RuleFrequencyRegression",
  "AppVersionDurationRegression",
  "CollectLogsQuickConfigEnabled",
  "DiagnosticsUploadEnabled",
  "DiagnosticsUploadDisabled",
  "RuleEvaluationStopped",
  "McpQuotaExceeded",
  "SessionActionQueued",
  "SessionTimeouts",
  "AgentEmergencyBreak",
  "AgentBinaryIntegrityMismatch",
  "CmTraceTimeSkewRegression",
  "ExcessiveSessionEvents",
  "SessionTelemetryCeilingReached",
  "NewImeVersionDetected",
  "ImePatternDriftSuspected",
  "BlobStorageMissing",
  "BlobStorageUnreachable",
  "TelemetryItemsRejected",
  "SlaBreachNotification",
  "SlaConsecutiveFailures",
  "SlaEvaluationCompleted",
  "AzureMonitorAlert",
  "PushDeliveryFailed",
  "PushEndpointRefused",
  "AiClientSignInRefused",
] as const;
export type OpsEventTypeName = (typeof OPS_EVENT_TYPES)[number];

/** The tasks of the platform maintenance run, in run order (C# MaintenanceTaskNames, D-460). */
export const MAINTENANCE_TASK_NAMES = [
  "ensureTables",
  "stalledSessions",
  "excessiveEvents",
  "aggregateMetrics",
  "ruleRegressionRadar",
  "appVersionRadar",
  "timeAttribution",
  "deviceJourneys",
  "verdictCalibration",
  "verdictCalibrationRadar",
  "peerBenchmark",
  "usageData",
  "distressReports",
  "opsEvents",
  "unboundedTables",
  "identityLeftovers",
  "renameEvidence",
  "agentBlobStorage",
  "embeddedCertExpiry",
  "poisonQueues",
  "aiClientRefusals",
  "platformStats",
  "pushRetention",
  "emailUpdates",
  "channelHealth",
  "graphAccessRecheck",
  "tenantRegion",
  "orphanSweep",
  "signalRQuota",
  "sessionIndexBackfill",
] as const;
export type MaintenanceTaskName = (typeof MAINTENANCE_TASK_NAMES)[number];

/** How one maintenance task's run ended (C# MaintenanceTaskOutcomes). */
export const MAINTENANCE_TASK_OUTCOMES = [
  "succeeded",
  "partial",
  "skipped",
  "failed",
  "deferred",
] as const;
export type MaintenanceTaskOutcome = (typeof MAINTENANCE_TASK_OUTCOMES)[number];

/** Session-annotation lanes (C# AnnotationLanes). */
export const ANNOTATION_LANES = [
  "operator",
  "tenantadmin",
  "globaladmin",
] as const;
export type AnnotationLane = (typeof ANNOTATION_LANES)[number];

/** Session-annotation verdicts (C# AnnotationVerdicts). */
export const ANNOTATION_VERDICTS = [
  "root_cause_confirmed",
  "analysis_wrong",
  "different_problem",
  "inconclusive",
] as const;
export type AnnotationVerdict = (typeof ANNOTATION_VERDICTS)[number];

/** Community rule submission kinds (C# RuleSubmissionKinds). */
export const RULE_SUBMISSION_KINDS = [
  "gather",
  "analyze",
] as const;
export type RuleSubmissionKind = (typeof RULE_SUBMISSION_KINDS)[number];

/** Effective rule submission statuses incl. the derived published (C# RuleSubmissionStatuses). */
export const RULE_SUBMISSION_STATUSES = [
  "pending",
  "approved",
  "declined",
  "withdrawn",
  "published",
] as const;
export type RuleSubmissionStatus = (typeof RULE_SUBMISSION_STATUSES)[number];

/** How a contributed rule credits its author (C# RuleAttributionModes). */
export const RULE_ATTRIBUTION_MODES = [
  "anonymous",
  "organization",
  "person",
] as const;
export type RuleAttributionMode = (typeof RULE_ATTRIBUTION_MODES)[number];

/** Reviewer decisions on a rule submission (C# RuleSubmissionDecisions). */
export const RULE_SUBMISSION_DECISIONS = [
  "approve",
  "decline",
] as const;
export type RuleSubmissionDecision = (typeof RULE_SUBMISSION_DECISIONS)[number];

/** What a device block does: Block pauses uploads, Kill ends monitoring (C# DeviceBlockActions). */
export const DEVICE_BLOCK_ACTIONS = [
  "Block",
  "Kill",
] as const;
export type DeviceBlockAction = (typeof DEVICE_BLOCK_ACTIONS)[number];

/** Why the platform blocked a session (C# SessionBlockCauses). */
export const SESSION_BLOCK_CAUSES = [
  "event_limit",
  "operator",
] as const;
export type SessionBlockCause = (typeof SESSION_BLOCK_CAUSES)[number];

/** Telemetry stores behind the operator KQL proxy — query_logs(source="telemetry") argument `store` (C# LogQuerySources). */
export const LOG_SOURCES = [
  "backend",
  "web",
  "mcp",
] as const;
export type LogSourceName = (typeof LOG_SOURCES)[number];

/** Every machine-readable `code` an error envelope can carry (C# Constants.ApiErrorCodes + DelegationCodes + DelegatedSlots). */
export const API_ERROR_CODES = [
  "BadRequest",
  "Unauthorized",
  "Forbidden",
  "NotFound",
  "Conflict",
  "Gone",
  "UnprocessableEntity",
  "RateLimited",
  "InternalError",
  "ServiceUnavailable",
  "UpstreamError",
  "UpstreamTimeout",
  "AuthenticationRequired",
  "InsufficientPermissions",
  "CrossTenantAccessDenied",
  "TenantSuspended",
  "ClientAppNotRegistered",
  "FreshTokenRequired",
  "ViewAsInvalid",
  "ViewAsNotAllowed",
  "ViewAsTenantNotFound",
  "ViewAsReadOnly",
  "QuotaExceeded",
  "PairingCodeInvalid",
  "PairingCodeUsed",
  "InvalidSubscription",
  "InvalidDeviceToken",
  "DeviceNotFound",
  "PushChannelRequired",
  "PushNotEligible",
  "EmailUpdatesLinkUnusable",
  "EmailUpdatesConfirmationLimit",
  "PayloadTooLarge",
  "TelemetryItemsRejected",
  "SessionOwnerMismatch",
  "TenantGraphAccessLost",
  "TrialAlreadyConsumed",
  "AlreadyPro",
  "ContactProfileRequired",
  "CascadeAlreadyInFlight",
  "CascadePoisonedUseRestore",
  "KillSwitchActive",
  "CasExhaustedRetryLater",
  "DeletionBackingOff",
  "RunAlreadyActive",
  "EnqueueFailed",
  "PeerBenchmarkNotAvailable",
  "InvalidInvitation",
  "InvitationNotFound",
  "InvitationExpired",
  "InvitationAlreadyUsed",
  "InvitationCancelled",
  "CannotAcceptOwnInvitation",
  "AlreadyManaged",
  "ManagerNotEntitled",
  "DelegatedAdminNotAllowed",
  "NotManagedBySelfService",
  "NotATenantMember",
  "AssigneeNotFound",
  "IdentityBindingConflict",
  "DelegatedSlotLimitReached",
  "InvalidBackupId",
  "MissingBody",
  "InvalidTable",
  "InvalidKeys",
  "InvalidMode",
  "MissingPrecondition",
  "BackupNotFound",
  "RowNotInBackup",
  "JobNotFound",
  "TableNotInBackup",
  "ManifestCorrupt",
  "ManifestSchemaUnsupported",
  "IntegrityCheckFailed",
  "BlobChangedSinceValidation",
  "RowChangedSinceValidation",
  "CurrentRowChanged",
  "MaintenanceInProgress",
  "MaintenanceLeaseLost",
  "JobIdCollision",
] as const;
export type ApiErrorCode = (typeof API_ERROR_CODES)[number];

/** The agent's app failure types, app_install_failed DataJson.failureType (C# Constants.AppFailureTypes). */
export const APP_FAILURE_TYPES = [
  "esp_apps_timeout",
  "esp_apps_detection_failure",
  "esp_apps_install_failure",
] as const;
export type AppFailureType = (typeof APP_FAILURE_TYPES)[number];

/** Lifecycle stages of the tenant activity, in their test order (C# TenantActivityStages). */
export const TENANT_ACTIVITY_STAGES = [
  "neverEnrolled",
  "dormant",
  "new",
  "declining",
  "active",
  "quiet",
] as const;
export type TenantActivityStage = (typeof TENANT_ACTIVITY_STAGES)[number];

/** Which device address a build in GET health/ingest belongs to (C# IngestEndpointKeys). */
export const INGEST_ENDPOINT_KEYS = [
  "device",
  "legacy",
] as const;
export type IngestEndpointKey = (typeof INGEST_ENDPOINT_KEYS)[number];

/** Evidence keys a matched analyze-rule condition writes, per condition source — what a {{signal.key}} token can resolve (C# RuleEvidenceKeys). */
export const ANALYZE_RULE_EVIDENCE_KEYS: Readonly<Record<string, readonly string[]>> = {
  "event_type": ["eventId","sequence","timestamp","eventType","field","value","count","appId","appName","errorPatternId","errorCode","exitCode","status","timeoutHours"],
  "event_data": ["eventId","sequence","timestamp","field","value","appId","appName","errorPatternId","errorCode","exitCode","status","timeoutHours"],
  "event_data_array": ["eventId","sequence","timestamp","eventType","field","value","matchCount","matchedItems","matchedItemsTruncated"],
  "event_count": ["eventId","sequence","timestamp","count","threshold","groupKey","appName"],
  "phase_duration": ["eventId","sequence","phaseStartTimestamp","phaseEndEventId","phase","durationSeconds","durationFormatted"],
  "app_install_duration": ["eventId","sequence","startEventId","startTimestamp","endTimestamp","eventType","appId","appName","durationSeconds","durationFormatted"],
  "event_correlation": ["joinField","joinValue","eventA_eventId","eventA_eventType","eventA_timestamp","eventA_sequence","eventB_eventId","eventB_eventType","eventB_timestamp","eventB_sequence","timeDeltaSeconds","totalMatches","allMatches","matchesTruncated","eventA_appId","eventA_appName","eventA_errorPatternId","eventA_errorCode","eventA_exitCode","eventA_status","eventA_timeoutHours","eventB_appId","eventB_appName","eventB_errorPatternId","eventB_errorCode","eventB_exitCode","eventB_status","eventB_timeoutHours"],
  "clock_skew": ["field","value","direction","eventId","sequence","timestamp","eventType","offsetSeconds","offsetMinutes","jumpSeconds","jumpMinutes","beforeOffsetMinutes","afterOffsetMinutes","sampleCount","batchCount","sentAtBatchCount"],
};
