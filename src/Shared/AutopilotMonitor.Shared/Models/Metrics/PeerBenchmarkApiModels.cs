using System;
using System.Collections.Generic;

namespace AutopilotMonitor.Shared.Models
{
    /// <summary>
    /// Comparison groups of the peer benchmark. An enrollment is compared only with enrollments
    /// of the same group: the enrollment class, split by join type where both exist. A Cloud PC
    /// forms its own group before any class; a virtual machine belongs to no group.
    /// </summary>
    public static class PeerBenchmarkGroups
    {
        public const string UserDriven = "user_driven";
        public const string UserDrivenHybrid = "user_driven_hybrid";
        public const string PreProvisioning = "whiteglove";
        public const string PreProvisioningHybrid = "whiteglove_hybrid";
        /// <summary>Entra join only, so the join type does not split it.</summary>
        public const string SelfDeploying = "self_deploying";
        /// <summary>Entra join only, so the join type does not split it.</summary>
        public const string DevicePreparation = "device_preparation";
        public const string CloudPc = "cloud_pc";

        /// <summary>Every group, in the order the portal names them.</summary>
        public static readonly string[] All =
        {
            UserDriven, UserDrivenHybrid, PreProvisioning, PreProvisioningHybrid, SelfDeploying, DevicePreparation, CloudPc,
        };
    }

    /// <summary>Why a group the organization enrolls in has no comparison.</summary>
    public static class PeerBenchmarkNotComparedReasons
    {
        /// <summary>Fewer than 10 other organizations reach the group's minimum in its window.</summary>
        public const string TooFewOrganizations = "too_few_organizations";

        /// <summary>The group has enough organizations, but this organization is below the minimum itself.</summary>
        public const string TooFewOwn = "too_few_own";

        public static readonly string[] All = { TooFewOrganizations, TooFewOwn };
    }

    // Declaration order == wire order.

    /// <summary>
    /// Response of <c>GET metrics/peer-benchmark</c>: how the organization compares with the other
    /// organizations of each group it enrolls in. Computed once a day from per-organization figures;
    /// every value about other organizations combines at least 10 of them, and the organization
    /// itself is never part of its own comparison.
    /// </summary>
    public class PeerBenchmarkResponse : IApiResponse
    {
        public bool Success { get; set; }

        /// <summary>When the daily run computed this organization's comparison; absent before the first run.</summary>
        public DateTime? ComputedAtUtc { get; set; }

        /// <summary>The edition includes <see cref="PeerBenchmarkGroupResult.Details"/>; false means the details are absent on every group.</summary>
        public bool DetailsIncluded { get; set; }

        /// <summary>Compared groups, own succeeded enrollments descending; the first one is the default selection.</summary>
        public List<PeerBenchmarkGroupResult> Groups { get; set; } = new List<PeerBenchmarkGroupResult>();

        /// <summary>Groups the organization enrolled in within their window that have no comparison, with the reason.</summary>
        public List<PeerBenchmarkNotCompared> NotCompared { get; set; } = new List<PeerBenchmarkNotCompared>();

        /// <summary>The organization's virtual-machine enrollments of the last 60 days, which no group includes; 0 with <see cref="ViewOnly"/>.</summary>
        public int VirtualMachineEnrollments { get; set; }

        /// <summary>
        /// The organization is view only: its own figures include its virtual machines and every group covers the
        /// last 60 days with at least 10 succeeded enrollments, and it counts in no other organization's comparison.
        /// </summary>
        public bool ViewOnly { get; set; }

        /// <summary>
        /// The organization's data retention in days, 0 = never deleted; only with <see cref="PeerBenchmarkGroupResult.Months"/>.
        /// Its own month values are deleted with its data; the other organizations' values stay 12 months.
        /// </summary>
        public int? RetentionDays { get; set; }
    }

    /// <summary>One compared group: the organization next to the other organizations of the same group.</summary>
    public class PeerBenchmarkGroupResult
    {
        /// <summary>Group key (<see cref="PeerBenchmarkGroups"/>).</summary>
        public string Group { get; set; } = string.Empty;

        /// <summary>Fixed window of the group in days: 30 for Entra-joined user-driven and pre-provisioning, 60 for every other group.</summary>
        public int WindowDays { get; set; }

        /// <summary>Succeeded enrollments an organization needs in the window to take part: 20 with a 30-day window, 10 with a 60-day window.</summary>
        public int MinEnrollments { get; set; }

        public int OwnSucceeded { get; set; }
        public int OwnFailed { get; set; }

        /// <summary>
        /// Few organizations take part in this group so far, so the typical value can still shift as more join.
        /// How many is never sent: the count would tell how many organizations use the platform.
        /// </summary>
        public bool SmallGroup { get; set; }

        /// <summary>
        /// Median duration of succeeded enrollments in seconds, each without its wait for RealmJoin to begin;
        /// pre-provisioning without the pause between the technician and the user phase.
        /// </summary>
        public PeerBenchmarkMetric Duration { get; set; } = default!;

        /// <summary>Succeeded / (Succeeded + Failed) in percent; incomplete enrollments do not count.</summary>
        public PeerBenchmarkMetric SuccessRate { get; set; } = default!;

        /// <summary>
        /// Device journeys that finished on the first attempt, in percent. Absent when the organization
        /// has no finished journey in this group or fewer than 10 other organizations have one.
        /// </summary>
        public PeerBenchmarkMetric? FirstTimeRight { get; set; }

        /// <summary>
        /// The organization's own durations of succeeded enrollments in this group: seconds at 5, 10, …, 95 %
        /// (19 values), so a page can place one enrollment among the organization's own enrollments.
        /// </summary>
        public List<double> OwnDurationPercentiles { get; set; } = new List<double>();

        /// <summary>
        /// The organization's own median per time-attribution segment; its own data, so every edition gets it. The
        /// two RealmJoin segments come from its enrollments with RealmJoin and appear only when at least
        /// <see cref="MinEnrollments"/> of them had it.
        /// </summary>
        public List<PeerBenchmarkOwnSegment> OwnSegments { get; set; } = new List<PeerBenchmarkOwnSegment>();

        /// <summary>Segments, standouts and apps next to the other organizations; only with <see cref="PeerBenchmarkResponse.DetailsIncluded"/>.</summary>
        public PeerBenchmarkDetails? Details { get; set; }

        /// <summary>
        /// The comparison month by month, oldest first, at most 12 points: up to 11 finished months, each as it stood at its
        /// end, then the current month as it stands now (<see cref="PeerBenchmarkMonth.SoFar"/>). Only with
        /// <see cref="PeerBenchmarkResponse.DetailsIncluded"/>; never part of the stored comparison.
        /// </summary>
        public List<PeerBenchmarkMonth>? Months { get; set; }
    }

    /// <summary>
    /// One figure next to the same figure of the other organizations. Lower is better for durations,
    /// counts and the share with an OOBE update; higher is better for rates.
    /// </summary>
    public class PeerBenchmarkMetric
    {
        /// <summary>The organization's own value.</summary>
        public double Own { get; set; }

        /// <summary>Median of the other organizations' values: the typical organization.</summary>
        public double Typical { get; set; }

        /// <summary>25th percentile of the other organizations' values (one edge of the middle half).</summary>
        public double P25 { get; set; }

        /// <summary>75th percentile of the other organizations' values (the other edge of the middle half).</summary>
        public double P75 { get; set; }

        /// <summary>
        /// Share of the other organizations, 0–100, whose value the own value beats; ties count half. In steps of
        /// PeerBenchmarkRules.PositionStepPct percent when that is above 1, so the size of the group cannot be read
        /// back from the steps: exactly 0 and 100 stay, a share between them stays at least one step away from both.
        /// </summary>
        public double BetterThanPct { get; set; }
    }

    /// <summary>
    /// One group's comparison as it stood at the end of one month (UTC): the same windows, minimums and steps as the
    /// tiles, with the month's end as the day of the comparison. The other organizations' values are there whenever
    /// at least 10 of them are; the organization's own values only when it had enough enrollments of its own in the
    /// window and its data from then is still kept.
    /// </summary>
    public class PeerBenchmarkMonth
    {
        /// <summary>The month, "yyyy-MM" (UTC).</summary>
        public string Month { get; set; } = string.Empty;

        /// <summary>The current month as it stands now, with the values of the tiles; every other month is final.</summary>
        public bool SoFar { get; set; }

        /// <summary>The organization's succeeded enrollments in the group's window at the month's end; absent without own values.</summary>
        public int? OwnSucceeded { get; set; }

        /// <summary>Median duration of succeeded enrollments in seconds, each without its wait for RealmJoin to begin, as on the tile.</summary>
        public PeerBenchmarkTrendMetric Duration { get; set; } = default!;

        /// <summary>Succeeded / (Succeeded + Failed) in percent; incomplete enrollments do not count.</summary>
        public PeerBenchmarkTrendMetric SuccessRate { get; set; } = default!;

        /// <summary>
        /// Device journeys that finished on the first attempt, in percent. Absent when fewer than 10 other organizations
        /// have one; in the current month also when the organization has none, as on the tile.
        /// </summary>
        public PeerBenchmarkTrendMetric? FirstTimeRight { get; set; }
    }

    /// <summary>
    /// One figure of a month next to the same figure of the other organizations, in the units of
    /// <see cref="PeerBenchmarkMetric"/>. Lower is better for durations, higher for rates.
    /// </summary>
    public class PeerBenchmarkTrendMetric
    {
        /// <summary>
        /// The organization's own value; absent when it had too few enrollments of its own in the window or its data
        /// from that month is deleted.
        /// </summary>
        public double? Own { get; set; }

        /// <summary>Median of the other organizations' values: the typical organization.</summary>
        public double Typical { get; set; }

        /// <summary>25th percentile of the other organizations' values (one edge of the middle half).</summary>
        public double P25 { get; set; }

        /// <summary>75th percentile of the other organizations' values (the other edge of the middle half).</summary>
        public double P75 { get; set; }

        /// <summary>
        /// Share of the other organizations, 0–100, whose value the own value beats, in the steps of the tiles; absent
        /// with <see cref="Own"/>.
        /// </summary>
        public double? BetterThanPct { get; set; }
    }

    /// <summary>The organization's own median of one time-attribution segment.</summary>
    public class PeerBenchmarkOwnSegment
    {
        /// <summary>Segment key (<see cref="TimeAttributionSegments"/>).</summary>
        public string SegmentKey { get; set; } = string.Empty;

        public double MedianSeconds { get; set; }
    }

    /// <summary>Where the time differs and what stands out, next to the other organizations of the group.</summary>
    public class PeerBenchmarkDetails
    {
        /// <summary>
        /// Median seconds per segment; only segments with at least 10 other organizations. RealmJoin is compared only
        /// among organizations whose enrollments use it, the wait for RealmJoin never.
        /// </summary>
        public List<PeerBenchmarkSegmentComparison> Segments { get; set; } = new List<PeerBenchmarkSegmentComparison>();

        /// <summary>Median number of ESP-blocking apps per enrollment.</summary>
        public PeerBenchmarkMetric? BlockingAppsPerEnrollment { get; set; }

        /// <summary>Share of enrollments that installed a Windows quality update during OOBE, in percent.</summary>
        public PeerBenchmarkMetric? OsUpdateSharePct { get; set; }

        /// <summary>Apps that at least 10 other organizations install in this group, matched by normalized name.</summary>
        public List<PeerBenchmarkAppComparison> Apps { get; set; } = new List<PeerBenchmarkAppComparison>();
    }

    /// <summary>One time-attribution segment next to the other organizations.</summary>
    public class PeerBenchmarkSegmentComparison
    {
        /// <summary>Segment key (<see cref="TimeAttributionSegments"/>).</summary>
        public string SegmentKey { get; set; } = string.Empty;

        /// <summary>Median seconds in this segment per enrollment.</summary>
        public PeerBenchmarkMetric Duration { get; set; } = default!;
    }

    /// <summary>One app next to the organizations that install it.</summary>
    public class PeerBenchmarkAppComparison
    {
        /// <summary>The app's name as this organization's own enrollments report it.</summary>
        public string AppName { get; set; } = string.Empty;

        /// <summary>Median install time of the final attempt, seconds, next to the organizations that install the app.</summary>
        public PeerBenchmarkMetric InstallDuration { get; set; } = default!;
    }

    /// <summary>A group the organization enrolls in that has no comparison.</summary>
    public class PeerBenchmarkNotCompared
    {
        /// <summary>Group key (<see cref="PeerBenchmarkGroups"/>).</summary>
        public string Group { get; set; } = string.Empty;

        /// <summary>Reason (<see cref="PeerBenchmarkNotComparedReasons"/>); too few organizations wins when both apply.</summary>
        public string Reason { get; set; } = string.Empty;

        public int WindowDays { get; set; }
        public int MinEnrollments { get; set; }
        public int OwnSucceeded { get; set; }
    }
}
