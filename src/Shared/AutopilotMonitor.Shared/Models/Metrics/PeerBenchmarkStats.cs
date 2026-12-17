using System;
using System.Collections.Generic;

namespace AutopilotMonitor.Shared.Models
{
    /// <summary>
    /// One organization's own peer benchmark figures (step A), one row per group in
    /// <c>PeerBenchmarkTenantStats</c>. The comparison of step B reads only these rows, never
    /// sessions of other tenants.
    /// </summary>
    public class PeerBenchmarkTenantStats
    {
        public string TenantId { get; set; } = string.Empty;
        public DateTime ComputedAtUtc { get; set; }

        /// <summary>Virtual-machine enrollments of the longest window, which no group includes; 0 under view-only rules, which count them in their group.</summary>
        public int VirtualMachineEnrollments { get; set; }

        /// <summary>
        /// Computed under view-only rules (<see cref="TenantConfiguration.PeerBenchmarkViewOnly"/>): virtual machines
        /// counted, every group with the 60-day window and the minimum of 10. Such figures are never compared for
        /// another organization, whatever the tenant's flag says later.
        /// </summary>
        public bool ViewOnly { get; set; }

        /// <summary>Every group with at least one enrollment in its window.</summary>
        public List<PeerBenchmarkGroupStats> Groups { get; set; } = new List<PeerBenchmarkGroupStats>();
    }

    /// <summary>One organization's figures in one group, over the group's window.</summary>
    public class PeerBenchmarkGroupStats
    {
        public string Group { get; set; } = string.Empty;
        public int Succeeded { get; set; }
        public int Failed { get; set; }

        /// <summary>Median duration of succeeded enrollments in seconds, each without its wait for RealmJoin to begin; null when none has a duration.</summary>
        public double? MedianDurationSeconds { get; set; }

        /// <summary>Durations of succeeded enrollments (as <see cref="MedianDurationSeconds"/> counts them) at 5, 10, …, 95 %; empty when none has a duration.</summary>
        public List<double> DurationPercentiles { get; set; } = new List<double>();

        /// <summary>Succeeded / (Succeeded + Failed) in percent; null without a finished enrollment.</summary>
        public double? SuccessRatePct { get; set; }

        public int CompletedJourneys { get; set; }

        /// <summary>Completed device journeys that needed one attempt, in percent; null without a completed journey.</summary>
        public double? FirstTimeRightPct { get; set; }

        /// <summary>
        /// Median seconds per time-attribution segment; empty below the detail minimum. The two RealmJoin segments come
        /// from the enrollments with RealmJoin and only when at least the group's minimum of enrollments had it.
        /// </summary>
        public Dictionary<string, double> SegmentMedians { get; set; } = new Dictionary<string, double>();

        /// <summary>Median ESP-blocking apps per enrollment; null below the detail minimum.</summary>
        public double? MedianBlockingApps { get; set; }

        /// <summary>Share of enrollments that installed a Windows update during OOBE; null below the detail minimum.</summary>
        public double? OsUpdateSharePct { get; set; }

        /// <summary>Apps installed often enough to compare, the most installed first.</summary>
        public List<PeerBenchmarkAppStats> Apps { get; set; } = new List<PeerBenchmarkAppStats>();
    }

    /// <summary>One app of one organization in one group.</summary>
    public class PeerBenchmarkAppStats
    {
        /// <summary>Install source and normalized name; organizations are compared by this key.</summary>
        public string Key { get; set; } = string.Empty;

        /// <summary>The name as this organization's enrollments report it.</summary>
        public string AppName { get; set; } = string.Empty;

        public int Installs { get; set; }
        public double MedianSeconds { get; set; }
    }

    /// <summary>
    /// One organization's comparison (step B), stored in <c>PeerBenchmarkResults</c> with the details
    /// of every edition; the route leaves them out where the edition does not include them.
    /// </summary>
    public class PeerBenchmarkTenantResult
    {
        public string TenantId { get; set; } = string.Empty;
        public DateTime ComputedAtUtc { get; set; }
        public int VirtualMachineEnrollments { get; set; }

        /// <summary>The comparison of figures computed under view-only rules (<see cref="PeerBenchmarkTenantStats.ViewOnly"/>).</summary>
        public bool ViewOnly { get; set; }

        public List<PeerBenchmarkGroupResult> Groups { get; set; } = new List<PeerBenchmarkGroupResult>();
        public List<PeerBenchmarkNotCompared> NotCompared { get; set; } = new List<PeerBenchmarkNotCompared>();

        /// <summary>
        /// Other organizations that reach each group's minimum, keyed by group (compared and not compared).
        /// Operator data: stored beside each group row and never part of the response, because the count
        /// would tell a customer how many organizations use the platform.
        /// </summary>
        public Dictionary<string, int> OtherOrganizations { get; set; } = new Dictionary<string, int>(StringComparer.Ordinal);
    }

    /// <summary>
    /// One organization's comparison in one group as it stood at the end of one finished month, stored in
    /// <c>PeerBenchmarkHistory</c> as two rows: the other organizations' side (typical value and middle half of each
    /// figure, kept 12 months) and, when the organization was compared that month, its own side (own value and position,
    /// deleted with the tenant's data). Leave-one-out like the live comparison: the organization is never one of the others.
    /// </summary>
    public class PeerBenchmarkMonthPoint
    {
        public string TenantId { get; set; } = string.Empty;
        public string Group { get; set; } = string.Empty;

        /// <summary>The month's end, the moment the comparison stood at: the first instant of the next month (UTC).</summary>
        public DateTime MonthEndUtc { get; set; }

        public DateTime ComputedAtUtc { get; set; }

        /// <summary>Other organizations behind the figures. Operator data, never part of a response.</summary>
        public int OtherOrganizations { get; set; }

        /// <summary>
        /// The own side was computed under view-only rules (<see cref="PeerBenchmarkTenantStats.ViewOnly"/>); false without
        /// an own side.
        /// </summary>
        public bool ViewOnly { get; set; }

        /// <summary>Succeeded enrollments of the organization in the window; null without an own side.</summary>
        public int? OwnSucceeded { get; set; }

        /// <summary>Failed enrollments of the organization in the window; null without an own side.</summary>
        public int? OwnFailed { get; set; }

        /// <summary>Own value and position are null without an own side; the other organizations' values are always set.</summary>
        public PeerBenchmarkTrendMetric Duration { get; set; } = default!;

        public PeerBenchmarkTrendMetric SuccessRate { get; set; } = default!;

        /// <summary>Null when fewer than 10 other organizations have a completed device journey in the group.</summary>
        public PeerBenchmarkTrendMetric? FirstTimeRight { get; set; }
    }

    /// <summary>
    /// The mark that a month is finished in <c>PeerBenchmarkHistory</c> (partition <c>global</c>): every organization of the
    /// month was computed and written. The counts are operator data.
    /// </summary>
    public class PeerBenchmarkMonthMarker
    {
        public DateTime MonthEndUtc { get; set; }
        public DateTime ComputedAtUtc { get; set; }

        /// <summary>Organizations with an enrollment in the month's longest window, each computed and written.</summary>
        public int Organizations { get; set; }

        /// <summary>Groups whose window lay wholly within the retained data, the only ones the month holds.</summary>
        public List<string> Groups { get; set; } = new List<string>();

        public int OthersRows { get; set; }
        public int OwnRows { get; set; }
    }
}
