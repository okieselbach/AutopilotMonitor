using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Services.Maintenance
{
    /// <summary>
    /// What one maintenance run reports on <c>MaintenanceCompleted</c> (D-460). The event names every task that did not
    /// succeed; summaries and full errors stay in the task state (<see cref="IMaintenanceTaskStateStore"/>).
    /// </summary>
    public sealed record MaintenanceRunReport(
        string RunId,
        string TriggeredBy,
        IReadOnlyList<string> Requested,
        int DurationMs,
        IReadOnlyDictionary<string, long> StepsMs,
        MaintenanceMemoryReport Memory,
        IReadOnlyList<KeyValuePair<string, string>> Failed,
        IReadOnlyList<string> Partial,
        IReadOnlyList<string> Skipped,
        IReadOnlyList<string> Deferred,
        IReadOnlyList<string> NotDue,
        bool Escalated,
        bool StateUnreadable)
    {
        /// <summary>The OpsEvents table cuts Details at 4,096 characters, which would leave broken JSON; this keeps a margin.</summary>
        internal const int MaxDetailsLength = 4000;

        internal const int MaxFailedListed = 8;
        internal const int MaxRequestedListed = 10;
        internal const int MaxFailureMessageLength = 120;
        private const int ShortFailureMessageLength = 40;

        /// <summary>Info for a clean run; Warning when a task failed or ended partial, or the state was unreadable; Error after a task failed three runs in a row.</summary>
        public string Severity => Escalated ? OpsEventSeverity.Error
            : Failed.Count > 0 || Partial.Count > 0 || StateUnreadable ? OpsEventSeverity.Warning
            : OpsEventSeverity.Info;

        /// <summary>The event's message: duration and trigger, then whatever did not succeed.</summary>
        public string Headline()
        {
            var notes = new List<string>();
            if (Failed.Count > 0)
                notes.Add($"failed: {Names(Failed.Select(f => f.Key))}");
            if (Partial.Count > 0)
                notes.Add($"partial: {Names(Partial)}");
            if (Skipped.Count > 0)
                notes.Add($"skipped: {Names(Skipped)}");
            if (Deferred.Count > 0)
                notes.Add($"deferred: {Deferred.Count}");
            if (StateUnreadable)
                notes.Add("task state unreadable");
            var headline = $"Maintenance completed in {DurationMs}ms (triggered by {TriggeredBy})";
            return notes.Count == 0 ? headline : $"{headline} — {string.Join("; ", notes)}";
        }

        /// <summary>
        /// The event's details. A run of every task with many failures could outgrow the table's cap, so fields are shed
        /// in a fixed order until the serialized details fit (the memory per step first, the step times last), and
        /// <c>trimmed</c> says so. Ids, the selection and every outcome list are never shed.
        /// </summary>
        public Dictionary<string, object?> ToDetails()
        {
            var failedMessages = Failed.Take(MaxFailedListed).ToList();
            var details = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["durationMs"] = DurationMs,
                ["runId"] = RunId,
                ["requested"] = Requested.Take(MaxRequestedListed).ToList(),
                ["requestedCount"] = Requested.Count,
                ["stepsMs"] = StepsMs,
                ["stepsPeakMb"] = Memory.StepsPeakMb,
                ["stepsAllocMb"] = Memory.StepsAllocMb,
                ["gcHeapLimitMb"] = Memory.GcHeapLimitMb,
                ["gcHighLoadMb"] = Memory.GcHighLoadMb,
                ["failed"] = FailedMap(failedMessages, MaxFailureMessageLength),
                ["failedCount"] = Failed.Count,
                ["partial"] = Partial,
                ["skipped"] = Skipped,
                ["deferred"] = Deferred,
                ["notDue"] = NotDue,
            };
            if (Escalated)
                details["escalated"] = true;
            if (StateUnreadable)
                details["stateUnreadable"] = true;

            var shedders = new Action<Dictionary<string, object?>>[]
            {
                d => d.Remove("stepsAllocMb"),
                d => d.Remove("stepsPeakMb"),
                d => d["failed"] = FailedMap(failedMessages, ShortFailureMessageLength),
                d => d["failed"] = FailedMap(failedMessages, 0),
                d => d.Remove("stepsMs"),
            };
            foreach (var shed in shedders)
            {
                if (JsonSerializer.Serialize(details).Length <= MaxDetailsLength)
                    break;
                shed(details);
                details["trimmed"] = true;
            }
            return details;
        }

        private static string Names(IEnumerable<string> names)
        {
            var list = names.ToList();
            return list.Count <= 5 ? string.Join(", ", list) : $"{string.Join(", ", list.Take(5))} and {list.Count - 5} more";
        }

        private static Dictionary<string, string> FailedMap(IEnumerable<KeyValuePair<string, string>> failed, int maxMessageLength)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in failed)
                map[entry.Key] = maxMessageLength == 0 ? string.Empty : MaintenanceText.OneLine(entry.Value, maxMessageLength);
            return map;
        }
    }
}
