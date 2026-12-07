using System;
using System.Collections.Generic;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models.Offboarding;

namespace AutopilotMonitor.Shared.Models
{
    // ---------------------------------------------------------------------------
    // Wire DTOs for the Functions/Admin folder (anonymous-object → typed migration).
    // Every envelope implements IApiResponse; nested item classes stay flat and
    // interface-free. Declaration order == wire order on every class.
    // ---------------------------------------------------------------------------

    /// <summary>One currently active web user as listed by GET global/presence.</summary>
    // Declaration order == wire order.
    public class ActiveUserItem
    {
        public string TenantId { get; set; } = default!;
        public string Upn { get; set; } = default!;
        public string UserRole { get; set; } = default!;
        public DateTime LastSeen { get; set; }

        /// <summary>Whole seconds since <see cref="LastSeen"/>, floored at 0.</summary>
        public int SecondsAgo { get; set; }
    }

    /// <summary>Response of GET global/presence: users active within the requested window.</summary>
    // Declaration order == wire order.
    public class GetActiveUsersResponse : IApiResponse
    {
        public bool Success { get; set; }
        public int WindowMinutes { get; set; }
        public int ActiveCount { get; set; }
        public IReadOnlyList<ActiveUserItem> Users { get; set; } = default!;
    }

    /// <summary>
    /// Shared response of the audit-log listing endpoints (GET audit/logs and
    /// GET global/audit/logs), paged and non-paged: the non-paged variant leaves
    /// <see cref="NextLink"/> null so the key is absent, exactly like the old literal.
    /// </summary>
    // Declaration order == wire order.
    public class AuditLogListResponse : IApiResponse
    {
        public bool Success { get; set; }
        public int Count { get; set; }
        public IReadOnlyList<AuditLogEntry> Logs { get; set; } = default!;

        /// <summary>Absolute-path link to the next page, or null on the last page / non-paged variant — the key is omitted when null.</summary>
        public string? NextLink { get; set; }
    }

    /// <summary>
    /// Response of GET global/ops-events, paged and non-paged: the non-paged variant leaves
    /// <see cref="NextLink"/> null so the key is absent, exactly like the old literal.
    /// </summary>
    // Declaration order == wire order.
    public class OpsEventListResponse : IApiResponse
    {
        public bool Success { get; set; }
        public int Count { get; set; }
        public IReadOnlyList<OpsEventEntry> Events { get; set; } = default!;

        /// <summary>Absolute-path link to the next page, or null on the last page / non-paged variant — the key is omitted when null.</summary>
        public string? NextLink { get; set; }
    }

    /// <summary>Response of GET config/{tenantId}/autopilot-device-validation/consent-url.</summary>
    // Declaration order == wire order.
    public class AutopilotConsentUrlResponse : IApiResponse
    {
        public string ConsentUrl { get; set; } = default!;

        /// <summary>True when the self-service app-homing funnel targeted the primary app registration.</summary>
        public bool WillAutoFlipHoming { get; set; }
    }

    /// <summary>Response of GET config/{tenantId}/autopilot-device-validation/consent-status.</summary>
    // Declaration order == wire order.
    public class AutopilotConsentStatusResponse : IApiResponse
    {
        public bool IsConsented { get; set; }

        /// <summary>Human-readable detail from the consent probe, or null — the key is omitted when null.</summary>
        public string? Message { get; set; }

        public bool HomingFlipped { get; set; }

        /// <summary>True when the homing auto-flip was deferred (consent still propagating / transient) — a retry converges.</summary>
        public bool AppHomingPending { get; set; }

        /// <summary>
        /// Legacy add-on Graph roles the primary app lacks, blocking the homing flip until granted
        /// on the primary app; null when nothing blocks — the key is omitted when null.
        /// </summary>
        public IReadOnlyList<string>? AppHomingMissingRoles { get; set; }
    }

    /// <summary>Response of GET config/{tenantId}/autopilot-device-validation/access-check.</summary>
    // Declaration order == wire order.
    public class AutopilotAccessCheckResponse : IApiResponse
    {
        public bool AccessPresent { get; set; }

        /// <summary>True when the probe was inconclusive (timeout / Graph 5xx) — treat as unknown, not "absent".</summary>
        public bool IsTransient { get; set; }

        public string RequiredPermission { get; set; } = default!;
        public bool HomingFlipped { get; set; }

        /// <summary>True when the homing auto-flip was deferred (consent still propagating / transient) — a retry converges.</summary>
        public bool AppHomingPending { get; set; }

        /// <summary>
        /// Legacy add-on Graph roles the primary app lacks, blocking the homing flip until granted
        /// on the primary app; null when nothing blocks — the key is omitted when null.
        /// </summary>
        public IReadOnlyList<string>? AppHomingMissingRoles { get; set; }
    }

    /// <summary>
    /// Response of POST maintenance/backfill-occurred-utc: the backfill run report plus trigger
    /// attribution. Key layout is identical to <see cref="ReclassifyJobRunResponse"/> — the two
    /// one-shot job triggers share one wire shape, split into two classes only for the typed slot.
    /// </summary>
    // Declaration order == wire order.
    public class BackfillJobRunResponse : IApiResponse
    {
        public bool Success { get; set; }
        public BackfillResult Result { get; set; } = default!;
        public string TriggeredBy { get; set; } = default!;
        public DateTime TriggeredAt { get; set; }
    }

    /// <summary>
    /// Response of POST maintenance/reclassify-legacy: the reclassification run report plus
    /// trigger attribution. See <see cref="BackfillJobRunResponse"/> for the shared key layout.
    /// </summary>
    // Declaration order == wire order.
    public class ReclassifyJobRunResponse : IApiResponse
    {
        public bool Success { get; set; }
        public ReclassificationResult Result { get; set; } = default!;
        public string TriggeredBy { get; set; } = default!;
        public DateTime TriggeredAt { get; set; }
    }

    /// <summary>
    /// Response of POST maintenance/trigger (202 Accepted): the run is queued, not done (D-460). It reports under
    /// <see cref="RunId"/> through the Maintenance* ops events (Started, Completed, Failed, SkippedLocked) and
    /// GET maintenance/tasks.
    /// </summary>
    // Declaration order == wire order.
    public class TriggerMaintenanceResponse : IApiResponse
    {
        public string Message { get; set; } = default!;
        /// <summary>The id the run's ops events and task state carry.</summary>
        public string RunId { get; set; } = default!;
        public string TriggeredBy { get; set; } = default!;
        public DateTime TriggeredAt { get; set; }
        /// <summary>The tasks the run will do (<see cref="MaintenanceTaskNames"/>), in run order.</summary>
        public List<string> Tasks { get; set; } = new List<string>();
        /// <summary>The day the date-taking tasks work on (yyyy-MM-dd); null = their usual day.</summary>
        public string? TargetDate { get; set; }
    }

    /// <summary>
    /// Response of GET maintenance/tasks (D-460): the maintenance catalog in run order with every task's cadence, next
    /// timer run and last run, and the state of the run as a whole.
    /// </summary>
    // Declaration order == wire order.
    public class MaintenanceTasksResponse : IApiResponse
    {
        /// <summary>A run holds the maintenance lease right now.</summary>
        public bool RunActive { get; set; }
        /// <summary>The latest run, timer or requested; null before the first.</summary>
        public MaintenanceRunInfo? LastRun { get; set; }
        /// <summary>The latest requested run the lease turned away, while it is newer than <see cref="LastRun"/>.</summary>
        public MaintenanceRunInfo? LastSkipped { get; set; }
        public List<MaintenanceTaskInfo> Tasks { get; set; } = new List<MaintenanceTaskInfo>();
    }

    /// <summary>One maintenance run as GET maintenance/tasks shows it.</summary>
    // Declaration order == wire order.
    [WireContract]
    public class MaintenanceRunInfo
    {
        public string RunId { get; set; } = default!;
        public string TriggeredBy { get; set; } = default!;
        /// <summary>The task names asked for, "all" for every task, "due" for a timer run.</summary>
        public List<string> Requested { get; set; } = new List<string>();
        public DateTime StartedAt { get; set; }
        /// <summary>The task the run was on when it was last seen; null once it finished.</summary>
        public string? CurrentTask { get; set; }
        public DateTime? FinishedAt { get; set; }
        /// <summary>The run has no finish although no run holds the lease: it stopped at <see cref="CurrentTask"/> (host restart, timeout).</summary>
        public bool Interrupted { get; set; }
    }

    /// <summary>One task of the maintenance catalog as GET maintenance/tasks shows it.</summary>
    // Declaration order == wire order.
    [WireContract]
    public class MaintenanceTaskInfo
    {
        /// <summary><see cref="MaintenanceTaskNames"/>.</summary>
        public string Name { get; set; } = default!;
        /// <summary><see cref="MaintenanceTaskGroups"/>.</summary>
        public string Group { get; set; } = default!;
        public string Description { get; set; } = default!;
        /// <summary>Hours between the timer's runs of the task (2 = every run); null = only on request.</summary>
        public int? PeriodHours { get; set; }
        /// <summary>The UTC hour the task's periods start at.</summary>
        public int AnchorHourUtc { get; set; }
        /// <summary>A requested run may point the task at another day (POST maintenance/trigger, date).</summary>
        public bool AcceptsDate { get; set; }
        /// <summary>When the timer runs the task next; null for an on-request task.</summary>
        public DateTime? NextDueAt { get; set; }
        /// <summary>Null when the task has not run since the catalog exists.</summary>
        public MaintenanceTaskLastRun? LastRun { get; set; }
        public DateTime? LastSucceededAt { get; set; }
        /// <summary>Runs in a row that ended failed or partial; 3 turn the run's report into an Error.</summary>
        public int ConsecutiveFailures { get; set; }
    }

    /// <summary>The last run of one maintenance task.</summary>
    // Declaration order == wire order.
    [WireContract]
    public class MaintenanceTaskLastRun
    {
        public string RunId { get; set; } = default!;
        public string TriggeredBy { get; set; } = default!;
        public DateTime StartedAt { get; set; }
        public long DurationMs { get; set; }
        /// <summary><see cref="MaintenanceTaskOutcomes"/>.</summary>
        public string Outcome { get; set; } = default!;
        /// <summary>What the task counted, its element failures and its skip reason (at most 512 characters).</summary>
        public string? Summary { get; set; }
        /// <summary>The exception of a failed task (at most 1,024 characters).</summary>
        public string? Error { get; set; }
    }

    /// <summary>
    /// Response of POST maintenance/entra-tenant-check: what Microsoft Entra's public sign-in metadata
    /// said about every tenant (offboarding tombstones aside). A tenant Entra does not know (AADSTS90002)
    /// carries the mark entraTenantNotFoundSince on its configuration; nothing is restricted by it.
    /// </summary>
    // Declaration order == wire order.
    public class CheckEntraTenantsResponse : IApiResponse
    {
        /// <summary>Tenants asked; the rest of the rows count as <see cref="Unchecked"/>.</summary>
        public int Checked { get; set; }

        /// <summary>Tenants Entra answered with metadata; their region was filled or corrected where needed.</summary>
        public int Found { get; set; }

        /// <summary>Tenants Entra does not know (AADSTS90002), including <see cref="NewlyNotFound"/>.</summary>
        public int NotFound { get; set; }

        /// <summary>Of <see cref="NotFound"/>: tenants this check marked for the first time.</summary>
        public int NewlyNotFound { get; set; }

        /// <summary>Marked tenants Entra answered again; their mark was cleared.</summary>
        public int FoundAgain { get; set; }

        /// <summary>Tenants without an answer (timeout, error status) or whose row could not be written; unchanged.</summary>
        public int Failed { get; set; }

        /// <summary>Tenants left unasked because the check ran out of time; a later check asks them.</summary>
        public int Unchecked { get; set; }

        public int DurationMs { get; set; }

        /// <summary>Preformatted ISO-8601 timestamp of this response.</summary>
        public string CheckedAt { get; set; } = default!;
    }

    /// <summary>
    /// Response of POST global/session-deletions/maintenance/trigger (202 Accepted): the run is
    /// queued, not done. Its progress surfaces as SessionDeletionMaintenance* ops events.
    /// </summary>
    // Declaration order == wire order.
    public class SessionDeletionMaintenanceTriggerResponse : IApiResponse
    {
        public string Message { get; set; } = default!;
        public string TriggeredBy { get; set; } = default!;
    }

    /// <summary>
    /// Run report of the one-shot OccurredUtc backfill (POST maintenance/backfill-occurred-utc).
    /// </summary>
    // Declaration order == wire order.
    public class BackfillResult
    {
        public string Table { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public int RowsExamined { get; set; }
        public int WouldWrite { get; set; }
        public int Written { get; set; }
        public int SkippedAlreadySet { get; set; }
        public int SkippedUndecodable { get; set; }
        public int Errors { get; set; }
        public string? NextContinuation { get; set; }
        public List<BackfillSample> Samples { get; set; } = new List<BackfillSample>();
    }

    /// <summary>
    /// One sampled row of a backfill run. PartitionKey/RowKey are PAYLOAD here — they identify
    /// the sampled storage row in a Global-Admin-only run report, not ITableEntity metadata.
    /// </summary>
    // Declaration order == wire order.
    public class BackfillSample
    {
        public string PartitionKey { get; set; } = string.Empty;
        public string RowKey { get; set; } = string.Empty;
        public DateTime DecodedUtc { get; set; }
    }

    /// <summary>
    /// Run report of the legacy-session reclassification job (POST maintenance/reclassify-legacy).
    /// </summary>
    // Declaration order == wire order.
    public sealed class ReclassificationResult
    {
        public string Mode { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public int TenantsExamined { get; set; }
        public int SessionsExamined { get; set; }
        public int WouldChange { get; set; }
        public int Changed { get; set; }
        public int ToSucceeded { get; set; }
        public int ToIncomplete { get; set; }
        public int KeptFailed { get; set; }
        public int Skipped { get; set; }
        public int Errors { get; set; }
        /// <summary>True when the maxSessions cap stopped the run before the backlog was exhausted — re-run to continue.</summary>
        public bool CapReached { get; set; }
        public List<ReclassificationSample> Samples { get; } = new List<ReclassificationSample>();
    }

    // Declaration order == wire order.
    public sealed class ReclassificationSample
    {
        public string TenantId { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
        public string OldStatus { get; set; } = string.Empty;
        public string NewStatus { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
    }

    /// <summary>
    /// One customs-archive run (one (tenantId, historyRowKey) partition) with per-source-table
    /// row counts, as listed by GET global/customs-archive.
    /// </summary>
    // Declaration order == wire order.
    public class CustomsArchiveRunSummary
    {
        public string PartitionKey { get; set; } = string.Empty;
        public string TenantId { get; set; } = string.Empty;
        public string HistoryRowKey { get; set; } = string.Empty;

        /// <summary>Earliest ArchivedAt across the run's rows.</summary>
        public DateTime ArchivedAt { get; set; }

        public int GatherRulesCount { get; set; }
        public int AnalyzeRulesCount { get; set; }
        public int ImeLogPatternsCount { get; set; }
    }

    /// <summary>
    /// One archived entry of a customs-archive run with a truncated EntityJson preview,
    /// as listed by GET global/customs-archive/{tenantId}/{historyRowKey}.
    /// </summary>
    // Declaration order == wire order.
    public class CustomsArchiveEntrySummary
    {
        public string PartitionKey { get; set; } = string.Empty;
        public string RowKey { get; set; } = string.Empty;
        public string OriginalTable { get; set; } = string.Empty;
        public string OriginalRowKey { get; set; } = string.Empty;
        public DateTime ArchivedAt { get; set; }

        /// <summary>First 200 characters of the archived EntityJson.</summary>
        public string EntityJsonPreview { get; set; } = string.Empty;
    }

    /// <summary>Response of GET global/customs-archive: every archive run, newest first.</summary>
    // Declaration order == wire order.
    public class CustomsArchiveRunListResponse : IApiResponse
    {
        public bool Success { get; set; }
        public int Count { get; set; }
        public IReadOnlyList<CustomsArchiveRunSummary> Runs { get; set; } = default!;
    }

    /// <summary>Response of GET global/customs-archive/{tenantId}/{historyRowKey}: the run's entries.</summary>
    // Declaration order == wire order.
    public class CustomsArchiveEntryListResponse : IApiResponse
    {
        public bool Success { get; set; }
        public int Count { get; set; }
        public IReadOnlyList<CustomsArchiveEntrySummary> Entries { get; set; } = default!;
    }

    /// <summary>Response of GET global/customs-archive/{tenantId}/{historyRowKey}/{archiveRowKey}: one full entry.</summary>
    // Declaration order == wire order.
    public class CustomsArchiveEntryResponse : IApiResponse
    {
        public bool Success { get; set; }
        public TenantOffboardingCustomsArchiveEntry Entry { get; set; } = default!;
    }

    /// <summary>Response of DELETE global/customs-archive/{tenantId}/{historyRowKey}: bulk-delete acknowledgement.</summary>
    // Declaration order == wire order.
    public class CustomsArchiveDeleteRunResponse : IApiResponse
    {
        public bool Success { get; set; }

        /// <summary>Number of archive rows removed.</summary>
        public int Deleted { get; set; }
    }

    /// <summary>Response of GET global/delegated-admins: every delegated assignment.</summary>
    // Declaration order == wire order.
    public class DelegatedAdminListResponse : IApiResponse
    {
        public IReadOnlyList<DelegatedAdminEntry> Assignments { get; set; } = default!;
    }

    /// <summary>Response of POST global/delegated-admins: the granted (created/replaced) assignment.</summary>
    // Declaration order == wire order.
    public class DelegatedAdminGrantResponse : IApiResponse
    {
        public DelegatedAdminEntry Assignment { get; set; } = default!;
        /// <summary>The Entra tenant the grantee's name is bound to.</summary>
        public string HomeTenantId { get; set; } = default!;
    }

    /// <summary>Response of POST global/tenant-groups/{groupId}/assignees (201).</summary>
    // Declaration order == wire order.
    public class AssignGroupResponse : IApiResponse
    {
        public string Message { get; set; } = default!;
        /// <summary>The Entra tenant the assignee's name is bound to.</summary>
        public string HomeTenantId { get; set; } = default!;
    }

    /// <summary>
    /// Shared response of the blocked-device listings (GET devices/blocked and
    /// GET global/devices/blocked): the active blocks in scope.
    /// </summary>
    // Declaration order == wire order.
    public class BlockedDeviceListResponse : IApiResponse
    {
        public bool Success { get; set; }
        public IReadOnlyList<BlockedDeviceEntry> Blocked { get; set; } = default!;
    }

    /// <summary>Response of POST devices/block: block/kill acknowledgement.</summary>
    // Declaration order == wire order.
    public class BlockDeviceResponse : IApiResponse
    {
        public bool Success { get; set; }
        public string Message { get; set; } = default!;
        public DateTime UnblockAt { get; set; }

        /// <summary>"Block" or "Kill" (normalized casing).</summary>
        public string Action { get; set; } = default!;
    }

    /// <summary>Response of GET global/email-templates/{kind}: the effective template.</summary>
    // Declaration order == wire order.
    public class EmailTemplateResponse : IApiResponse
    {
        /// <summary>"welcome" or "farewell".</summary>
        public string Kind { get; set; } = default!;

        public string Subject { get; set; } = default!;
        public bool IsOverridden { get; set; }

        /// <summary>The effective template HTML: the override when stored, otherwise the built-in raw template.</summary>
        public string Html { get; set; } = default!;

        public string BuiltInHtml { get; set; } = default!;

        /// <summary>Who stored the override, or null when no override exists — the key is omitted when null.</summary>
        public string? UpdatedBy { get; set; }

        /// <summary>When the override was stored, or null when no override exists — the key is omitted when null.</summary>
        public DateTime? UpdatedUtc { get; set; }

        /// <summary>The domain placeholder token used in the raw template.</summary>
        public string Placeholder { get; set; } = default!;

        public int MaxLength { get; set; }

        /// <summary>
        /// Where a test send goes when the request names no recipient: the caller's tenant activation
        /// notification address, else its ContactEmail, else the caller's UPN. Null when none of them
        /// is set — the key is omitted when null.
        /// </summary>
        public string? TestRecipient { get; set; }

        /// <summary>
        /// Which field <see cref="TestRecipient"/> came from: "notificationEmail", "contactEmail" or
        /// "userPrincipalName". Null together with it — the key is omitted when null.
        /// </summary>
        public string? TestRecipientSource { get; set; }
    }

    /// <summary>Response of PUT global/email-templates/{kind}: override stored.</summary>
    // Declaration order == wire order.
    public class EmailTemplateSaveResponse : IApiResponse
    {
        /// <summary>"welcome" or "farewell".</summary>
        public string Kind { get; set; } = default!;

        public bool IsOverridden { get; set; }
        public string UpdatedBy { get; set; } = default!;
        public DateTime UpdatedUtc { get; set; }
    }

    /// <summary>Response of DELETE global/email-templates/{kind}: reset to the built-in template.</summary>
    // Declaration order == wire order.
    public class EmailTemplateResetResponse : IApiResponse
    {
        /// <summary>"welcome" or "farewell".</summary>
        public string Kind { get; set; } = default!;

        public bool IsOverridden { get; set; }
    }

    /// <summary>Response of POST global/email-templates/{kind}/test: the test mail was accepted by the provider.</summary>
    // Declaration order == wire order.
    public class EmailTemplateTestSendResponse : IApiResponse
    {
        public string SentTo { get; set; } = default!;
        public string DomainName { get; set; } = default!;

        /// <summary>True when an unsaved draft body was sent instead of the effective template.</summary>
        public bool Draft { get; set; }
    }

    /// <summary>Response of GET global/identity-bindings: every admin identity binding.</summary>
    // Declaration order == wire order.
    public class IdentityBindingListResponse : IApiResponse
    {
        public IReadOnlyList<AdminIdentityBinding> Bindings { get; set; } = default!;
    }

    /// <summary>Response of PUT global/identity-bindings/{upn}: the replaced binding.</summary>
    // Declaration order == wire order.
    public class IdentityBindingResponse : IApiResponse
    {
        public AdminIdentityBinding Binding { get; set; } = default!;
    }

    /// <summary>Reseed counters for a rule table with sunset handling (gather / analyze).</summary>
    // Declaration order == wire order.
    public class ReseedRuleCountsNode
    {
        public int Deleted { get; set; }
        public int Written { get; set; }

        /// <summary>Orphan per-tenant RuleState rows cleaned while sunsetting rules missing from the new catalog.</summary>
        public int OrphanStatesGcd { get; set; }

        /// <summary>Sunset rules skipped on failure (retried on the next reseed).</summary>
        public int SunsetSkipped { get; set; }
    }

    /// <summary>Reseed counters for a plain delete-and-rewrite table (IME patterns, CPE mappings).</summary>
    // Declaration order == wire order.
    public class ReseedTableCountsNode
    {
        public int Deleted { get; set; }
        public int Written { get; set; }
    }

    /// <summary>Response of POST rules/reseed-from-github: per-catalog reseed counters.</summary>
    // Declaration order == wire order.
    public class ReseedFromGitHubResponse : IApiResponse
    {
        public bool Success { get; set; }
        public string Message { get; set; } = default!;
        public ReseedRuleCountsNode Gather { get; set; } = default!;
        public ReseedRuleCountsNode Analyze { get; set; } = default!;
        public ReseedTableCountsNode Ime { get; set; } = default!;
        public ReseedTableCountsNode CpeCommunityMappings { get; set; } = default!;
        public ReseedTableCountsNode CpeSeedMappings { get; set; } = default!;

        /// <summary>What the reseed changed on the software inventory rows; null (key omitted) when no CPE list was part of it.</summary>
        public ReseedInventoryNode? CpeInventory { get; set; }

        /// <summary>
        /// Why a CPE mapping list was refused; null (key omitted) when both were imported. A refused
        /// list leaves the mappings in service untouched, and <see cref="Success"/> is false.
        /// </summary>
        public IReadOnlyList<string>? CpeProblems { get; set; }
    }

    /// <summary>Software inventory rows brought in line with the mappings after a reseed.</summary>
    // Declaration order == wire order.
    public class ReseedInventoryNode
    {
        public int Rows { get; set; }

        /// <summary>Rows that got a CPE or a different one.</summary>
        public int Set { get; set; }

        /// <summary>Rows whose CPE was taken away because no mapping names them any more.</summary>
        public int Cleared { get; set; }

        public int Failed { get; set; }

        /// <summary>Products in use without CVE data yet, noted for the next refresh.</summary>
        public int ProductsNoted { get; set; }
    }

    /// <summary>Response of POST tenants/{tenantId}/admins: the created tenant member.</summary>
    // Declaration order == wire order.
    public class TenantAdminCreatedResponse : IApiResponse
    {
        public TenantAdminRow Admin { get; set; } = default!;
    }

    /// <summary>
    /// One tenant member (Admin / Operator / Viewer) on the wire — the item of the bare-array
    /// GET tenants/{tenantId}/admins and the created member of the POST. Deliberately NOT the
    /// storage entity: the ITableEntity keys (partitionKey/rowKey/eTag/timestamp) that the
    /// pre-2026-08-31 wire carried are storage internals and were dropped from the contract
    /// (no consumer read them).
    /// </summary>
    // Declaration order == wire order.
    public class TenantAdminRow
    {
        /// <summary>Tenant ID (lowercase).</summary>
        public string TenantId { get; set; } = string.Empty;

        /// <summary>User Principal Name (lowercase).</summary>
        public string Upn { get; set; } = string.Empty;

        public bool IsEnabled { get; set; }
        public DateTime AddedDate { get; set; }
        public string AddedBy { get; set; } = string.Empty;

        /// <summary>Role: "Admin", "Operator", "Viewer". A null (legacy pre-role row) omits the key and means Admin.</summary>
        public string? Role { get; set; }

        /// <summary>Whether this Operator can manage bootstrap tokens (only relevant for Operator).</summary>
        public bool CanManageBootstrapTokens { get; set; }
    }

    /// <summary>Response of GET global/tenant-groups: every group with tenants + assignees.</summary>
    // Declaration order == wire order.
    public class TenantGroupListResponse : IApiResponse
    {
        public IReadOnlyList<TenantGroup> Groups { get; set; } = default!;
    }

    /// <summary>Response of POST global/tenant-groups: the created group's id and (trimmed) name.</summary>
    // Declaration order == wire order.
    public class CreateTenantGroupResponse : IApiResponse
    {
        public string GroupId { get; set; } = default!;
        public string Name { get; set; } = default!;
    }

    /// <summary>Response of GET versions/blocked: every active version block rule.</summary>
    // Declaration order == wire order.
    public class BlockedVersionListResponse : IApiResponse
    {
        public bool Success { get; set; }
        public IReadOnlyList<BlockedVersionEntry> Rules { get; set; } = default!;
    }

    /// <summary>Response of POST versions/block: block/kill rule acknowledgement.</summary>
    // Declaration order == wire order.
    public class BlockVersionResponse : IApiResponse
    {
        public bool Success { get; set; }
        public string Message { get; set; } = default!;
        public string VersionPattern { get; set; } = default!;

        /// <summary>"Block" or "Kill" (normalized casing).</summary>
        public string Action { get; set; } = default!;
    }

    // ── Request bodies (D-207: every body the web/MCP sends is an IApiRequest here) ──

    /// <summary>
    /// Body of POST maintenance/trigger (D-460): exactly one of <see cref="Tasks"/> or <see cref="All"/>; a request
    /// without a body runs every task.
    /// </summary>
    public class TriggerMaintenanceRequest : IApiRequest
    {
        /// <summary>Task names (<see cref="MaintenanceTaskNames"/>); they run in catalog order.</summary>
        public List<string>? Tasks { get; set; }
        /// <summary>Every task of the catalog, the on-request ones included.</summary>
        public bool All { get; set; }
        /// <summary>yyyy-MM-dd, at most yesterday (UTC): the day the date-taking tasks work on. Only with a task that takes a date.</summary>
        public string? Date { get; set; }
    }

    /// <summary>Body of POST global/delegated-admins.</summary>
    public class GrantDelegatedAdminRequest : IApiRequest
    {
        public string Upn { get; set; } = string.Empty;
        /// <summary>The MANAGED (target) tenant the UPN may read.</summary>
        public string TenantId { get; set; } = string.Empty;
        public string? Role { get; set; }
        /// <summary>The grantee's HOME Entra tenant id (optional). Omitted, it is the tenant Microsoft Entra names for the UPN's domain; stated, it must be that tenant unless the object id is stated too.</summary>
        public string? HomeTenantId { get; set; }
        /// <summary>The grantee's Entra object id (optional); without it the object id is pinned on their first sign-in, never taken from the sign-in history.</summary>
        public string? ObjectId { get; set; }
    }

    /// <summary>Body of PUT global/identity-bindings/{upn}: the home tenant (GUID, required) and object id (GUID, optional) a person is pinned to.</summary>
    public class IdentityBindingRequest : IApiRequest
    {
        public string? HomeTenantId { get; set; }
        public string? ObjectId { get; set; }
    }

    /// <summary>Body of POST tenants/{tenantId}/admins.</summary>
    public class AddTenantAdminRequest : IApiRequest
    {
        /// <summary>The person's UPN. Omit when adding an application (<see cref="ApplicationId"/>).</summary>
        public string? Upn { get; set; }
        /// <summary>
        /// The Entra application (client) id of a service principal in this tenant. Stored under the
        /// <c>app:&lt;client-id&gt;</c> member key; the role is fixed to Viewer.
        /// </summary>
        public string? ApplicationId { get; set; }
        public string? Role { get; set; }
        public bool CanManageBootstrapTokens { get; set; }
    }

    /// <summary>Body of PATCH tenants/{tenantId}/admins/{adminUpn}/permissions.</summary>
    public class UpdateMemberPermissionsRequest : IApiRequest
    {
        public string Role { get; set; } = string.Empty;
        public bool CanManageBootstrapTokens { get; set; }
    }

    /// <summary>Body of POST global/tenant-groups.</summary>
    public class CreateTenantGroupRequest : IApiRequest
    {
        public string Name { get; set; } = string.Empty;
    }

    /// <summary>Body of PATCH global/tenant-groups/{groupId} — only the fields to change; at least one is required.</summary>
    public class UpdateTenantGroupRequest : IApiRequest
    {
        /// <summary>New display name (Global Admin UI only).</summary>
        public string? Name { get; set; }
        /// <summary>The name managed customers see for this operator group; an empty string clears it back to "Platform support". Rejected on self-service groups.</summary>
        public string? CustomerLabel { get; set; }
    }

    /// <summary>Body of POST global/tenant-groups/{groupId}/tenants.</summary>
    public class AddGroupTenantRequest : IApiRequest
    {
        public string TenantId { get; set; } = string.Empty;
    }

    /// <summary>Body of POST global/tenant-groups/{groupId}/assignees.</summary>
    public class AssignGroupRequest : IApiRequest
    {
        public string Upn { get; set; } = string.Empty;
        public string? Role { get; set; }
        /// <summary>The assignee's HOME Entra tenant id (optional). Omitted, it is the tenant Microsoft Entra names for the UPN's domain; stated, it must be that tenant unless the object id is stated too.</summary>
        public string? HomeTenantId { get; set; }
        /// <summary>The assignee's Entra object id (optional); without it the object id is pinned on their first sign-in, never taken from the sign-in history.</summary>
        public string? ObjectId { get; set; }
    }

    /// <summary>Body of POST auth/global-admins.</summary>
    public class AddGlobalAdminRequest : IApiRequest
    {
        public string Upn { get; set; } = string.Empty;
        /// <summary>The platform role: <c>GlobalAdmin</c> or <c>GlobalReader</c>. Omitted ⇒ <c>GlobalReader</c> (least privilege); anything else is refused.</summary>
        public string? Role { get; set; }
        /// <summary>The grantee's home Entra tenant id (optional). Omitted, it is the tenant Microsoft Entra names for the UPN's domain; stated, it must be that tenant unless the object id is stated too.</summary>
        public string? HomeTenantId { get; set; }
        /// <summary>The grantee's Entra object id (optional); without it the object id is pinned on their first sign-in, never taken from the sign-in history.</summary>
        public string? ObjectId { get; set; }
    }

    /// <summary>Body of PATCH auth/global-admins/{upn}: the new platform role, <c>GlobalAdmin</c> or <c>GlobalReader</c>.</summary>
    public class UpdateGlobalAdminRoleRequest : IApiRequest
    {
        public string Role { get; set; } = string.Empty;
    }

    /// <summary>Body of POST devices/block (Global Admin).</summary>
    public class BlockDeviceRequest : IApiRequest
    {
        public string TenantId { get; set; } = string.Empty;
        public string SerialNumber { get; set; } = string.Empty;
        /// <summary>1..720 hours; defaults to 12 when omitted.</summary>
        public int? DurationHours { get; set; }
        public string? Reason { get; set; }
        /// <summary><c>Block</c> (default) or <c>Kill</c>, case-insensitive.</summary>
        public string? Action { get; set; }
        /// <summary>The session the block was raised from, when known — normalised by the endpoint.</summary>
        public string? BlockedSessionId { get; set; }
    }

    /// <summary>Body of POST versions/block (Global Admin).</summary>
    public class BlockVersionRequest : IApiRequest
    {
        public string VersionPattern { get; set; } = string.Empty;
        /// <summary><c>Block</c> (default) or <c>Kill</c>, case-insensitive.</summary>
        public string? Action { get; set; }
        public string? Reason { get; set; }
    }

    /// <summary>Body of PUT global/email-templates/{kind}: the override HTML to store.</summary>
    public class EmailTemplateRequest : IApiRequest
    {
        public string? Html { get; set; }
    }

    /// <summary>Body of POST global/email-templates/{kind}/test (optional; empty = the stored template to the default recipient).</summary>
    public class EmailTemplateTestSendRequest : IApiRequest
    {
        /// <summary>An unsaved draft to send instead of the effective template.</summary>
        public string? Html { get; set; }

        /// <summary>One plain address to send the test to instead of the caller's default test recipient.</summary>
        public string? ToEmail { get; set; }
    }

    /// <summary>Body of PUT preview/notification-email and POST preview/send-welcome-email/{tenantId}.</summary>
    public class SaveNotificationEmailRequest : IApiRequest
    {
        public string Email { get; set; } = string.Empty;
    }
}
