using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Services.Maintenance
{
    /// <summary>
    /// What a request to <c>POST maintenance/trigger</c> asks for, checked against the catalog (D-460). No body or
    /// <c>all</c> means every task, the on-request ones included; otherwise the named tasks, in catalog order. A date is
    /// <c>yyyy-MM-dd</c>, at most yesterday (UTC), and only allowed when a selected task takes one.
    /// </summary>
    public sealed class MaintenanceRunSelection
    {
        private MaintenanceRunSelection(IReadOnlyList<string>? tasks, DateTime? targetDate, string? error, string? hint)
        {
            Tasks = tasks;
            TargetDate = targetDate;
            Error = error;
            Hint = hint;
        }

        /// <summary>The named tasks in catalog order; null = every task.</summary>
        public IReadOnlyList<string>? Tasks { get; }

        /// <summary>The day the date-taking tasks work on (UTC midnight); null = their usual day.</summary>
        public DateTime? TargetDate { get; }

        /// <summary>Why the request is refused (400); null when it is valid.</summary>
        public string? Error { get; }

        public string? Hint { get; }

        /// <summary>The tasks the run will do, in run order.</summary>
        public IReadOnlyList<string> Resolved => Tasks ?? MaintenanceTaskCatalog.Definitions.Select(d => d.Name).ToList();

        public static MaintenanceRunSelection Resolve(TriggerMaintenanceRequest? request, DateTimeOffset now)
        {
            if (request == null)
                return new MaintenanceRunSelection(null, null, null, null);

            var named = (request.Tasks ?? new List<string>()).Distinct(StringComparer.Ordinal).ToList();
            if (named.Count > 0 && request.All)
                return Refuse("Name tasks or set all, not both.");
            if (named.Count == 0 && !request.All)
                return Refuse("Name the tasks to run, or set all to run every task.", ValidTasksHint());
            var unknown = named.Where(name => MaintenanceTaskCatalog.Find(name) == null).ToList();
            if (unknown.Count > 0)
                return Refuse($"Unknown maintenance task: {string.Join(", ", unknown)}.", ValidTasksHint());

            var selected = request.All
                ? MaintenanceTaskCatalog.Definitions
                : MaintenanceTaskCatalog.Definitions.Where(d => named.Contains(d.Name)).ToList();
            var tasks = request.All ? null : selected.Select(d => d.Name).ToList();
            if (request.Date == null)
                return new MaintenanceRunSelection(tasks, null, null, null);

            if (!DateTime.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return Refuse("Invalid date. Use yyyy-MM-dd.");
            if (date >= now.UtcDateTime.Date)
                return Refuse("The date must be yesterday or earlier (UTC): the current day is still collecting data.");
            if (!selected.Any(d => d.AcceptsDate))
                return Refuse("None of the selected tasks takes a date.",
                    $"Tasks that take a date: {string.Join(", ", MaintenanceTaskCatalog.Definitions.Where(d => d.AcceptsDate).Select(d => d.Name))}.");
            return new MaintenanceRunSelection(tasks, DateTime.SpecifyKind(date, DateTimeKind.Utc), null, null);
        }

        private static MaintenanceRunSelection Refuse(string error, string? hint = null) => new MaintenanceRunSelection(null, null, error, hint);

        private static string ValidTasksHint() => $"Valid tasks: {string.Join(", ", MaintenanceTaskNames.All)}.";
    }
}
