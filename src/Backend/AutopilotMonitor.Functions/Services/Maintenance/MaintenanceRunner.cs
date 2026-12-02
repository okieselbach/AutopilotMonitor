using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services.Maintenance
{
    /// <summary>A requested maintenance run (portal, MCP): the named tasks, or every task when <see cref="Tasks"/> is null.</summary>
    public sealed record RequestedMaintenanceRun(string RunId, string TriggeredBy, IReadOnlyList<string>? Tasks, DateTime? TargetDate);

    /// <summary>
    /// Runs the maintenance catalog (D-460). The 2-hour timer calls <see cref="RunScheduledAsync"/> and gets the tasks
    /// that are due; a request calls <see cref="RunRequestedAsync"/> and gets the tasks it names. Both run under the
    /// maintenance lease (<see cref="MaintenanceRunGate"/>), in catalog order, and neither throws: a fault outside the
    /// tasks is reported as <c>MaintenanceFailed</c>.
    /// <list type="bullet">
    /// <item>Every task is timed and isolated: one that throws is "failed" and the run goes on; its reporter makes it
    /// "partial" or "skipped". Only "succeeded" settles a task's cadence period. A task fails or ends partial three
    /// runs in a row → the report is an Error.</item>
    /// <item>Only the tasks that accept a date see it (<see cref="MaintenanceTaskDefinition.AcceptsDate"/>); every
    /// other task of a dated run works on its usual day. A dated run leaves a task's cadence bookkeeping (settled
    /// period, last success, failure streak) as it was.</item>
    /// <item>The state of a task is written right after it ran, the run row before each task: an interrupted run shows
    /// where it stopped, and the next timer run picks up whatever is still due. A state that could not be read is not
    /// overwritten, and a task that already ran under the run id (a redelivered request) does not run again.</item>
    /// <item>Between tasks the run stops when its time budget is spent, it lost its lease, or the host shuts down; the
    /// rest is "deferred", and so is a task the stop signal interrupted.</item>
    /// <item>The shared window of recent sessions is read once per run (once per day for a dated run), by the first
    /// task that needs it, and timed as <see cref="SweepWindowStep"/>. When it cannot be read, its tasks fail.</item>
    /// </list>
    /// </summary>
    public sealed class MaintenanceRunner
    {
        public const string TimerTrigger = "Timer";
        public const string SweepWindowStep = "sweepWindow";

        /// <summary>What <c>MaintenanceStarted</c>/<c>Completed</c> name as requested for a timer run.</summary>
        public const string RequestedDue = "due";

        /// <summary>What they name as requested for a run of every task.</summary>
        public const string RequestedAll = "all";

        internal static readonly TimeSpan Budget = TimeSpan.FromMinutes(45);
        internal static readonly TimeSpan ScheduledLongRunThreshold = TimeSpan.FromMinutes(10);
        internal static readonly TimeSpan RequestedLongRunThreshold = TimeSpan.FromMinutes(30);

        /// <summary>A task that failed (or ended partial) this often in a row turns the run's report into an Error.</summary>
        internal const int EscalateAfterConsecutiveFailures = 3;

        internal const int MaxSummaryLength = 512;
        internal const int MaxErrorLength = 1024;

        private readonly MaintenanceTaskSet _catalog;
        private readonly IMaintenanceTaskStateStore _state;
        private readonly MaintenanceRunGate _gate;
        private readonly OpsEventService _ops;
        private readonly TimeProvider _time;
        private readonly ILogger<MaintenanceRunner> _logger;

        public MaintenanceRunner(
            MaintenanceTaskSet catalog,
            IMaintenanceTaskStateStore state,
            MaintenanceRunGate gate,
            OpsEventService ops,
            ILogger<MaintenanceRunner> logger,
            TimeProvider? time = null)
        {
            _catalog = catalog;
            _state = state;
            _gate = gate;
            _ops = ops;
            _logger = logger;
            _time = time ?? TimeProvider.System;
        }

        /// <summary>The timer's run: every task that is due.</summary>
        public Task RunScheduledAsync(CancellationToken shutdown)
            => RunAsync(new RunSpec(Guid.NewGuid().ToString("N"), TimerTrigger, new[] { RequestedDue }, Scheduled: true, Tasks: null, TargetDate: null),
                shutdown);

        /// <summary>A requested run: the named tasks, or every task. A run the lease turns away is kept as the last skipped request.</summary>
        public Task RunRequestedAsync(RequestedMaintenanceRun request, CancellationToken shutdown)
            => RunAsync(new RunSpec(request.RunId, request.TriggeredBy, request.Tasks?.ToArray() ?? new[] { RequestedAll }, Scheduled: false,
                request.Tasks, request.TargetDate), shutdown);

        private async Task RunAsync(RunSpec spec, CancellationToken shutdown)
        {
            try
            {
                var ran = await _gate.RunExclusiveAsync(spec.TriggeredBy, spec.RunId, spec.RequestedLabel,
                    leaseLost => RunTasksAsync(spec, leaseLost, shutdown)).ConfigureAwait(false);

                // The request's message is gone either way (D-255); keeping it lets the portal and the MCP say "skipped,
                // run it again". A timer run that was turned away needs nothing: the next one picks up what is due.
                if (!ran && !spec.Scheduled)
                    await TrySaveRunAsync(IMaintenanceTaskStateStore.LastSkipped, new MaintenanceRunStateRow(
                        spec.RunId, spec.TriggeredBy, spec.RequestedLabel, _time.GetUtcNow(), CurrentTask: null, FinishedAt: null)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Tasks are isolated one by one; reaching here is a fault of the lease or of the runner itself.
                _logger.LogError(ex, "Maintenance run {RunId} failed outside its tasks", spec.RunId);
                await _ops.RecordMaintenanceFailedAsync(ex.Message, spec.TriggeredBy, spec.RunId).ConfigureAwait(false);
            }
        }

        private async Task RunTasksAsync(RunSpec spec, CancellationToken leaseLost, CancellationToken shutdown)
        {
            // Wall-clock through the TimeProvider: the budget is minutes long, and tests move the clock.
            var runStart = _time.GetUtcNow();
            TimeSpan Elapsed() => _time.GetUtcNow() - runStart;
            using var stopping = CancellationTokenSource.CreateLinkedTokenSource(leaseLost, shutdown);
            var (states, stateReadable) = await LoadStatesAsync(spec.RunId).ConfigureAwait(false);

            var notDue = new List<string>();
            var outcome = new RunOutcome();
            var selected = spec.Scheduled
                ? SelectDue(states, runStart, notDue)
                : SelectRequested(spec, states, outcome.Skipped, notDue);

            var run = new MaintenanceRunStateRow(spec.RunId, spec.TriggeredBy, spec.RequestedLabel, runStart, CurrentTask: null, FinishedAt: null);
            var timer = new MaintenanceStepTimer();
            var windows = new SweepWindows(_catalog.LoadSweepWindow, timer, _logger);

            foreach (var task in selected)
            {
                if (stopping.IsCancellationRequested || Elapsed() > Budget)
                {
                    outcome.Deferred.Add(task.Name);
                    continue;
                }

                await TrySaveRunAsync(IMaintenanceTaskStateStore.LastRun, run with { CurrentTask = task.Name }).ConfigureAwait(false);
                states.TryGetValue(task.Name, out var previous);
                var row = await RunTaskAsync(task, previous, spec, runStart, windows, timer, stopping.Token).ConfigureAwait(false);
                if (row == null)
                {
                    outcome.Deferred.Add(task.Name);
                    continue;
                }
                outcome.Add(row);
                // Unreadable state means the previous rows are unknown: writing this run's rows would wipe their history.
                if (stateReadable)
                    await TrySaveTaskAsync(row).ConfigureAwait(false);
            }

            await TrySaveRunAsync(IMaintenanceTaskStateStore.LastRun, run with { FinishedAt = _time.GetUtcNow() }).ConfigureAwait(false);
            if (spec.Scheduled && stateReadable)
                await PruneAsync(states).ConfigureAwait(false);

            var elapsed = Elapsed();
            var durationMs = (int)elapsed.TotalMilliseconds;
            await _ops.RecordMaintenanceCompletedAsync(new MaintenanceRunReport(
                spec.RunId, spec.TriggeredBy, spec.RequestedLabel, durationMs, timer.Steps, timer.MemoryReport(),
                outcome.Failed, outcome.Partial, outcome.Skipped, outcome.Deferred, notDue,
                outcome.Escalated, StateUnreadable: !stateReadable)).ConfigureAwait(false);

            var threshold = spec.Scheduled ? ScheduledLongRunThreshold : RequestedLongRunThreshold;
            if (elapsed > threshold)
                await _ops.RecordMaintenanceLongRunningAsync(durationMs, (int)threshold.TotalMinutes, spec.TriggeredBy, spec.RunId).ConfigureAwait(false);
        }

        /// <summary>
        /// One task and the state row it leaves; null when the run's stop signal (lost lease, host shutdown) interrupted
        /// it, which makes it "deferred" like a task the run never started.
        /// </summary>
        private async Task<MaintenanceTaskStateRow?> RunTaskAsync(MaintenanceTask task, MaintenanceTaskStateRow? previous, RunSpec spec,
            DateTimeOffset runStart, SweepWindows windows, MaintenanceStepTimer timer, CancellationToken stopping)
        {
            var started = _time.GetUtcNow();
            var report = new MaintenanceTaskReporter();
            var targetDate = task.Definition.AcceptsDate ? spec.TargetDate : null;
            string outcome;
            string? error = null;
            try
            {
                IReadOnlyList<SessionSummary>? sessions = null;
                if (task.Definition.UsesSweepWindow)
                {
                    // An unreadable window fails its tasks: an empty one would let them succeed without having looked.
                    var lastDay = targetDate ?? runStart.UtcDateTime.Date;
                    sessions = await windows.GetAsync(lastDay, dated: targetDate != null).ConfigureAwait(false)
                        ?? throw new InvalidOperationException($"The sweep window could not be read: {windows.Error(lastDay)}");
                }

                var context = new MaintenanceTaskContext(spec.TriggeredBy, runStart, targetDate, report, sessions, stopping);
                await timer.RunAsync(task.Name, () => task.Body(context)).ConfigureAwait(false);

                outcome = report.SkipReason != null ? MaintenanceTaskOutcomes.Skipped
                    : report.FailureCount > 0 ? MaintenanceTaskOutcomes.Partial
                    : MaintenanceTaskOutcomes.Succeeded;
            }
            catch (Exception ex) when (stopping.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Maintenance task {Task} was interrupted by the run's stop signal (run {RunId})", task.Name, spec.RunId);
                return null;
            }
            catch (Exception ex)
            {
                outcome = MaintenanceTaskOutcomes.Failed;
                error = ex.Message;
                _logger.LogError(ex, "Maintenance task {Task} failed (run {RunId})", task.Name, spec.RunId);
            }

            // A dated run redoes one day by hand; it says nothing about the task's own cadence, so it leaves the settled
            // period, the success time and the failure streak as they were.
            var dated = targetDate != null;
            var succeeded = outcome == MaintenanceTaskOutcomes.Succeeded;
            var failedOrPartial = outcome == MaintenanceTaskOutcomes.Failed || outcome == MaintenanceTaskOutcomes.Partial;
            var previousFailures = previous?.ConsecutiveFailures ?? 0;
            var failures = dated ? previousFailures : failedOrPartial ? previousFailures + 1 : succeeded ? 0 : previousFailures;
            var settled = succeeded && !dated
                ? task.Definition.Cadence.PeriodStart(runStart) ?? previous?.SettledPeriodStart
                : previous?.SettledPeriodStart;

            return new MaintenanceTaskStateRow(
                task.Name, spec.RunId, spec.TriggeredBy, started, (long)(_time.GetUtcNow() - started).TotalMilliseconds, outcome,
                Clip(report.Summary, MaxSummaryLength), Clip(error, MaxErrorLength),
                succeeded && !dated ? _time.GetUtcNow() : previous?.LastSucceededAt,
                settled, failures);
        }

        private List<MaintenanceTask> SelectDue(IReadOnlyDictionary<string, MaintenanceTaskStateRow> states, DateTimeOffset runStart, List<string> notDue)
        {
            var due = new List<MaintenanceTask>();
            foreach (var task in _catalog.Tasks.Where(t => t.Definition.Cadence.Scheduled))
            {
                states.TryGetValue(task.Name, out var state);
                if (task.Definition.Cadence.IsDue(state?.SettledPeriodStart, runStart))
                    due.Add(task);
                else
                    notDue.Add(task.Name);
            }
            return due;
        }

        /// <summary>
        /// The named tasks (or all) in catalog order. A name the catalog does not have (a request from another version) is
        /// "skipped". A task whose row already carries this run id ran in an earlier delivery of the same request (the
        /// host redelivers a message whose run it lost) and is not run twice: it counts as not due.
        /// </summary>
        private List<MaintenanceTask> SelectRequested(RunSpec spec, IReadOnlyDictionary<string, MaintenanceTaskStateRow> states,
            List<string> skipped, List<string> notDue)
        {
            var wanted = spec.Tasks == null ? null : new HashSet<string>(spec.Tasks, StringComparer.Ordinal);
            if (wanted != null)
            {
                var unknown = wanted.Where(name => _catalog.Tasks.All(t => t.Name != name)).OrderBy(name => name, StringComparer.Ordinal).ToList();
                if (unknown.Count > 0)
                {
                    _logger.LogWarning("Maintenance request names tasks the catalog does not have: {Tasks}", string.Join(", ", unknown));
                    skipped.AddRange(unknown);
                }
            }

            var selected = new List<MaintenanceTask>();
            foreach (var task in _catalog.Tasks.Where(t => wanted == null || wanted.Contains(t.Name)))
            {
                if (states.TryGetValue(task.Name, out var state) && state.LastRunId == spec.RunId)
                    notDue.Add(task.Name);
                else
                    selected.Add(task);
            }
            return selected;
        }

        /// <summary>
        /// Unreadable state fails open: every scheduled task counts as due, which costs one full run, and the report
        /// says so (Warning).
        /// </summary>
        private async Task<(IReadOnlyDictionary<string, MaintenanceTaskStateRow> States, bool Readable)> LoadStatesAsync(string runId)
        {
            try
            {
                return (await _state.GetTasksAsync().ConfigureAwait(false), true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Maintenance run {RunId}: the task state could not be read; every scheduled task counts as due", runId);
                return (new Dictionary<string, MaintenanceTaskStateRow>(StringComparer.Ordinal), false);
            }
        }

        /// <summary>The state of tasks the catalog no longer has.</summary>
        private async Task PruneAsync(IReadOnlyDictionary<string, MaintenanceTaskStateRow> states)
        {
            foreach (var name in states.Keys.Where(name => _catalog.Tasks.All(t => t.Name != name)).ToList())
            {
                try
                {
                    await _state.DeleteTaskAsync(name).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Maintenance: the state of the retired task {Task} could not be deleted", name);
                }
            }
        }

        // A state write that fails must not fail the run: the task ran, and the worst outcome is that it runs again.
        private async Task TrySaveTaskAsync(MaintenanceTaskStateRow row)
        {
            try
            {
                await _state.SaveTaskAsync(row).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Maintenance: the state of task {Task} could not be written", row.Name);
            }
        }

        private async Task TrySaveRunAsync(string key, MaintenanceRunStateRow row)
        {
            try
            {
                await _state.SaveRunAsync(key, row).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Maintenance: the run row {Key} of run {RunId} could not be written", key, row.RunId);
            }
        }

        private static string? Clip(string? text, int max) => text == null ? null : MaintenanceText.OneLine(text, max);

        /// <param name="RequestedLabel">What the run's events name as requested: the task names, <see cref="RequestedAll"/> or <see cref="RequestedDue"/>.</param>
        private sealed record RunSpec(string RunId, string TriggeredBy, IReadOnlyList<string> RequestedLabel, bool Scheduled,
            IReadOnlyList<string>? Tasks, DateTime? TargetDate);

        /// <summary>The shared session windows of one run, by their last day: each read at most once, by the first task that needs it.</summary>
        private sealed class SweepWindows
        {
            private readonly Func<DateTime, Task<List<SessionSummary>>> _load;
            private readonly MaintenanceStepTimer _timer;
            private readonly ILogger _logger;
            private readonly Dictionary<DateTime, (IReadOnlyList<SessionSummary>? Sessions, string? Error)> _read = new();

            public SweepWindows(Func<DateTime, Task<List<SessionSummary>>> load, MaintenanceStepTimer timer, ILogger logger)
            {
                _load = load;
                _timer = timer;
                _logger = logger;
            }

            /// <summary>The window ending with <paramref name="lastDay"/>, or null when it could not be read.</summary>
            public async Task<IReadOnlyList<SessionSummary>?> GetAsync(DateTime lastDay, bool dated)
            {
                if (_read.TryGetValue(lastDay, out var read))
                    return read.Sessions;
                // A dated run's window gets a step of its own, so it never overwrites the time of the usual one.
                var step = dated ? string.Create(CultureInfo.InvariantCulture, $"{SweepWindowStep}:{lastDay:yyyy-MM-dd}") : SweepWindowStep;
                try
                {
                    read = (await _timer.RunAsync<List<SessionSummary>>(step, () => _load(lastDay)).ConfigureAwait(false), null);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Maintenance: the sweep window ending {LastDay:yyyy-MM-dd} could not be read", lastDay);
                    read = (null, ex.Message);
                }
                _read[lastDay] = read;
                return read.Sessions;
            }

            public string? Error(DateTime lastDay) => _read.TryGetValue(lastDay, out var read) ? read.Error : null;
        }

        /// <summary>The outcomes the run's report names.</summary>
        private sealed class RunOutcome
        {
            public List<KeyValuePair<string, string>> Failed { get; } = new List<KeyValuePair<string, string>>();
            public List<string> Partial { get; } = new List<string>();
            public List<string> Skipped { get; } = new List<string>();
            public List<string> Deferred { get; } = new List<string>();
            public bool Escalated { get; private set; }

            public void Add(MaintenanceTaskStateRow row)
            {
                if (row.LastOutcome == MaintenanceTaskOutcomes.Failed)
                    Failed.Add(new KeyValuePair<string, string>(row.Name, row.LastError ?? string.Empty));
                else if (row.LastOutcome == MaintenanceTaskOutcomes.Partial)
                    Partial.Add(row.Name);
                else if (row.LastOutcome == MaintenanceTaskOutcomes.Skipped)
                    Skipped.Add(row.Name);
                // Only a task that failed again escalates: a skipped run (a kill switch) keeps the streak, not the alarm.
                Escalated |= (row.LastOutcome == MaintenanceTaskOutcomes.Failed || row.LastOutcome == MaintenanceTaskOutcomes.Partial)
                    && row.ConsecutiveFailures >= EscalateAfterConsecutiveFailures;
            }
        }
    }
}
