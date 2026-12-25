using System.Collections.Generic;

namespace AutopilotMonitor.Shared.DataAccess
{
    /// <summary>
    /// Every ops event type the backend can write — the canonical vocabulary.
    /// <para>
    /// These used to be bare string literals at the call sites in <c>OpsEventService</c>, which
    /// meant nothing could enumerate them: the portal alert-rule catalog and the MCP had to
    /// retype the list by hand, and a type that nobody re-typed was written but unroutable and
    /// undiscoverable. Declaring them here makes the vocabulary reflectable, so the alert-rule
    /// catalog check and the shared manifest (which feeds the MCP) derive from ONE source.
    /// </para>
    /// <para>
    /// Adding a type: declare it here, use the constant at the call site (a raw literal fails
    /// <c>OpsEventTypeDualRegisterTests</c>), and list it in <c>OPS_EVENT_TYPES</c> in
    /// <c>OpsAlertRulesSection.tsx</c> so an operator can route an alert on it. Constant name
    /// == wire value.
    /// </para>
    /// </summary>
    public static class OpsEventTypes
    {
        // ── Consent ── Consent flow + dual app-registration homing.
        public const string ConsentFlowStarted             = "ConsentFlowStarted";
        public const string ConsentFlowSuccess             = "ConsentFlowSuccess";
        public const string ConsentFlowFailed              = "ConsentFlowFailed";
        public const string ConsentRedirectUriMismatch     = "ConsentRedirectUriMismatch";
        public const string AppHomingFlipped               = "AppHomingFlipped";
        public const string AppHomingFlippedWithEntraRoles = "AppHomingFlippedWithEntraRoles";
        public const string GraphAccessRejected            = "GraphAccessRejected";
        public const string GraphAccessRecovered           = "GraphAccessRecovered";
        public const string GraphAppCredentialRejected     = "GraphAppCredentialRejected";
        /// <summary>
        /// A switched-on validation still lacks its optional Graph permission 15 minutes after it
        /// first kept a device out: the portal shows its notice. Warning.
        /// </summary>
        public const string AddOnPermissionMissing         = "AddOnPermissionMissing";
        /// <summary>A confirmed missing add-on permission ended: granted, switch turned off, or app-homing flip. Info.</summary>
        public const string AddOnPermissionResolved        = "AddOnPermissionResolved";

        // ── Maintenance ── Scheduled maintenance, cascade deletion, critical-table backup.
        public const string MaintenanceCompleted                        = "MaintenanceCompleted";
        public const string MaintenanceFailed                           = "MaintenanceFailed";
        public const string MaintenanceLongRunning                      = "MaintenanceLongRunning";
        public const string MaintenanceStarted                          = "MaintenanceStarted";
        public const string MaintenanceSkippedLocked                    = "MaintenanceSkippedLocked";
        public const string SessionSweepCompleted                       = "SessionSweepCompleted";
        public const string SessionSweepFailed                          = "SessionSweepFailed";
        public const string OpsEventCleanup                             = "OpsEventCleanup";
        public const string OrphanEventsCleaned                         = "OrphanEventsCleaned";
        /// <summary>Every orphan-session sweep run (Info heartbeat): scanned handles, candidates, cleaned, remaining, per-table totals.</summary>
        public const string OrphanSweepCompleted                        = "OrphanSweepCompleted";
        /// <summary>The sweep run itself failed before or while enumerating (Error); per-candidate failures stay inside Completed.</summary>
        public const string OrphanSweepFailed                           = "OrphanSweepFailed";
        /// <summary>Another sweep run (timer, manual maintenance or a second host instance) held the sweep lease (Warning).</summary>
        public const string OrphanSweepSkippedLocked                    = "OrphanSweepSkippedLocked";
        /// <summary>Weekly read-only reconciliation of EventTypeIndex against the Sessions keys: Info at zero residue, Warning with a sample otherwise.</summary>
        public const string OrphanReconcileCompleted                    = "OrphanReconcileCompleted";
        public const string SessionDeletionMaintenanceStarted           = "SessionDeletionMaintenanceStarted";
        public const string SessionDeletionMaintenanceBudgetExceeded    = "SessionDeletionMaintenanceBudgetExceeded";
        public const string SessionDeletionMaintenanceSkippedLocked     = "SessionDeletionMaintenanceSkippedLocked";
        public const string SessionDeletionMaintenanceLongRunning       = "SessionDeletionMaintenanceLongRunning";
        public const string SessionDeletionMaintenanceLongRunningSevere = "SessionDeletionMaintenanceLongRunningSevere";
        public const string SessionDeletionMaintenanceFailed            = "SessionDeletionMaintenanceFailed";
        public const string SessionDeletionStrandedQueued               = "SessionDeletionStrandedQueued";
        public const string SessionDeletionPoisoned                     = "SessionDeletionPoisoned";
        /// <summary>The deletion snapshot of a session could not be produced; the session waits before the next attempt (Warning, from the third failure Error).</summary>
        public const string SessionDeletionSnapshotFailed               = "SessionDeletionSnapshotFailed";
        public const string SessionDeletionMaintenanceCompleted         = "SessionDeletionMaintenanceCompleted";
        public const string SessionDeletionMaintenanceFanoutSkipped     = "SessionDeletionMaintenanceFanoutSkipped";
        public const string CriticalTableBackupCompleted                = "CriticalTableBackupCompleted";
        public const string CriticalTableBackupPartial                  = "CriticalTableBackupPartial";
        public const string CriticalTableBackupFailed                   = "CriticalTableBackupFailed";
        public const string CriticalTableBackupSkippedLocked            = "CriticalTableBackupSkippedLocked";
        public const string BackupRowRestored                           = "BackupRowRestored";
        public const string VerdictCalibrationDrift                     = "VerdictCalibrationDrift";
        /// <summary>
        /// A vulnerability-correlation run could not write every SoftwareInventory counter, or the
        /// per-session contributions side-row. Warning; one event per run with failure counts and
        /// up to five sample keys, never one per key and never in the tenant audit trail.
        /// </summary>
        public const string SoftwareInventoryCounterWriteFailed         = "SoftwareInventoryCounterWriteFailed";
        /// <summary>
        /// The nightly vulnerability data sync finished, but a part of it did not: a source was not
        /// refreshed, the CVE cache walk was cut off because NVD stopped answering or has not reached
        /// its end for two days, products have waited for their first CVE data for more than a day,
        /// the product dictionary is older than a week, or inventory rows did not take their CPE.
        /// Warning; at most one event per run, naming the parts.
        /// </summary>
        public const string VulnerabilityDataSyncDegraded               = "VulnerabilityDataSyncDegraded";
        /// <summary>
        /// The software-to-CPE mappings are not what they should be: they could not be read (Error
        /// when the instance holds no earlier copy, because scans are postponed then; Warning while
        /// an earlier copy keeps serving), or an import fetched a list the check refused (Error; the
        /// mappings in service were kept). Today's events are read before one is written: one event
        /// per UTC day, cause and severity, unless two instances record at the same moment.
        /// </summary>
        public const string CpeMappingUnavailable                       = "CpeMappingUnavailable";
        /// <summary>
        /// The nightly run gave programs an automatic CPE mapping because their name is exactly an
        /// NVD product name. Info; one event per run that created any, naming program and product,
        /// so each new one can be looked over. An operator's own Auto-Map raises none.
        /// </summary>
        public const string CpeAutoMappingsCreated                      = "CpeAutoMappingsCreated";
        /// <summary>
        /// A check of the tenants against Microsoft Entra's public sign-in metadata (D-453). Info; one
        /// event per Global Admin "Check Now", and from the 2-hourly region fill only when it changed a
        /// tenant's not-found mark. Counts plus the tenants newly marked and the ones Entra knows again.
        /// </summary>
        public const string EntraTenantCheckCompleted                   = "EntraTenantCheckCompleted";
        /// <summary>
        /// The daily peer benchmark computation finished. Info; one event per computing run, with the
        /// organizations and groups it covered, the comparisons it wrote and the tenants it left out.
        /// </summary>
        public const string PeerBenchmarkCompleted                      = "PeerBenchmarkCompleted";

        // ── Security ── Blocks, ownership conflicts, certificate expiry, capacity + poison-queue alarms.
        public const string DeviceBlocked                      = "DeviceBlocked";
        public const string VersionBlocked                     = "VersionBlocked";
        public const string SessionTenantConflict              = "SessionTenantConflict";
        public const string SessionOwnerMismatch               = "SessionOwnerMismatch";
        public const string KillSignalDelivered                = "KillSignalDelivered";
        public const string EmbeddedCertExpiringSoon           = "EmbeddedCertExpiringSoon";
        public const string EmbeddedCertExpiringUrgent         = "EmbeddedCertExpiringUrgent";
        public const string EmbeddedCertExpired                = "EmbeddedCertExpired";
        public const string EmbeddedCertBundleEmpty            = "EmbeddedCertBundleEmpty";
        public const string SignalRConnectionsHigh             = "SignalRConnectionsHigh";
        public const string SignalRConnectionsCritical         = "SignalRConnectionsCritical";
        public const string SignalRMessagesHigh                = "SignalRMessagesHigh";
        public const string SignalRMessagesCritical            = "SignalRMessagesCritical";
        public const string PoisonQueueBacklogHigh             = "PoisonQueueBacklogHigh";
        public const string PoisonQueueBacklogCritical         = "PoisonQueueBacklogCritical";
        public const string ExcessiveSessionEventsAutoActioned = "ExcessiveSessionEventsAutoActioned";
        /// <summary>
        /// An authenticated caller without the GlobalAdmin role was refused (403) on a
        /// <c>GlobalAdminOnly</c> route — including the MCP probe a non-GA tool call triggers.
        /// Critical for callers without any platform role, Warning for a Global Reader.
        /// </summary>
        public const string PrivilegedRouteDenied               = "PrivilegedRouteDenied";
        /// <summary>
        /// An application principal (service principal presenting an app-only token, key
        /// <c>app:&lt;client-id&gt;</c>) opened its first MCP session — recorded once per application and
        /// home tenant so new automation never starts unnoticed. Info; the radar for what it does
        /// afterwards is the per-user usage view.
        /// </summary>
        public const string McpServicePrincipalFirstSeen         = "McpServicePrincipalFirstSeen";
        /// <summary>
        /// Every report-upload slot of an instance was taken and a caller was answered 429 (session
        /// report or diagnostic files, up to 20 MiB each). Warning; at most one per instance and hour,
        /// further refusals stay in the Warning trace. Uploads are rare and seconds apart, so this is
        /// unusual load or someone aiming large bodies at the worker.
        /// </summary>
        public const string ReportUploadLimitReached             = "ReportUploadLimitReached";
        /// <summary>
        /// Every slot of a rule-work gate of an instance was taken and a caller was answered 429:
        /// the analyze dry-run, the manual re-analysis or the logparser pattern test (details:
        /// <c>gate</c>). Warning; at most one per instance, gate and hour, further refusals stay in
        /// the Warning trace. Legitimate use never fills a gate, so this is load aimed at it.
        /// </summary>
        public const string RuleEvaluationLimitReached           = "RuleEvaluationLimitReached";
        /// <summary>
        /// A portal user asked for a fourth e-mail updates confirmation mail within 24 hours and was
        /// answered 429. Warning; at most one per instance and hour, further refusals stay in the Warning
        /// trace. Recorded against the person's home tenant; the details never carry the address.
        /// </summary>
        public const string EmailUpdatesConfirmationLimited      = "EmailUpdatesConfirmationLimited";
        /// <summary>
        /// An Entra account's UPN changed (same tenant id and object id) and its role rows moved from the
        /// old UPN to the new one, or would have moved (dry run). Info; Warning when a platform role moved,
        /// an existing entry under the new UPN won over a disabled old one, or the account moved twice
        /// within 24 h (D-456).
        /// </summary>
        public const string PrincipalRenamed                     = "PrincipalRenamed";
        /// <summary>
        /// A UPN change was not followed because the new UPN already belongs to another identity, its
        /// binding changed during the move, or a row could not be re-created after its old copy was
        /// deleted (details carry the row). Critical; at most one per account and hour (D-456).
        /// </summary>
        public const string PrincipalRenameRefused               = "PrincipalRenameRefused";
        /// <summary>
        /// A Global Admin granted, changed or removed a platform role (GlobalAdmin, GlobalReader) on
        /// Global Users. Warning, every time; the only trail of platform role changes, which never
        /// reach a customer's audit log. Recorded against the person's home tenant, the acting Global
        /// Admin as user (D-461).
        /// </summary>
        public const string PlatformRoleChanged                  = "PlatformRoleChanged";
        /// <summary>
        /// A member entry is pinned to a different account than the one signing in under its UPN (a
        /// re-created account or a reassigned UPN). Warning; at most one per tenant, UPN and day. In
        /// shadow mode (MemberObjectIdPin__Enforce=false) the entry still counts (D-456).
        /// </summary>
        public const string MemberEntryBoundToOtherAccount       = "MemberEntryBoundToOtherAccount";

        // ── Tenant ── Tenant lifecycle: offboarding, trials, plan changes, regression radars, config toggles.
        public const string OffboardingFeedbackReceived   = "OffboardingFeedbackReceived";
        /// <summary>
        /// A member of a tenant sent feedback from the portal's help menu (<c>POST feedback/general</c>).
        /// Info. Message and details never carry the feedback text or the sender — the text is read in
        /// the portal (User Feedback), so a channel bound to this rule receives no personal data.
        /// </summary>
        public const string FeedbackReceived              = "FeedbackReceived";
        /// <summary>
        /// A member rated the portal in the feedback bubble (<c>POST feedback</c>) — once per person, a
        /// dismissal raises nothing. Info. Message and details carry the stars and the comment length,
        /// never the comment or the sender; the comment is read in the portal (User Feedback).
        /// </summary>
        public const string FeedbackRatingReceived        = "FeedbackRatingReceived";
        /// <summary>
        /// A new tenant signed up: its first sign-in seeded the domain (<c>auth/me</c>). Info. Message and
        /// details carry no personal data — the Tenants page has the rest.
        /// </summary>
        public const string TenantSignup                  = "TenantSignup";
        /// <summary>A member submitted a session report. Info; details name the session and report id only.</summary>
        public const string SessionReportSubmitted        = "SessionReportSubmitted";
        /// <summary>A member submitted logs without a session (Submit Logs). Info; details name the report id only.</summary>
        public const string DiagFilesReportSubmitted      = "DiagFilesReportSubmitted";
        /// <summary>A member submitted a gather or analyze rule for review. Info; details name submission, kind and source rule id only.</summary>
        public const string RuleSubmissionReceived        = "RuleSubmissionReceived";
        public const string TenantOffboarded              = "TenantOffboarded";
        public const string TenantOffboardingFailed       = "TenantOffboardingFailed";
        public const string TenantAutoApproved            = "TenantAutoApproved";
        public const string WelcomeEmailSent              = "WelcomeEmailSent";
        public const string WelcomeEmailSkipped           = "WelcomeEmailSkipped";
        public const string WelcomeEmailFailed            = "WelcomeEmailFailed";
        /// <summary>
        /// Post-offboarding farewell mail, recorded by the offboarding worker after the History
        /// row went Completed. Sent (Info) = the provider accepted it; Skipped (Warning) = no
        /// contact address was captured before the wipe, the customer left in silence; Failed
        /// (Error) = an address was there and the mail did not go out. The only record of the
        /// send: its success log is Information and never reaches Application Insights.
        /// </summary>
        public const string FarewellEmailSent             = "FarewellEmailSent";
        public const string FarewellEmailSkipped          = "FarewellEmailSkipped";
        public const string FarewellEmailFailed           = "FarewellEmailFailed";
        public const string TenantTrialStarted            = "TenantTrialStarted";
        public const string TenantTrialExpiring           = "TenantTrialExpiring";
        public const string TenantTrialExpired            = "TenantTrialExpired";
        public const string TenantPlanDowngraded          = "TenantPlanDowngraded";
        public const string TenantRetentionGraceExpiring  = "TenantRetentionGraceExpiring";
        public const string TenantRetentionGraceEnded     = "TenantRetentionGraceEnded";
        public const string RuleFrequencyRegression       = "RuleFrequencyRegression";
        public const string AppVersionDurationRegression  = "AppVersionDurationRegression";
        public const string CollectLogsQuickConfigEnabled = "CollectLogsQuickConfigEnabled";
        public const string DiagnosticsUploadEnabled      = "DiagnosticsUploadEnabled";
        public const string DiagnosticsUploadDisabled     = "DiagnosticsUploadDisabled";
        /// <summary>
        /// An analysis run stopped a rule because a regex hit its match timeout, or used up its time
        /// budget in it (details: <c>reason</c>, <c>skippedRules</c>). Warning for a tenant's custom
        /// rule (the author's pattern), Error for a built-in or community rule (ours met data it
        /// cannot handle, or the instance stalled). At most one per instance, tenant and rule per
        /// hour and 20 per instance and hour; every stop is in the Warning trace.
        /// </summary>
        public const string RuleEvaluationStopped         = "RuleEvaluationStopped";
        /// <summary>
        /// An MCP caller ran into a daily or monthly request quota of its home tenant and was answered
        /// 429 (details: <c>level</c> account or organization, <c>scope</c>, <c>plan</c>, <c>limit</c>,
        /// <c>used</c>, <c>resetUtc</c>). Info; at most one per instance, account or organization,
        /// window and period — every refused request stays in the Warning trace.
        /// </summary>
        public const string McpQuotaExceeded              = "McpQuotaExceeded";

        // ── Agent ── Agent + device-side health signals.
        public const string SessionActionQueued          = "SessionActionQueued";
        public const string SessionTimeouts              = "SessionTimeouts";
        public const string AgentEmergencyBreak          = "AgentEmergencyBreak";
        public const string AgentBinaryIntegrityMismatch = "AgentBinaryIntegrityMismatch";
        public const string CmTraceTimeSkewRegression    = "CmTraceTimeSkewRegression";
        public const string ExcessiveSessionEvents       = "ExcessiveSessionEvents";
        /// <summary>A session reached the fixed ceiling on stored telemetry; what it uploads from now on is not stored (Warning, once per session).</summary>
        public const string SessionTelemetryCeilingReached = "SessionTelemetryCeilingReached";
        public const string NewImeVersionDetected        = "NewImeVersionDetected";
        public const string ImePatternDriftSuspected     = "ImePatternDriftSuspected";
        public const string BlobStorageMissing           = "BlobStorageMissing";
        public const string BlobStorageUnreachable       = "BlobStorageUnreachable";
        /// <summary>
        /// The telemetry ingest answered a batch with 422 poison: items with an unknown Kind or an
        /// unparseable payload were named back to the agent instead of being dropped silently.
        /// One event per rejected batch — a burst across sessions of one agent version is a
        /// wire-contract drift between that agent line and the deployed backend.
        /// </summary>
        public const string TelemetryItemsRejected       = "TelemetryItemsRejected";

        // ── Sla ── SLA evaluation outcomes.
        public const string SlaBreachNotification  = "SlaBreachNotification";
        public const string SlaConsecutiveFailures = "SlaConsecutiveFailures";
        public const string SlaEvaluationCompleted = "SlaEvaluationCompleted";

        // ── Platform ── Platform infrastructure alerts relayed from Azure Monitor, push channel health,
        // AI clients the MCP sign-in turned away.
        public const string AzureMonitorAlert = "AzureMonitorAlert";
        /// <summary>
        /// The push sender got a configuration-class answer from a push service (400/401/403:
        /// bad VAPID key, bad TTL) or a device's VAPID kid no longer matches the configured keys.
        /// Error; at most one per hour per cause and instance (in-process cache). Details name
        /// the service host, the status and the kid — never an endpoint.
        /// </summary>
        public const string PushDeliveryFailed = "PushDeliveryFailed";
        /// <summary>
        /// A pairing or re-subscribe named an endpoint outside the push-service allow-list. Warning;
        /// details carry the hostname only, so a new browser push service shows up without the
        /// endpoint (a credential) leaving the backend.
        /// </summary>
        public const string PushEndpointRefused = "PushEndpointRefused";
        /// <summary>
        /// The MCP server's sign-in turned away a callback host that is on no redirect list: an AI client
        /// nobody has allowed yet (maintenance task <c>aiClientRefusals</c>). Warning; one event per host
        /// in 30 days, and one summary event (<c>hostCount</c>, <c>hosts</c>) instead when a single run
        /// finds more new hosts than it reports one by one. The message names the host only; the names
        /// the clients gave themselves stay in the details.
        /// </summary>
        public const string AiClientSignInRefused = "AiClientSignInRefused";

        /// <summary>Every declared type, declaration order (grouped by category).</summary>
        public static readonly IReadOnlyList<string> All = new[]
        {
            ConsentFlowStarted, ConsentFlowSuccess, ConsentFlowFailed, ConsentRedirectUriMismatch, AppHomingFlipped, AppHomingFlippedWithEntraRoles, GraphAccessRejected, GraphAccessRecovered, GraphAppCredentialRejected, AddOnPermissionMissing, AddOnPermissionResolved,
            MaintenanceCompleted, MaintenanceFailed, MaintenanceLongRunning, MaintenanceStarted, MaintenanceSkippedLocked, SessionSweepCompleted, SessionSweepFailed, OpsEventCleanup, OrphanEventsCleaned, OrphanSweepCompleted, OrphanSweepFailed, OrphanSweepSkippedLocked, OrphanReconcileCompleted, SessionDeletionMaintenanceStarted, SessionDeletionMaintenanceBudgetExceeded, SessionDeletionMaintenanceSkippedLocked, SessionDeletionMaintenanceLongRunning, SessionDeletionMaintenanceLongRunningSevere, SessionDeletionMaintenanceFailed, SessionDeletionStrandedQueued, SessionDeletionPoisoned, SessionDeletionSnapshotFailed, SessionDeletionMaintenanceCompleted, SessionDeletionMaintenanceFanoutSkipped, CriticalTableBackupCompleted, CriticalTableBackupPartial, CriticalTableBackupFailed, CriticalTableBackupSkippedLocked, BackupRowRestored, VerdictCalibrationDrift, SoftwareInventoryCounterWriteFailed, VulnerabilityDataSyncDegraded, CpeMappingUnavailable, CpeAutoMappingsCreated, EntraTenantCheckCompleted, PeerBenchmarkCompleted,
            DeviceBlocked, VersionBlocked, SessionTenantConflict, SessionOwnerMismatch, KillSignalDelivered, EmbeddedCertExpiringSoon, EmbeddedCertExpiringUrgent, EmbeddedCertExpired, EmbeddedCertBundleEmpty, SignalRConnectionsHigh, SignalRConnectionsCritical, SignalRMessagesHigh, SignalRMessagesCritical, PoisonQueueBacklogHigh, PoisonQueueBacklogCritical, ExcessiveSessionEventsAutoActioned, PrivilegedRouteDenied, McpServicePrincipalFirstSeen, ReportUploadLimitReached, RuleEvaluationLimitReached, EmailUpdatesConfirmationLimited, PrincipalRenamed, PrincipalRenameRefused, PlatformRoleChanged, MemberEntryBoundToOtherAccount,
            OffboardingFeedbackReceived, FeedbackReceived, FeedbackRatingReceived, TenantSignup, SessionReportSubmitted, DiagFilesReportSubmitted, RuleSubmissionReceived, TenantOffboarded, TenantOffboardingFailed, TenantAutoApproved, WelcomeEmailSent, WelcomeEmailSkipped, WelcomeEmailFailed, FarewellEmailSent, FarewellEmailSkipped, FarewellEmailFailed, TenantTrialStarted, TenantTrialExpiring, TenantTrialExpired, TenantPlanDowngraded, TenantRetentionGraceExpiring, TenantRetentionGraceEnded, RuleFrequencyRegression, AppVersionDurationRegression, CollectLogsQuickConfigEnabled, DiagnosticsUploadEnabled, DiagnosticsUploadDisabled, RuleEvaluationStopped, McpQuotaExceeded,
            SessionActionQueued, SessionTimeouts, AgentEmergencyBreak, AgentBinaryIntegrityMismatch, CmTraceTimeSkewRegression, ExcessiveSessionEvents, SessionTelemetryCeilingReached, NewImeVersionDetected, ImePatternDriftSuspected, BlobStorageMissing, BlobStorageUnreachable, TelemetryItemsRejected,
            SlaBreachNotification, SlaConsecutiveFailures, SlaEvaluationCompleted,
            AzureMonitorAlert, PushDeliveryFailed, PushEndpointRefused, AiClientSignInRefused,
        };
    }
}
