using System;

namespace AutopilotMonitor.Functions.Helpers
{
    /// <summary>
    /// Lifetimes of the rows derived from sessions and of the audit trail. Tenant rows follow the
    /// tenant's effective retention and are pruned per tenant by <c>SessionRetentionFanoutService</c>;
    /// the fixed values here bound that from outside: the audit floor, the ceiling no tenant row
    /// outlives (retention 0, a tenant the fanout did not reach), and the lifetimes of platform rows
    /// that belong to no tenant. Route caps over these tables refer to the same constants.
    /// </summary>
    public static class DataLifetimes
    {
        /// <summary>Ceiling for every tenant row: the Pro retention cap, the longest window any route reads.</summary>
        public const int TenantRowCeilingDays = 365;

        /// <summary>
        /// A tenant's audit trail is kept at least this long, whatever its retention; the platform partition
        /// (<c>Constants.AuditGlobalTenantId</c>) and legacy rows without an event time keep exactly this.
        /// </summary>
        public const int AuditLogFloorDays = 180;

        /// <summary>Platform ("global") first-time-right rows: as far back as the Global Admin route reads.</summary>
        public const int GlobalDeviceJourneyDays = TenantRowCeilingDays;

        /// <summary>Platform ("global") rule stats and the legacy layout until its cutover.</summary>
        public const int GlobalRuleStatsDays = 90;

        /// <summary>Time-attribution rows: the route reads only the newest 30-day window.</summary>
        public const int TimeAttributionDays = 180;

        /// <summary>
        /// Finished months of the peer benchmark (<c>PeerBenchmarkHistory</c>), counted from the month's end: up to 12 months,
        /// of which the route shows the newest 11 next to the current month, so the day count never has to meet calendar
        /// months exactly. The other organizations' rows and the month markers keep exactly this; a tenant's own rows
        /// follow its retention below it.
        /// </summary>
        public const int PeerBenchmarkHistoryDays = TenantRowCeilingDays;

        /// <summary>Verdict-calibration rows (Global Admin only).</summary>
        public const int VerdictCalibrationDays = 180;

        /// <summary>Daily usage-metrics snapshots.</summary>
        public const int UsageMetricsDays = 180;

        /// <summary>
        /// Critical-table backups (<c>critical-table-backups</c>): a run older than this is deleted by the
        /// daily backup timer, unless it is one of the <see cref="MinRetainedBackups"/> newest complete runs.
        /// The trust pages state this period.
        /// </summary>
        public const int CriticalTableBackupDays = 90;

        /// <summary>
        /// The newest complete backups survive the age limit, so a backup outage longer than
        /// <see cref="CriticalTableBackupDays"/> never deletes the last good state.
        /// </summary>
        public const int MinRetainedBackups = 7;

        /// <summary>
        /// Configuration snapshots taken before a write (<c>ConfigurationBackups</c>): at most
        /// <c>Constants.ConfigBackupKeepCount</c> per partition and none older than this. A snapshot holds
        /// the replaced secrets (webhook addresses, SAS URL), so the limit takes the newest one too.
        /// </summary>
        public const int ConfigBackupDays = 90;

        /// <summary>
        /// Custom rules an offboarded tenant left in the offboarding archive: kept for a return, then deleted.
        /// They never feed the community pool. The trust pages and the Terms state this period.
        /// </summary>
        public const int OffboardedCustomRulesDays = 90;

        /// <summary>
        /// A tenant's audit trail: its effective retention, never below the floor nor above the ceiling;
        /// 0 (never delete) keeps it to the ceiling.
        /// </summary>
        public static int TenantAuditDays(int effectiveRetentionDays)
            => effectiveRetentionDays <= 0
                ? TenantRowCeilingDays
                : Math.Clamp(effectiveRetentionDays, AuditLogFloorDays, TenantRowCeilingDays);
    }
}
