using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services.EmailUpdates;
using AutopilotMonitor.Functions.Services.Notifications;
using AutopilotMonitor.Functions.Services.PrincipalRename;
using AutopilotMonitor.Functions.Services.Push;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Services.Maintenance
{
    /// <summary>
    /// One task of the maintenance run as the catalog defines it (D-460): its name (<see cref="MaintenanceTaskNames"/>),
    /// its group (<see cref="MaintenanceTaskGroups"/>), a sentence for the portal and the MCP, and when the timer runs it.
    /// <see cref="UsesSweepWindow"/> asks the runner for the shared window of recent sessions; <see cref="AcceptsDate"/>
    /// marks the tasks a requested run may point at another day.
    /// </summary>
    public sealed record MaintenanceTaskDefinition(
        string Name,
        string Group,
        string Description,
        MaintenanceCadence Cadence,
        bool UsesSweepWindow = false,
        bool AcceptsDate = false);

    /// <summary>A catalog task bound to the code that does it.</summary>
    public sealed record MaintenanceTask(MaintenanceTaskDefinition Definition, Func<MaintenanceTaskContext, Task> Body)
    {
        public string Name => Definition.Name;
    }

    /// <summary>
    /// The bound catalog: every task in run order, and the loader of the shared session window the sweeps read.
    /// <see cref="LoadSweepWindow"/> takes the window's last day (UTC date) and throws when the window cannot be read.
    /// </summary>
    public sealed record MaintenanceTaskSet(
        IReadOnlyList<MaintenanceTask> Tasks,
        Func<DateTime, Task<List<SessionSummary>>> LoadSweepWindow);

    /// <summary>What a task body gets from the runner for one run.</summary>
    public sealed class MaintenanceTaskContext
    {
        private readonly IReadOnlyList<SessionSummary>? _sweepWindow;

        public MaintenanceTaskContext(
            string triggeredBy,
            DateTimeOffset runStartedAt,
            DateTime? targetDate,
            MaintenanceTaskReporter report,
            IReadOnlyList<SessionSummary>? sweepWindow,
            CancellationToken stopping)
        {
            TriggeredBy = triggeredBy;
            RunStartedAt = runStartedAt;
            TargetDate = targetDate;
            Report = report;
            _sweepWindow = sweepWindow;
            Stopping = stopping;
        }

        public string TriggeredBy { get; }

        /// <summary>When the run started; every task of a run counts its period from this instant.</summary>
        public DateTimeOffset RunStartedAt { get; }

        /// <summary>The day a requested run points the date-taking tasks at; null for "the usual day".</summary>
        public DateTime? TargetDate { get; }

        /// <summary>The day the date-taking tasks work on: the requested date, else the day before the run (UTC).</summary>
        public DateTime AnchorDay => TargetDate ?? RunStartedAt.UtcDateTime.Date.AddDays(-1);

        public MaintenanceTaskReporter Report { get; }

        /// <summary>Signalled when the run lost its lease or the host is shutting down.</summary>
        public CancellationToken Stopping { get; }

        /// <summary>The shared window of recent sessions; only for a task that declares <see cref="MaintenanceTaskDefinition.UsesSweepWindow"/>.</summary>
        public IReadOnlyList<SessionSummary> SweepWindow
            => _sweepWindow ?? throw new InvalidOperationException("Only a task that declares UsesSweepWindow gets the sweep window.");
    }

    /// <summary>The services whose methods the catalog binds as task bodies; one singleton, resolved by DI.</summary>
    public sealed record MaintenanceTaskServices(
        MaintenanceService Maintenance,
        IMaintenanceRepository MaintenanceRepository,
        PushMaintenanceService Push,
        EmailUpdatesMaintenance EmailUpdates,
        NotificationChannelHealthMaintenance ChannelHealth,
        GraphAccessRecheckMaintenance GraphAccessRecheck,
        TenantRegionMaintenance TenantRegion,
        OrphanSessionSweeper OrphanSweeper,
        AdminIdentityBindingService IdentityBindings,
        IPrincipalRenameService Renames,
        AiClientRefusalMaintenance AiClientRefusals,
        PeerBenchmarkMaintenance PeerBenchmark);
}
