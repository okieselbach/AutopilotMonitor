namespace AutopilotMonitor.Shared.Models
{
    /// <summary>
    /// The tasks of the platform maintenance run (D-460), in the order a run executes them. The names are the step names
    /// the run has always reported in <c>MaintenanceCompleted.stepsMs</c>. The backend catalog gives each one its group,
    /// cadence and body; the MCP server and the portal read this list instead of retyping it.
    /// </summary>
    public static class MaintenanceTaskNames
    {
        public const string EnsureTables = "ensureTables";
        public const string StalledSessions = "stalledSessions";
        public const string ExcessiveEvents = "excessiveEvents";
        public const string AggregateMetrics = "aggregateMetrics";
        public const string RuleRegressionRadar = "ruleRegressionRadar";
        public const string AppVersionRadar = "appVersionRadar";
        public const string TimeAttribution = "timeAttribution";
        public const string DeviceJourneys = "deviceJourneys";
        public const string VerdictCalibration = "verdictCalibration";
        public const string VerdictCalibrationRadar = "verdictCalibrationRadar";
        public const string PeerBenchmark = "peerBenchmark";
        public const string UsageData = "usageData";
        public const string DistressReports = "distressReports";
        public const string OpsEvents = "opsEvents";
        public const string UnboundedTables = "unboundedTables";
        public const string IdentityLeftovers = "identityLeftovers";
        public const string RenameEvidence = "renameEvidence";
        public const string AgentBlobStorage = "agentBlobStorage";
        public const string EmbeddedCertExpiry = "embeddedCertExpiry";
        public const string PoisonQueues = "poisonQueues";
        public const string AiClientRefusals = "aiClientRefusals";
        public const string PlatformStats = "platformStats";
        public const string PushRetention = "pushRetention";
        public const string EmailUpdates = "emailUpdates";
        public const string ChannelHealth = "channelHealth";
        public const string GraphAccessRecheck = "graphAccessRecheck";
        public const string TenantRegion = "tenantRegion";
        public const string OrphanSweep = "orphanSweep";
        public const string SignalRQuota = "signalRQuota";
        public const string SessionIndexBackfill = "sessionIndexBackfill";

        /// <summary>Every task, in run order.</summary>
        public static readonly string[] All =
        {
            EnsureTables, StalledSessions, ExcessiveEvents, AggregateMetrics, RuleRegressionRadar, AppVersionRadar,
            TimeAttribution, DeviceJourneys, VerdictCalibration, VerdictCalibrationRadar, PeerBenchmark, UsageData, DistressReports,
            OpsEvents, UnboundedTables, IdentityLeftovers, RenameEvidence, AgentBlobStorage, EmbeddedCertExpiry,
            PoisonQueues, AiClientRefusals, PlatformStats, PushRetention, EmailUpdates, ChannelHealth, GraphAccessRecheck,
            TenantRegion, OrphanSweep, SignalRQuota, SessionIndexBackfill,
        };
    }

    /// <summary>What a maintenance task works on (D-460); the portal groups its task list by these.</summary>
    public static class MaintenanceTaskGroups
    {
        public const string Platform = "platform";
        public const string Sessions = "sessions";
        public const string Aggregation = "aggregation";
        public const string Radars = "radars";
        public const string Analyses = "analyses";
        public const string Cleanup = "cleanup";
        public const string Identity = "identity";
        public const string Checks = "checks";
        public const string Integrations = "integrations";
        public const string Repair = "repair";

        public static readonly string[] All =
        {
            Platform, Sessions, Aggregation, Radars, Analyses, Cleanup, Identity, Checks, Integrations, Repair,
        };
    }

    /// <summary>
    /// How one run of a maintenance task ended (D-460). Only <see cref="Succeeded"/> settles a task's period; every other
    /// outcome leaves it due, so the next timer run tries again.
    /// </summary>
    public static class MaintenanceTaskOutcomes
    {
        /// <summary>Ran, and nothing it worked on failed.</summary>
        public const string Succeeded = "succeeded";

        /// <summary>Ran to the end, but some elements (a tenant, a table, a date) failed.</summary>
        public const string Partial = "partial";

        /// <summary>Did nothing on purpose: a kill switch, nothing configured, or a missing input.</summary>
        public const string Skipped = "skipped";

        /// <summary>Threw; the run went on with the next task.</summary>
        public const string Failed = "failed";

        /// <summary>Not started: the run ran out of time, lost its lease, or the host shut down.</summary>
        public const string Deferred = "deferred";

        public static readonly string[] All = { Succeeded, Partial, Skipped, Failed, Deferred };
    }
}
