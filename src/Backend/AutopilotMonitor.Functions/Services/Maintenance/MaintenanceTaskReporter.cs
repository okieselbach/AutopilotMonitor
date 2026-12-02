using System;
using System.Collections.Generic;
using System.Linq;

namespace AutopilotMonitor.Functions.Services.Maintenance
{
    /// <summary>
    /// What one maintenance task reports while it runs (D-460): the figures its summary names, the elements that failed,
    /// and why it did nothing. A failed element (one tenant, one table, one date) makes the task "partial" and leaves it
    /// due; the task itself goes on. A task that throws is "failed", which the runner records itself. Every catch block
    /// inside a task that swallows an error reports it here, so a run never calls a task successful that was not.
    /// </summary>
    public sealed class MaintenanceTaskReporter
    {
        private const int MaxFailureNotes = 3;
        private const int MaxNoteLength = 120;

        private readonly List<KeyValuePair<string, long>> _counts = new List<KeyValuePair<string, long>>();
        private readonly List<string> _failureNotes = new List<string>();

        /// <summary>How many elements failed.</summary>
        public int FailureCount { get; private set; }

        /// <summary>Why the task did nothing on purpose (a kill switch, nothing configured); null when it ran.</summary>
        public string? SkipReason { get; private set; }

        /// <summary>Adds a figure to the summary, e.g. ("removed", 4). The same label adds up.</summary>
        public void Count(string label, long value)
        {
            var index = _counts.FindIndex(pair => pair.Key == label);
            if (index < 0)
                _counts.Add(new KeyValuePair<string, long>(label, value));
            else
                _counts[index] = new KeyValuePair<string, long>(label, _counts[index].Value + value);
        }

        /// <summary>One element failed; the task goes on and ends "partial". Keep logging the error where it is caught.</summary>
        public void Fail(string element, Exception? exception = null)
        {
            FailureCount++;
            if (_failureNotes.Count < MaxFailureNotes)
                _failureNotes.Add(Clip(exception == null ? element : $"{element}: {exception.Message}"));
        }

        /// <summary>The task did nothing on purpose. It stays due, so it runs again when the reason is gone.</summary>
        public void Skip(string reason) => SkipReason ??= Clip(reason);

        /// <summary>
        /// The figures, then the failures, as one line: "removed 4, kept 2; 1 failed: tenant x: timeout". Null when the
        /// task reported nothing.
        /// </summary>
        public string? Summary
        {
            get
            {
                var parts = new List<string>();
                if (_counts.Count > 0)
                    parts.Add(string.Join(", ", _counts.Select(pair => $"{pair.Key} {pair.Value}")));
                if (FailureCount > 0)
                    parts.Add($"{FailureCount} failed: {string.Join("; ", _failureNotes)}{(FailureCount > _failureNotes.Count ? "; …" : string.Empty)}");
                if (SkipReason != null)
                    parts.Add(SkipReason);
                return parts.Count == 0 ? null : string.Join("; ", parts);
            }
        }

        private static string Clip(string text) => MaintenanceText.OneLine(text, MaxNoteLength);
    }
}
