using System.Text;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Services;

namespace AutopilotMonitor.Functions.Helpers;

/// <summary>
/// I/O-free core of the peer benchmark. Step A (<see cref="ComputeTenantStats"/>) turns one
/// organization's sessions into its own figures per group; step B (<see cref="ComputeResults"/>)
/// compares each organization with the figures of the others, and <see cref="ComputeMonthPoints"/>
/// does the same for a finished month from figures computed as of its end. Step B never sees a
/// session: what leaves an organization is its per-group figure set, and every figure about others
/// combines at least <see cref="PeerBenchmarkRules.MinOtherOrganizations"/> of them, the organization
/// itself never among them.
/// </summary>
public static class PeerBenchmarkCalculator
{
    /// <summary>Enrollments (or installs, for an app) behind one organization's detail figure.</summary>
    internal const int MinDetailSamples = 5;

    /// <summary>Apps kept per organization and group, the most installed first; bounds the stored row.</summary>
    internal const int MaxStoredApps = 80;

    /// <summary>Apps in one comparison, the ones that take longest compared with the others first.</summary>
    internal const int MaxComparedApps = 20;

    /// <summary>Longest app name kept; longer names are cut, which bounds the stored row.</summary>
    internal const int MaxAppNameLength = 120;

    private static readonly int[] OwnPercentiles =
        { 5, 10, 15, 20, 25, 30, 35, 40, 45, 50, 55, 60, 65, 70, 75, 80, 85, 90, 95 };

    /// <summary>The partition of a breakdown: the nine segments plus the unattributed remainder.</summary>
    private static readonly string[] SegmentKeys =
    {
        TimeAttributionSegments.DevicePrep, TimeAttributionSegments.EspApps, TimeAttributionSegments.OsUpdate,
        TimeAttributionSegments.AwaitingSignIn, TimeAttributionSegments.IdentityHello, TimeAttributionSegments.UserEsp,
        TimeAttributionSegments.WaitingForRealmJoin, TimeAttributionSegments.RealmJoin,
        TimeAttributionSegments.DesktopHandoff, TimeAttributionSegments.Unattributed,
    };

    /// <summary>
    /// Segments only an organization with RealmJoin gets (D-512): their medians come from its enrollments with
    /// RealmJoin, once at least the group's minimum of enrollments had it, so RealmJoin is compared only among
    /// organizations that use it. The wait for RealmJoin is never compared.
    /// </summary>
    private static bool IsRealmJoinSegment(string key)
        => key == TimeAttributionSegments.RealmJoin || key == TimeAttributionSegments.WaitingForRealmJoin;

    // ── Step A: one organization ──

    /// <summary>
    /// One organization's figures per group as of <paramref name="nowUtc"/>. <paramref name="sessions"/> are its
    /// sessions of the longest window; each group counts those of its own window, and nothing that started at or after
    /// <paramref name="nowUtc"/> counts, so a past moment (a month's end) gets the figures it had then. Detail figures
    /// (segments, blocking apps, the OOBE update share, apps) come from succeeded enrollments only. Under view-only rules
    /// (<paramref name="viewOnly"/>) virtual machines count in their class and every group uses the long window;
    /// the figures carry the marker that keeps them out of every other organization's comparison.
    /// </summary>
    public static PeerBenchmarkTenantStats ComputeTenantStats(
        string tenantId,
        IReadOnlyList<SessionSummary> sessions,
        IReadOnlyList<SessionTimeBreakdown> breakdowns,
        IReadOnlyList<AppInstallSummary> appInstalls,
        IReadOnlyList<DeviceHistory> deviceHistories,
        DateTime nowUtc,
        bool viewOnly = false)
    {
        var stats = new PeerBenchmarkTenantStats { TenantId = tenantId, ComputedAtUtc = nowUtc, ViewOnly = viewOnly };
        var longStart = nowUtc.AddDays(-PeerBenchmarkRules.LongWindowDays);
        var groupOfSession = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var inWindow = new Dictionary<string, List<SessionSummary>>(StringComparer.Ordinal);

        foreach (var session in sessions)
        {
            if (session.StartedAt < longStart || session.StartedAt >= nowUtc) continue;
            var group = PeerBenchmarkRules.GroupOf(session, viewOnly);
            if (group == null)
            {
                stats.VirtualMachineEnrollments++;
                continue;
            }
            groupOfSession[session.SessionId] = group;
            if (session.StartedAt < WindowStart(group, nowUtc, viewOnly)) continue;
            if (!inWindow.TryGetValue(group, out var list))
                inWindow[group] = list = new List<SessionSummary>();
            list.Add(session);
        }

        var breakdownBySession = new Dictionary<string, SessionTimeBreakdown>(StringComparer.OrdinalIgnoreCase);
        foreach (var breakdown in breakdowns)
            breakdownBySession[breakdown.SessionId] = breakdown;

        var appsBySession = appInstalls
            .Where(a => !a.AppIdCollision && MetricsMath.IsInstalled(a) && MetricsMath.HasMeasuredDuration(a))
            .GroupBy(a => a.SessionId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var journeys = CompletedJourneysByGroup(deviceHistories, groupOfSession, nowUtc, viewOnly);

        foreach (var group in PeerBenchmarkGroups.All)
        {
            if (!inWindow.TryGetValue(group, out var groupSessions)) continue;
            journeys.TryGetValue(group, out var journeyCounts);
            stats.Groups.Add(ComputeGroupStats(group, groupSessions, breakdownBySession, appsBySession, journeyCounts, viewOnly));
        }

        return stats;
    }

    private static DateTime WindowStart(string group, DateTime nowUtc, bool viewOnly) => nowUtc.AddDays(-PeerBenchmarkRules.WindowDaysOf(group, viewOnly));

    /// <summary>
    /// Completed device journeys per group: a journey belongs to the group of the session that completed
    /// it and counts when that session started inside the group's window. Attempts that started at or after
    /// <paramref name="nowUtc"/> are not part of the chain yet: as of a month's end a later success completes nothing.
    /// </summary>
    private static Dictionary<string, (int Completed, int FirstTime)> CompletedJourneysByGroup(
        IReadOnlyList<DeviceHistory> histories, IReadOnlyDictionary<string, string> groupOfSession, DateTime nowUtc, bool viewOnly)
    {
        var counts = new Dictionary<string, (int Completed, int FirstTime)>(StringComparer.Ordinal);
        foreach (var history in histories)
        {
            foreach (var journey in DeviceJourneyCalculator.GroupJourneys(history.Chain.Where(r => r.StartedAt < nowUtc).ToList()))
            {
                var completing = journey.CompletingRef;
                if (completing == null || !groupOfSession.TryGetValue(completing.SessionId, out var group)) continue;
                if (completing.StartedAt < WindowStart(group, nowUtc, viewOnly)) continue;
                counts.TryGetValue(group, out var current);
                counts[group] = (current.Completed + 1, current.FirstTime + (journey.Attempts.Count == 1 ? 1 : 0));
            }
        }
        return counts;
    }

    private static PeerBenchmarkGroupStats ComputeGroupStats(
        string group,
        List<SessionSummary> sessions,
        IReadOnlyDictionary<string, SessionTimeBreakdown> breakdownBySession,
        IReadOnlyDictionary<string, List<AppInstallSummary>> appsBySession,
        (int Completed, int FirstTime) journeys,
        bool viewOnly)
    {
        var succeeded = sessions.Where(s => s.Status == SessionStatus.Succeeded).ToList();
        var failed = sessions.Count(s => s.Status == SessionStatus.Failed);
        var durations = Sorted(succeeded
            .Select(s => ComparedDurationSeconds(s, breakdownBySession))
            .Where(seconds => seconds > 0)
            .Select(seconds => (double)seconds));

        var stats = new PeerBenchmarkGroupStats
        {
            Group = group,
            Succeeded = succeeded.Count,
            Failed = failed,
            MedianDurationSeconds = durations.Count > 0 ? MetricsMath.InterpolatedPercentile(durations, 50) : null,
            DurationPercentiles = durations.Count > 0
                ? OwnPercentiles.Select(p => MetricsMath.InterpolatedPercentile(durations, p)).ToList()
                : new List<double>(),
            SuccessRatePct = succeeded.Count + failed > 0 ? Round(100.0 * succeeded.Count / (succeeded.Count + failed)) : null,
            CompletedJourneys = journeys.Completed,
            FirstTimeRightPct = journeys.Completed > 0 ? Round(100.0 * journeys.FirstTime / journeys.Completed) : null,
        };

        // Breakdowns of the current definition whose durations are fit for fleet statistics.
        var clean = succeeded
            .Select(s => breakdownBySession.TryGetValue(s.SessionId, out var b) ? b : null)
            .Where(b => b != null
                && b.AttributionVersion == TimeAttributionCalculator.CurrentVersion
                && !TimeAttributionFlagQuality.ExcludesFromFleetStats(b.QualityFlags))
            .Select(b => b!)
            .ToList();

        if (clean.Count >= MinDetailSamples)
        {
            var totals = clean.Select(b => (Breakdown: b, Totals: b.GetSegmentTotals())).ToList();
            var withRealmJoin = totals.Where(t => t.Breakdown.RealmJoin != null).ToList();
            var realmJoinUsed = withRealmJoin.Count >= PeerBenchmarkRules.MinEnrollmentsOf(group, viewOnly);
            foreach (var key in SegmentKeys)
            {
                var realmJoinSegment = IsRealmJoinSegment(key);
                if (realmJoinSegment && !realmJoinUsed) continue;
                var values = Sorted((realmJoinSegment ? withRealmJoin : totals).Select(t => (double)(key == TimeAttributionSegments.Unattributed
                    ? t.Breakdown.UnattributedSeconds
                    : t.Totals.TryGetValue(key, out var seconds) ? seconds : 0)));
                stats.SegmentMedians[key] = MetricsMath.InterpolatedPercentile(values, 50);
            }

            var withInstalledUpdate = clean.Count(b => b.OsUpdates.Any(u => u.Outcome == OsUpdateOutcomes.Installed));
            stats.OsUpdateSharePct = Round(100.0 * withInstalledUpdate / clean.Count);
        }

        // An unknown blocking set says nothing about the number of blocking apps.
        var blockingCounts = Sorted(clean
            .Where(b => (b.QualityFlags & TimeAttributionFlags.BlockingSetUnknown) == 0)
            .Select(b => (double)b.BlockingAppCount));
        if (blockingCounts.Count >= MinDetailSamples)
            stats.MedianBlockingApps = MetricsMath.InterpolatedPercentile(blockingCounts, 50);

        stats.Apps = succeeded
            .SelectMany(s => appsBySession.TryGetValue(s.SessionId, out var apps) ? apps : Enumerable.Empty<AppInstallSummary>())
            .GroupBy(AppKey, StringComparer.Ordinal)
            .Where(g => g.Count() >= MinDetailSamples)
            .Select(g => new PeerBenchmarkAppStats
            {
                Key = g.Key,
                AppName = Truncate(g.GroupBy(a => a.AppName.Trim(), StringComparer.Ordinal)
                    .OrderByDescending(n => n.Count()).ThenBy(n => n.Key, StringComparer.Ordinal).First().Key),
                Installs = g.Count(),
                MedianSeconds = MetricsMath.InterpolatedPercentile(Sorted(g.Select(a => (double)a.DurationSeconds)), 50),
            })
            .OrderByDescending(a => a.Installs).ThenBy(a => a.Key, StringComparer.Ordinal)
            .Take(MaxStoredApps)
            .ToList();

        return stats;
    }

    /// <summary>A succeeded enrollment's duration as the comparison counts it: without its wait for RealmJoin to begin (D-512); 0 without a duration.</summary>
    private static int ComparedDurationSeconds(SessionSummary session, IReadOnlyDictionary<string, SessionTimeBreakdown> breakdownBySession)
    {
        if (session.DurationSeconds is not > 0) return 0;
        var waiting = breakdownBySession.TryGetValue(session.SessionId, out var breakdown)
            ? breakdown.Segments.Where(s => s.SegmentKey == TimeAttributionSegments.WaitingForRealmJoin).Sum(s => s.Seconds)
            : 0;
        return session.DurationSeconds.Value - waiting;
    }

    /// <summary>Install source and the name lowercased with its whitespace collapsed, so organizations that name an app alike meet.</summary>
    internal static string AppKey(AppInstallSummary app)
    {
        var name = new StringBuilder();
        foreach (var part in app.AppName.Trim().ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (name.Length > 0) name.Append(' ');
            name.Append(part);
        }
        return AppInstallSources.Normalize(app.Source) + "|" + Truncate(name.ToString());
    }

    private static string Truncate(string value) => value.Length <= MaxAppNameLength ? value : value.Substring(0, MaxAppNameLength);

    // ── Step B: the comparison ──

    /// <summary>
    /// The comparison of every organization in <paramref name="allStats"/> that is not excluded. An
    /// excluded organization gets no result and contributes to no other one. A view-only organization gets
    /// its result under the rules its figures were computed with and contributes to no other one — neither
    /// while <paramref name="viewOnlyTenantIds"/> names it nor while its stored figures carry the view-only
    /// marker, whatever its flag says now (its own figures may have failed after the flag changed).
    /// </summary>
    public static List<PeerBenchmarkTenantResult> ComputeResults(
        IReadOnlyList<PeerBenchmarkTenantStats> allStats, IReadOnlySet<string> excludedTenantIds,
        IReadOnlySet<string> viewOnlyTenantIds, DateTime nowUtc)
    {
        var participants = allStats.Where(s => !excludedTenantIds.Contains(s.TenantId)).ToList();
        var eligible = Eligible(participants, viewOnlyTenantIds);

        var results = new List<PeerBenchmarkTenantResult>();
        foreach (var tenant in participants)
        {
            var result = new PeerBenchmarkTenantResult
            {
                TenantId = tenant.TenantId,
                ComputedAtUtc = nowUtc,
                VirtualMachineEnrollments = tenant.VirtualMachineEnrollments,
                ViewOnly = tenant.ViewOnly,
            };

            foreach (var own in tenant.Groups)
            {
                var others = OthersOf(eligible, own.Group, tenant.TenantId);

                result.OtherOrganizations[own.Group] = others.Count;
                var minEnrollments = PeerBenchmarkRules.MinEnrollmentsOf(own.Group, tenant.ViewOnly);
                string? reason = others.Count < PeerBenchmarkRules.MinOtherOrganizations
                    ? PeerBenchmarkNotComparedReasons.TooFewOrganizations
                    : own.Succeeded < minEnrollments || own.MedianDurationSeconds == null
                        ? PeerBenchmarkNotComparedReasons.TooFewOwn
                        : null;

                if (reason != null)
                {
                    result.NotCompared.Add(new PeerBenchmarkNotCompared
                    {
                        Group = own.Group,
                        Reason = reason,
                        WindowDays = PeerBenchmarkRules.WindowDaysOf(own.Group, tenant.ViewOnly),
                        MinEnrollments = minEnrollments,
                        OwnSucceeded = own.Succeeded,
                    });
                    continue;
                }

                result.Groups.Add(Compare(own, others, tenant.ViewOnly));
            }

            result.Groups = result.Groups
                .OrderByDescending(g => g.OwnSucceeded).ThenBy(g => Array.IndexOf(PeerBenchmarkGroups.All, g.Group))
                .ToList();
            result.NotCompared = result.NotCompared
                .OrderBy(n => Array.IndexOf(PeerBenchmarkGroups.All, n.Group))
                .ToList();
            results.Add(result);
        }

        return results;
    }

    /// <summary>
    /// Every organization's comparison as it stood at <paramref name="monthEndUtc"/>, from figures computed as of that
    /// moment (<see cref="ComputeTenantStats"/> with the month's end as now), under the rules of
    /// <see cref="ComputeResults"/>: the same groups, minimums, exclusions, view-only rules and leave-one-out. An
    /// organization gets a point in each group it enrolled in whenever at least
    /// <see cref="PeerBenchmarkRules.MinOtherOrganizations"/> others reach the group's minimum, and the point's own side
    /// when it reaches the minimum itself. A window that starts before <paramref name="coverageStartUtc"/> may have lost
    /// sessions to retention: such a group gets no point, and such an own side stays empty.
    /// </summary>
    public static List<PeerBenchmarkMonthPoint> ComputeMonthPoints(
        IReadOnlyList<PeerBenchmarkTenantStats> allStats, IReadOnlySet<string> excludedTenantIds,
        IReadOnlySet<string> viewOnlyTenantIds, DateTime monthEndUtc, DateTime coverageStartUtc, DateTime computedAtUtc)
    {
        var participants = allStats.Where(s => !excludedTenantIds.Contains(s.TenantId)).ToList();
        var eligible = Eligible(participants, viewOnlyTenantIds);

        var points = new List<PeerBenchmarkMonthPoint>();
        foreach (var tenant in participants)
        {
            foreach (var own in tenant.Groups)
            {
                if (!WindowCovered(own.Group, viewOnly: false, monthEndUtc, coverageStartUtc)) continue;
                var others = OthersOf(eligible, own.Group, tenant.TenantId);
                if (others.Count < PeerBenchmarkRules.MinOtherOrganizations) continue;

                var compared = own.Succeeded >= PeerBenchmarkRules.MinEnrollmentsOf(own.Group, tenant.ViewOnly)
                    && own.MedianDurationSeconds != null
                    && WindowCovered(own.Group, tenant.ViewOnly, monthEndUtc, coverageStartUtc);
                points.Add(new PeerBenchmarkMonthPoint
                {
                    TenantId = tenant.TenantId,
                    Group = own.Group,
                    MonthEndUtc = monthEndUtc,
                    ComputedAtUtc = computedAtUtc,
                    OtherOrganizations = others.Count,
                    ViewOnly = compared && tenant.ViewOnly,
                    OwnSucceeded = compared ? own.Succeeded : null,
                    OwnFailed = compared ? own.Failed : null,
                    Duration = TrendMetric(compared ? own.MedianDurationSeconds : null,
                        others.Select(o => o.MedianDurationSeconds!.Value), lowerIsBetter: true)!,
                    SuccessRate = TrendMetric(compared ? own.SuccessRatePct : null,
                        others.Select(o => o.SuccessRatePct!.Value), lowerIsBetter: false)!,
                    FirstTimeRight = TrendMetric(compared ? own.FirstTimeRightPct : null,
                        others.Where(o => o.FirstTimeRightPct != null).Select(o => o.FirstTimeRightPct!.Value), lowerIsBetter: false),
                });
            }
        }

        return points;
    }

    /// <summary>The groups a month can hold: those whose window, for the organizations compared with, lies wholly after <paramref name="coverageStartUtc"/>.</summary>
    internal static List<string> CoveredGroups(DateTime monthEndUtc, DateTime coverageStartUtc)
        => PeerBenchmarkGroups.All.Where(g => WindowCovered(g, viewOnly: false, monthEndUtc, coverageStartUtc)).ToList();

    private static bool WindowCovered(string group, bool viewOnly, DateTime monthEndUtc, DateTime coverageStartUtc)
        => WindowStart(group, monthEndUtc, viewOnly) >= coverageStartUtc;

    /// <summary>Per group, every organization that reaches the group's minimum and has a duration; never a view-only one.</summary>
    private static Dictionary<string, List<(string TenantId, PeerBenchmarkGroupStats Stats)>> Eligible(
        IEnumerable<PeerBenchmarkTenantStats> participants, IReadOnlySet<string> viewOnlyTenantIds)
    {
        var eligible = new Dictionary<string, List<(string TenantId, PeerBenchmarkGroupStats Stats)>>(StringComparer.Ordinal);
        foreach (var tenant in participants)
        {
            if (tenant.ViewOnly || viewOnlyTenantIds.Contains(tenant.TenantId)) continue;
            foreach (var group in tenant.Groups)
            {
                if (group.Succeeded < PeerBenchmarkRules.MinEnrollmentsOf(group.Group) || group.MedianDurationSeconds == null) continue;
                if (!eligible.TryGetValue(group.Group, out var list))
                    eligible[group.Group] = list = new List<(string, PeerBenchmarkGroupStats)>();
                list.Add((tenant.TenantId, group));
            }
        }
        return eligible;
    }

    /// <summary>The eligible organizations of the group without <paramref name="tenantId"/> itself.</summary>
    private static List<PeerBenchmarkGroupStats> OthersOf(
        IReadOnlyDictionary<string, List<(string TenantId, PeerBenchmarkGroupStats Stats)>> eligible, string group, string tenantId)
        => eligible.TryGetValue(group, out var candidates)
            ? candidates.Where(c => !string.Equals(c.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)).Select(c => c.Stats).ToList()
            : new List<PeerBenchmarkGroupStats>();

    private static PeerBenchmarkGroupResult Compare(PeerBenchmarkGroupStats own, List<PeerBenchmarkGroupStats> others, bool viewOnly)
    {
        var details = new PeerBenchmarkDetails();
        var ownSegments = new List<PeerBenchmarkOwnSegment>();

        foreach (var key in SegmentKeys)
        {
            if (!own.SegmentMedians.TryGetValue(key, out var ownSeconds)) continue;
            if (ownSeconds > 0)
                ownSegments.Add(new PeerBenchmarkOwnSegment { SegmentKey = key, MedianSeconds = ownSeconds });
            // The wait for RealmJoin is the organization's own figure, never compared (D-512).
            if (key == TimeAttributionSegments.WaitingForRealmJoin) continue;

            var metric = Metric(ownSeconds, others.Where(o => o.SegmentMedians.ContainsKey(key)).Select(o => o.SegmentMedians[key]), lowerIsBetter: true);
            // A segment neither this organization nor the typical other one spends time in says nothing.
            if (metric != null && (ownSeconds > 0 || metric.P75 > 0))
                details.Segments.Add(new PeerBenchmarkSegmentComparison { SegmentKey = key, Duration = metric });
        }

        if (own.MedianBlockingApps is double blocking)
            details.BlockingAppsPerEnrollment = Metric(blocking, others.Where(o => o.MedianBlockingApps != null).Select(o => o.MedianBlockingApps!.Value), lowerIsBetter: true);
        if (own.OsUpdateSharePct is double osUpdate)
            details.OsUpdateSharePct = Metric(osUpdate, others.Where(o => o.OsUpdateSharePct != null).Select(o => o.OsUpdateSharePct!.Value), lowerIsBetter: true);

        details.Apps = own.Apps
            .Select(app => (App: app, Metric: Metric(app.MedianSeconds,
                others.SelectMany(o => o.Apps).Where(a => a.Key == app.Key).Select(a => a.MedianSeconds), lowerIsBetter: true)))
            .Where(x => x.Metric != null)
            .OrderByDescending(x => x.Metric!.Own - x.Metric.Typical).ThenBy(x => x.App.Key, StringComparer.Ordinal)
            .Take(MaxComparedApps)
            .Select(x => new PeerBenchmarkAppComparison { AppName = x.App.AppName, InstallDuration = x.Metric! })
            .ToList();

        return new PeerBenchmarkGroupResult
        {
            Group = own.Group,
            WindowDays = PeerBenchmarkRules.WindowDaysOf(own.Group, viewOnly),
            MinEnrollments = PeerBenchmarkRules.MinEnrollmentsOf(own.Group, viewOnly),
            OwnSucceeded = own.Succeeded,
            OwnFailed = own.Failed,
            SmallGroup = others.Count < PeerBenchmarkRules.SmallGroupOrganizations,
            Duration = Metric(own.MedianDurationSeconds!.Value, others.Select(o => o.MedianDurationSeconds!.Value), lowerIsBetter: true)!,
            SuccessRate = Metric(own.SuccessRatePct!.Value, others.Select(o => o.SuccessRatePct!.Value), lowerIsBetter: false)!,
            FirstTimeRight = own.FirstTimeRightPct is double ftr
                ? Metric(ftr, others.Where(o => o.FirstTimeRightPct != null).Select(o => o.FirstTimeRightPct!.Value), lowerIsBetter: false)
                : null,
            OwnDurationPercentiles = own.DurationPercentiles,
            OwnSegments = ownSegments,
            Details = details,
        };
    }

    /// <summary>
    /// One figure next to the same figure of other organizations, or null with fewer than
    /// <see cref="PeerBenchmarkRules.MinOtherOrganizations"/> of them.
    /// </summary>
    internal static PeerBenchmarkMetric? Metric(double own, IEnumerable<double> otherValues, bool lowerIsBetter)
        => TrendMetric(own, otherValues, lowerIsBetter) is { } metric
            ? new PeerBenchmarkMetric
            {
                Own = metric.Own!.Value,
                Typical = metric.Typical,
                P25 = metric.P25,
                P75 = metric.P75,
                BetterThanPct = metric.BetterThanPct!.Value,
            }
            : null;

    /// <summary>
    /// <see cref="Metric"/> for a month: the other organizations' side always, the own value and position only with
    /// <paramref name="own"/>; null with fewer than <see cref="PeerBenchmarkRules.MinOtherOrganizations"/> others.
    /// </summary>
    internal static PeerBenchmarkTrendMetric? TrendMetric(double? own, IEnumerable<double> otherValues, bool lowerIsBetter)
    {
        var sorted = Sorted(otherValues.Select(Round));
        if (sorted.Count < PeerBenchmarkRules.MinOtherOrganizations) return null;

        var metric = new PeerBenchmarkTrendMetric
        {
            Typical = MetricsMath.InterpolatedPercentile(sorted, 50),
            P25 = MetricsMath.InterpolatedPercentile(sorted, 25),
            P75 = MetricsMath.InterpolatedPercentile(sorted, 75),
        };
        if (own is double value)
        {
            var ownRounded = Round(value);
            var beaten = sorted.Count(v => lowerIsBetter ? ownRounded < v : ownRounded > v);
            var ties = sorted.Count(v => v == ownRounded);
            metric.Own = ownRounded;
            metric.BetterThanPct = RoundPosition(100.0 * (beaten + 0.5 * ties) / sorted.Count, PeerBenchmarkRules.PositionStepPct);
        }
        return metric;
    }

    /// <summary>
    /// A position in steps of <paramref name="step"/> percent. Exactly 0 and 100 stay, so "faster than every other
    /// organization" stays true; every share between them stays at least one step away from both, so rounding never
    /// turns "most" into "every". A step of 1 keeps the exact share.
    /// </summary>
    internal static double RoundPosition(double pct, int step)
    {
        if (step <= 1 || pct <= 0 || pct >= 100) return Round(pct);
        var stepped = Math.Round(pct / step, MidpointRounding.AwayFromZero) * step;
        return Math.Clamp(stepped, step, 100 - step);
    }

    private static List<double> Sorted(IEnumerable<double> values)
    {
        var list = values.ToList();
        list.Sort();
        return list;
    }

    private static double Round(double value) => Math.Round(value, 1, MidpointRounding.AwayFromZero);
}
