using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AutopilotMonitor.Shared.Models;
using G = AutopilotMonitor.Shared.Models.MaintenanceTaskGroups;
using N = AutopilotMonitor.Shared.Models.MaintenanceTaskNames;

namespace AutopilotMonitor.Functions.Services.Maintenance
{
    /// <summary>
    /// Every task of the platform maintenance run, in run order (D-460). The 2-hour timer runs the tasks that are due
    /// (<see cref="MaintenanceCadence"/>); a requested run (portal, MCP) runs the ones asked for, in this same order.
    /// <para>
    /// Order matters where one task reads what another writes: <c>aggregateMetrics</c> before
    /// <c>ruleRegressionRadar</c>; <c>deviceJourneys</c> before <c>verdictCalibration</c> (it reads the merged device
    /// chains) before <c>verdictCalibrationRadar</c>. The two sweeps share a cadence for that reason.
    /// </para>
    /// <para>
    /// Cadences some text outside the code relies on: <c>graphAccessRecheck</c> every run (customer docs: "about every
    /// 2 hours"), <c>identityLeftovers</c> and <c>renameEvidence</c> every run (D-458), <c>pushRetention</c> every run
    /// (the <c>PushDeviceInventory</c> health marker), <c>emailUpdates</c> every run (the confirmation mail: "the request is
    /// deleted after 48 hours"), <c>platformStats</c> every run (the public figures move in
    /// two-hour steps), <c>ruleRegressionRadar</c> daily (the rules docs say "once a day"), <c>peerBenchmark</c> daily
    /// (the portal section says "Updated daily").
    /// </para>
    /// </summary>
    public static class MaintenanceTaskCatalog
    {
        /// <summary>The cadence of the analyses and the app-version radar: every 4 hours, clear of 00/12 (session deletion) and 04 (backup).</summary>
        public static readonly MaintenanceCadence EveryFourHours = MaintenanceCadence.Every(4, 2);

        /// <summary>The cadence of the daily tasks: once a day at 02:00 UTC, the first run on the new day's data.</summary>
        public static readonly MaintenanceCadence Daily = MaintenanceCadence.Daily(2);

        public static IReadOnlyList<MaintenanceTaskDefinition> Definitions { get; } = new[]
        {
            new MaintenanceTaskDefinition(N.EnsureTables, G.Platform,
                "Creates every table that is missing (startup only checks a schema sentinel).", Daily),
            new MaintenanceTaskDefinition(N.StalledSessions, G.Sessions,
                "Marks sessions that stopped reporting as timed out; the hourly session sweep does the same.", MaintenanceCadence.OnRequest),
            new MaintenanceTaskDefinition(N.ExcessiveEvents, G.Sessions,
                "Finds sessions with a runaway event count and applies the configured automatic action.", MaintenanceCadence.EveryRun),
            new MaintenanceTaskDefinition(N.AggregateMetrics, G.Aggregation,
                "Aggregates usage metrics and rule statistics into daily snapshots, catching up the last 7 days; with a date, redoes that day.",
                MaintenanceCadence.EveryRun, AcceptsDate: true),
            new MaintenanceTaskDefinition(N.RuleRegressionRadar, G.Radars,
                "Compares a day's rule hit rates with their baseline and notifies tenants about regressions.", Daily, AcceptsDate: true),
            new MaintenanceTaskDefinition(N.AppVersionRadar, G.Radars,
                "Finds app versions whose install duration regressed and notifies the affected tenants.", EveryFourHours),
            new MaintenanceTaskDefinition(N.TimeAttribution, G.Analyses,
                "Recomputes the time-attribution breakdowns and daily aggregates of the last 30 days; with a date, redoes that day.",
                EveryFourHours, UsesSweepWindow: true, AcceptsDate: true),
            new MaintenanceTaskDefinition(N.DeviceJourneys, G.Analyses,
                "Heals device-history chains and recomputes the first-time-right aggregates of the last 30 days.", EveryFourHours, UsesSweepWindow: true),
            new MaintenanceTaskDefinition(N.VerdictCalibration, G.Analyses,
                "Recomputes the verdict-calibration buckets of the last 30 days from the merged device chains.", EveryFourHours, UsesSweepWindow: true),
            new MaintenanceTaskDefinition(N.VerdictCalibrationRadar, G.Radars,
                "Compares a day's verdict calibration with its baseline and reports drift.", Daily, UsesSweepWindow: true, AcceptsDate: true),
            new MaintenanceTaskDefinition(N.PeerBenchmark, G.Analyses,
                "Recomputes every organization's peer benchmark figures of the last 60 days and its comparison with the others, and stores each finished month.",
                Daily),
            new MaintenanceTaskDefinition(N.UsageData, G.Cleanup,
                "Deletes usage logs and rule statistics past their retention.", MaintenanceCadence.EveryRun),
            new MaintenanceTaskDefinition(N.DistressReports, G.Cleanup,
                "Deletes distress reports past their retention.", MaintenanceCadence.EveryRun),
            new MaintenanceTaskDefinition(N.OpsEvents, G.Cleanup,
                "Deletes ops events past their retention.", MaintenanceCadence.EveryRun),
            new MaintenanceTaskDefinition(N.UnboundedTables, G.Cleanup,
                "Deletes rows past their retention in tables that have no cleanup of their own.", MaintenanceCadence.EveryRun),
            new MaintenanceTaskDefinition(N.IdentityLeftovers, G.Identity,
                "Removes identity bindings without a role and role rows without a binding.", MaintenanceCadence.EveryRun),
            new MaintenanceTaskDefinition(N.RenameEvidence, G.Identity,
                "Deletes UPN-change evidence whose role row is gone or was written since.", MaintenanceCadence.EveryRun),
            new MaintenanceTaskDefinition(N.AgentBlobStorage, G.Checks,
                "Checks that the agent download storage answers.", MaintenanceCadence.EveryRun),
            new MaintenanceTaskDefinition(N.EmbeddedCertExpiry, G.Checks,
                "Warns about expiring certificates in the embedded Intune certificate bundle.", Daily),
            new MaintenanceTaskDefinition(N.PoisonQueues, G.Checks,
                "Reports poison queues that hold messages.", MaintenanceCadence.EveryRun),
            new MaintenanceTaskDefinition(N.AiClientRefusals, G.Checks,
                "Reports AI clients the MCP sign-in turned away because their callback host is on no list.", MaintenanceCadence.EveryRun),
            new MaintenanceTaskDefinition(N.PlatformStats, G.Platform,
                "Rolls the per-tenant counters up into the public platform figures.", MaintenanceCadence.EveryRun),
            new MaintenanceTaskDefinition(N.PushRetention, G.Integrations,
                "Expires push pairings and devices past retention and pauses or resumes devices by their owner's sign-ins.",
                MaintenanceCadence.EveryRun),
            new MaintenanceTaskDefinition(N.EmailUpdates, G.Integrations,
                "Deletes e-mail update requests nobody confirmed within 48 hours and what ended subscriptions leave behind.",
                MaintenanceCadence.EveryRun),
            new MaintenanceTaskDefinition(N.ChannelHealth, G.Integrations,
                "Deletes the health rows of notification channels that no longer exist.", MaintenanceCadence.EveryRun),
            new MaintenanceTaskDefinition(N.GraphAccessRecheck, G.Integrations,
                "Asks Entra again about tenants with a suspected loss of Graph access.", MaintenanceCadence.EveryRun),
            new MaintenanceTaskDefinition(N.TenantRegion, G.Integrations,
                "Fills in the Entra region of tenants that have none.", MaintenanceCadence.EveryRun),
            new MaintenanceTaskDefinition(N.OrphanSweep, G.Repair,
                "Removes the rows of sessions whose session row is gone; the weekly deep check also merges duplicate event index rows. Own 4-hour timer.",
                MaintenanceCadence.OnRequest),
            new MaintenanceTaskDefinition(N.SignalRQuota, G.Checks,
                "Checks SignalR connections and messages against the plan quota; it also has its own hourly timer.", MaintenanceCadence.OnRequest),
            new MaintenanceTaskDefinition(N.SessionIndexBackfill, G.Repair,
                "Adds sessions that are missing from the session index (reads every session).", MaintenanceCadence.OnRequest),
        };

        /// <summary>The definition of <paramref name="name"/>, or null when no task has that name.</summary>
        public static MaintenanceTaskDefinition? Find(string? name) => Definitions.FirstOrDefault(d => d.Name == name);

        /// <summary>
        /// The catalog bound to the services that do the work. Every definition needs exactly one body; a missing or a
        /// surplus one throws when the container first builds the set (the first maintenance run or request), and
        /// <c>MaintenanceTaskCatalogTests</c> binds it in every build.
        /// </summary>
        public static MaintenanceTaskSet Bind(MaintenanceTaskServices s)
        {
            var bodies = new Dictionary<string, Func<MaintenanceTaskContext, Task>>(StringComparer.Ordinal)
            {
                [N.EnsureTables] = ctx => s.Maintenance.EnsureAllTablesAsync(ctx.Report),
                [N.StalledSessions] = ctx => s.Maintenance.MarkStalledSessionsAsTimedOutAsync(ctx.Report),
                [N.ExcessiveEvents] = ctx => s.Maintenance.DetectExcessiveEventSessionsAsync(ctx.Report),
                [N.AggregateMetrics] = ctx => ctx.TargetDate is { } date
                    ? s.Maintenance.AggregateMetricsForDateAsync(date, ctx.Report)
                    : s.Maintenance.AggregateMetricsWithCatchUpAsync(ctx.Report),
                [N.RuleRegressionRadar] = ctx => s.Maintenance.RunRuleRegressionRadarAsync(ctx.AnchorDay, ctx.Report),
                [N.AppVersionRadar] = ctx => s.Maintenance.RunAppVersionRegressionRadarAsync(ctx.Report),
                [N.TimeAttribution] = ctx => ctx.TargetDate is { } date
                    ? s.Maintenance.RecomputeTimeAttributionDayAsync(date, ctx.SweepWindow, ctx.Report)
                    : s.Maintenance.SweepTimeAttributionAsync(ctx.SweepWindow, ctx.Report),
                [N.DeviceJourneys] = ctx => s.Maintenance.SweepDeviceJourneysAsync(ctx.SweepWindow, ctx.Report),
                [N.VerdictCalibration] = ctx => s.Maintenance.SweepVerdictCalibrationAsync(ctx.SweepWindow, ctx.Report),
                [N.VerdictCalibrationRadar] = ctx => s.Maintenance.RunVerdictCalibrationRadarAsync(ctx.AnchorDay, ctx.SweepWindow, ctx.Report),
                [N.PeerBenchmark] = ctx => s.PeerBenchmark.RunAsync(ctx.Report, ctx.TriggeredBy, ctx.Stopping),
                [N.UsageData] = ctx => s.Maintenance.CleanupOldUsageDataAsync(ctx.Report),
                [N.DistressReports] = ctx => s.Maintenance.CleanupOldDistressReportsAsync(ctx.Report),
                [N.OpsEvents] = ctx => s.Maintenance.CleanupOldOpsEventsAsync(ctx.Report),
                [N.UnboundedTables] = ctx => s.Maintenance.CleanupUnboundedTablesAsync(ctx.Report),
                [N.IdentityLeftovers] = async ctx => ctx.Report.Count("removed", await s.IdentityBindings.RemoveLeftoversAsync(ctx.RunStartedAt)),
                [N.RenameEvidence] = async ctx => ctx.Report.Count("removed", await s.Renames.RemoveStaleEvidenceAsync()),
                [N.AgentBlobStorage] = ctx => s.Maintenance.CheckAgentBlobStorageAsync(ctx.Report),
                [N.EmbeddedCertExpiry] = ctx => s.Maintenance.CheckEmbeddedCertExpiryAsync(ctx.Report),
                [N.PoisonQueues] = ctx => s.Maintenance.CheckPoisonQueueBacklogAsync(ctx.Report, ctx.Stopping),
                [N.AiClientRefusals] = ctx => s.AiClientRefusals.RunAsync(ctx.Report),
                [N.PlatformStats] = ctx => s.Maintenance.RecomputePlatformStatsAsync(ctx.Report),
                [N.PushRetention] = ctx => s.Push.RunAsync(ctx.Report),
                [N.EmailUpdates] = ctx => s.EmailUpdates.RunAsync(ctx.Report),
                [N.ChannelHealth] = ctx => s.ChannelHealth.RunAsync(ctx.Report),
                [N.GraphAccessRecheck] = ctx => s.GraphAccessRecheck.RunAsync(ctx.Report),
                [N.TenantRegion] = ctx => s.TenantRegion.RunAsync(ctx.Report),
                [N.OrphanSweep] = ctx => RunOrphanSweepAsync(s.OrphanSweeper, ctx),
                [N.SignalRQuota] = ctx => s.Maintenance.CheckSignalRQuotaAsync(ctx.Report, ctx.Stopping),
                [N.SessionIndexBackfill] = async ctx =>
                {
                    var (indexed, failed) = await s.MaintenanceRepository.BackfillSessionIndexAsync();
                    ctx.Report.Count("added", indexed);
                    if (failed > 0)
                        ctx.Report.Fail($"{failed} index entries could not be written");
                },
            };

            var surplus = bodies.Keys.Where(name => Find(name) == null).ToList();
            var missing = Definitions.Where(d => !bodies.ContainsKey(d.Name)).Select(d => d.Name).ToList();
            if (surplus.Count > 0 || missing.Count > 0)
                throw new InvalidOperationException(
                    $"Maintenance catalog out of step: no body for [{string.Join(", ", missing)}], no definition for [{string.Join(", ", surplus)}].");

            return new MaintenanceTaskSet(
                Definitions.Select(d => new MaintenanceTask(d, bodies[d.Name])).ToList(),
                lastDay => s.Maintenance.LoadSweepWindowSessionsAsync(lastDay));
        }

        /// <summary>
        /// The sweep reports into the task itself (its counts, a held sweep lease as a skip); a sweep that failed as a whole
        /// fails the task.
        /// </summary>
        private static async Task RunOrphanSweepAsync(OrphanSessionSweeper sweeper, MaintenanceTaskContext ctx)
        {
            if (await sweeper.RunAsync(ctx.TriggeredBy, ctx.Stopping, ctx.Report) == OrphanSweepOutcome.Failed)
                throw new InvalidOperationException("The orphan sweep failed; its OrphanSweepFailed ops event has the error.");
        }
    }
}
