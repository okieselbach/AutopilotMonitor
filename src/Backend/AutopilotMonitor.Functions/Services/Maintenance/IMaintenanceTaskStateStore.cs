using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace AutopilotMonitor.Functions.Services.Maintenance
{
    /// <summary>
    /// The last run of one maintenance task (D-460). <see cref="SettledPeriodStart"/> is the start of the cadence period
    /// its last success settled; the timer compares it with the current period, so a cadence changed in code still reads
    /// right. A run with a date never settles a period.
    /// </summary>
    public sealed record MaintenanceTaskStateRow(
        string Name,
        string LastRunId,
        string LastTriggeredBy,
        DateTimeOffset LastStartedAt,
        long LastDurationMs,
        string LastOutcome,
        string? LastSummary,
        string? LastError,
        DateTimeOffset? LastSucceededAt,
        DateTimeOffset? SettledPeriodStart,
        int ConsecutiveFailures);

    /// <summary>
    /// One run of the maintenance run as a whole: what was asked for, where it is now, and whether it finished. A run
    /// without <see cref="FinishedAt"/> while no run holds the lease was interrupted at <see cref="CurrentTask"/>.
    /// </summary>
    public sealed record MaintenanceRunStateRow(
        string RunId,
        string TriggeredBy,
        IReadOnlyList<string> Requested,
        DateTimeOffset StartedAt,
        string? CurrentTask,
        DateTimeOffset? FinishedAt);

    /// <summary>Where the maintenance runner keeps the state of its tasks and runs (table <c>MaintenanceTaskState</c>).</summary>
    public interface IMaintenanceTaskStateStore
    {
        /// <summary>The key of the latest run's row.</summary>
        const string LastRun = "last";

        /// <summary>The key of the latest requested run the lease turned away.</summary>
        const string LastSkipped = "lastSkipped";

        /// <summary>The state of every task that has run, by task name.</summary>
        Task<IReadOnlyDictionary<string, MaintenanceTaskStateRow>> GetTasksAsync();

        Task SaveTaskAsync(MaintenanceTaskStateRow row);

        /// <summary>Deletes the state of a task the catalog no longer has.</summary>
        Task DeleteTaskAsync(string name);

        /// <summary>The run row under <paramref name="key"/> (<see cref="LastRun"/> or <see cref="LastSkipped"/>), or null.</summary>
        Task<MaintenanceRunStateRow?> GetRunAsync(string key);

        Task SaveRunAsync(string key, MaintenanceRunStateRow row);
    }
}
