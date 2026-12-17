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
}
