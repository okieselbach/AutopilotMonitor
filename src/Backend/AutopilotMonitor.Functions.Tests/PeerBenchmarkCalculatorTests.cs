using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Services;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Step A and step B of the peer benchmark. Inputs are sample sessions, breakdowns, app installs and
/// device histories as their writers store them; step B gets the figures step A computed from them.
/// </summary>
public class PeerBenchmarkCalculatorTests
{
    private static readonly DateTime Now = new(2026, 12, 17, 3, 0, 0, DateTimeKind.Utc);
    private static readonly IReadOnlySet<string> NoneExcluded = new HashSet<string>();
    private static readonly IReadOnlySet<string> NoneViewOnly = new HashSet<string>();

    private static SessionSummary Session(
        string tenantId, string sessionId, SessionStatus status = SessionStatus.Succeeded, double daysAgo = 1, int? durationSeconds = 1800,
        bool hybrid = false, string manufacturer = "LENOVO", string model = "20XW00JEMZ", bool cloudPc = false) => new()
    {
        TenantId = tenantId,
        SessionId = sessionId,
        Status = status,
        StartedAt = Now.AddDays(-daysAgo),
        DurationSeconds = durationSeconds,
        IsHybridJoin = hybrid,
        Manufacturer = manufacturer,
        Model = model,
        IsCloudPc = cloudPc,
    };

    private static PeerBenchmarkTenantStats StatsOf(string tenantId, IReadOnlyList<SessionSummary> sessions,
        IReadOnlyList<SessionTimeBreakdown>? breakdowns = null, IReadOnlyList<AppInstallSummary>? apps = null,
        IReadOnlyList<DeviceHistory>? histories = null)
        => PeerBenchmarkCalculator.ComputeTenantStats(tenantId, sessions, breakdowns ?? [], apps ?? [], histories ?? [], Now);

    /// <summary>An organization with <paramref name="succeeded"/> user-driven enrollments of the given duration.</summary>
    private static PeerBenchmarkTenantStats Org(string tenantId, int succeeded = 20, int failed = 0, int durationSeconds = 1800)
        => StatsOf(tenantId, Enumerable.Range(0, succeeded).Select(i => Session(tenantId, $"{tenantId}-s{i}", durationSeconds: durationSeconds))
            .Concat(Enumerable.Range(0, failed).Select(i => Session(tenantId, $"{tenantId}-f{i}", SessionStatus.Failed)))
            .ToList());

    private static List<PeerBenchmarkTenantStats> Orgs(int count, Func<int, int>? durationOf = null)
        => Enumerable.Range(0, count).Select(i => Org($"t{i:00}", durationSeconds: durationOf?.Invoke(i) ?? 1800)).ToList();

    // ── Step A ──

    [Fact]
    public void Step_A_puts_each_enrollment_into_its_group_and_window()
    {
        var stats = StatsOf("t", new List<SessionSummary>
        {
            Session("t", "ud-recent", daysAgo: 10),
            Session("t", "ud-old", daysAgo: 45),                         // outside the 30-day window of user-driven
            Session("t", "hybrid-old", daysAgo: 45, hybrid: true),       // inside the 60-day window of hybrid
            Session("t", "cloudpc", daysAgo: 50, manufacturer: "Microsoft Corporation", model: "Virtual Machine", cloudPc: true),
            Session("t", "hyperv", daysAgo: 5, manufacturer: "Microsoft Corporation", model: "Virtual Machine"),
            Session("t", "too-old", daysAgo: 70),
        });

        Assert.Equal(1, stats.VirtualMachineEnrollments);
        Assert.Equal(new[] { PeerBenchmarkGroups.UserDriven, PeerBenchmarkGroups.UserDrivenHybrid, PeerBenchmarkGroups.CloudPc },
            stats.Groups.Select(g => g.Group));
        Assert.All(stats.Groups, g => Assert.Equal(1, g.Succeeded));
    }

    [Fact]
    public void Step_A_success_rate_leaves_incomplete_enrollments_out()
    {
        var sessions = Enumerable.Range(0, 8).Select(i => Session("t", $"s{i}"))
            .Append(Session("t", "f1", SessionStatus.Failed)).Append(Session("t", "f2", SessionStatus.Failed))
            .Append(Session("t", "i1", SessionStatus.Incomplete)).Append(Session("t", "p1", SessionStatus.InProgress))
            .ToList();

        var group = Assert.Single(StatsOf("t", sessions).Groups);

        Assert.Equal(8, group.Succeeded);
        Assert.Equal(2, group.Failed);
        Assert.Equal(80, group.SuccessRatePct);
    }

    [Fact]
    public void Step_A_durations_are_interpolated_and_come_from_succeeded_enrollments()
    {
        var sessions = new List<SessionSummary>
        {
            Session("t", "a", durationSeconds: 100), Session("t", "b", durationSeconds: 200),
            Session("t", "c", durationSeconds: 300), Session("t", "d", durationSeconds: 400),
            Session("t", "no-duration", durationSeconds: null),
            Session("t", "failed", SessionStatus.Failed, durationSeconds: 9000),
        };

        var group = Assert.Single(StatsOf("t", sessions).Groups);

        Assert.Equal(250, group.MedianDurationSeconds);   // nearest rank would give 200
        Assert.Equal(19, group.DurationPercentiles.Count);
        Assert.Equal(115, group.DurationPercentiles[0]);   // 5 %
        Assert.Equal(385, group.DurationPercentiles[^1]);  // 95 %
    }

    private static SessionTimeBreakdown Breakdown(string sessionId, int espApps, int unattributed = 60, int blockingApps = 3,
        TimeAttributionFlags flags = TimeAttributionFlags.None, int version = TimeAttributionCalculator.CurrentVersion, bool installedUpdate = false) => new()
    {
        TenantId = "t",
        SessionId = sessionId,
        AttributionVersion = version,
        UnattributedSeconds = unattributed,
        BlockingAppCount = blockingApps,
        QualityFlags = flags,
        Segments = { new TimeAttributionSpan { SegmentKey = TimeAttributionSegments.EspApps, Seconds = espApps } },
        OsUpdates = installedUpdate ? [new OsUpdateSpan { Outcome = OsUpdateOutcomes.Installed, Seconds = 600 }] : [],
    };

    [Fact]
    public void Step_A_details_need_five_clean_breakdowns_of_succeeded_enrollments()
    {
        var sessions = Enumerable.Range(0, 6).Select(i => Session("t", $"s{i}")).Append(Session("t", "failed", SessionStatus.Failed)).ToList();
        var breakdowns = new List<SessionTimeBreakdown>
        {
            Breakdown("s0", 100, installedUpdate: true), Breakdown("s1", 200), Breakdown("s2", 300),
            Breakdown("s3", 400, flags: TimeAttributionFlags.BlockingSetUnknown, blockingApps: 0),  // durations fine, blocking set unknown
            Breakdown("s4", 500, flags: TimeAttributionFlags.PartialObservation),                    // durations unfit
            Breakdown("s5", 600, version: TimeAttributionCalculator.CurrentVersion - 1),             // older definition
            Breakdown("failed", 5000, installedUpdate: true),                                       // not succeeded
        };

        var fourClean = Assert.Single(StatsOf("t", sessions, breakdowns).Groups);
        Assert.Empty(fourClean.SegmentMedians);
        Assert.Null(fourClean.OsUpdateSharePct);
        Assert.Null(fourClean.MedianBlockingApps);

        sessions.Add(Session("t", "s6"));
        breakdowns.Add(Breakdown("s6", 700, blockingApps: 5));
        var fiveClean = Assert.Single(StatsOf("t", sessions, breakdowns).Groups);

        Assert.Equal(300, fiveClean.SegmentMedians[TimeAttributionSegments.EspApps]);   // 100, 200, 300, 400, 700
        Assert.Equal(60, fiveClean.SegmentMedians[TimeAttributionSegments.Unattributed]);
        Assert.Equal(0, fiveClean.SegmentMedians[TimeAttributionSegments.UserEsp]);      // a missing segment counts as zero
        Assert.Equal(20, fiveClean.OsUpdateSharePct);
        // Four breakdowns know their blocking set, one short of the minimum.
        Assert.Null(fiveClean.MedianBlockingApps);
    }

    /// <summary>A breakdown whose enrollment waited for RealmJoin, then ran it, after everything else was done.</summary>
    private static SessionTimeBreakdown RealmJoinBreakdown(string sessionId, int waitSeconds = 300, int runSeconds = 900)
    {
        var breakdown = Breakdown(sessionId, 600);
        breakdown.Segments.Add(new TimeAttributionSpan { SegmentKey = TimeAttributionSegments.WaitingForRealmJoin, Seconds = waitSeconds });
        breakdown.Segments.Add(new TimeAttributionSpan { SegmentKey = TimeAttributionSegments.RealmJoin, Seconds = runSeconds });
        breakdown.RealmJoin = new RealmJoinAttribution { Outcome = RealmJoinOutcomes.Completed, WaitSeconds = waitSeconds, RunSeconds = runSeconds };
        return breakdown;
    }

    /// <summary>An organization with <paramref name="withRealmJoin"/> one-hour enrollments that used RealmJoin and <paramref name="without"/> that did not.</summary>
    private static PeerBenchmarkTenantStats RealmJoinOrg(string tenantId, int withRealmJoin = 20, int without = 0, int runSeconds = 900)
    {
        var sessions = Enumerable.Range(0, withRealmJoin + without).Select(i => Session(tenantId, $"{tenantId}-s{i}", durationSeconds: 3600)).ToList();
        var breakdowns = sessions.Select((s, i) => i < withRealmJoin ? RealmJoinBreakdown(s.SessionId, runSeconds: runSeconds) : Breakdown(s.SessionId, 600)).ToList();
        return StatsOf(tenantId, sessions, breakdowns);
    }

    [Fact]
    public void Step_A_durations_leave_out_the_wait_for_RealmJoin_to_begin()
    {
        var sessions = Enumerable.Range(0, 4).Select(i => Session("t", $"s{i}", durationSeconds: 3600)).ToList();
        var breakdowns = new List<SessionTimeBreakdown>
        {
            RealmJoinBreakdown("s0", waitSeconds: 1200, runSeconds: 600), RealmJoinBreakdown("s1", waitSeconds: 600, runSeconds: 600),
        };

        var group = Assert.Single(StatsOf("t", sessions, breakdowns).Groups);

        // 2400, 3000, 3600, 3600: the run stays in the duration, the wait does not.
        Assert.Equal(3300, group.MedianDurationSeconds);
    }

    [Fact]
    public void Step_A_RealmJoin_segments_come_from_enrollments_with_RealmJoin_once_the_group_minimum_had_it()
    {
        var nineteen = Assert.Single(RealmJoinOrg("t", withRealmJoin: 19, without: 26).Groups);
        Assert.Equal(600, nineteen.SegmentMedians[TimeAttributionSegments.EspApps]);
        Assert.False(nineteen.SegmentMedians.ContainsKey(TimeAttributionSegments.RealmJoin));
        Assert.False(nineteen.SegmentMedians.ContainsKey(TimeAttributionSegments.WaitingForRealmJoin));

        // Twenty of 45: across all enrollments the medians would be 0.
        var twenty = Assert.Single(RealmJoinOrg("t", withRealmJoin: 20, without: 25).Groups);
        Assert.Equal(900, twenty.SegmentMedians[TimeAttributionSegments.RealmJoin]);
        Assert.Equal(300, twenty.SegmentMedians[TimeAttributionSegments.WaitingForRealmJoin]);
    }

    private static AppInstallSummary App(string sessionId, string name, int seconds, string source = "", bool collision = false, string status = "Succeeded")
        => new() { TenantId = "t", SessionId = sessionId, AppName = name, Source = source, Status = status, DurationSeconds = seconds, AppIdCollision = collision };

    [Fact]
    public void Step_A_apps_need_five_measured_installs_and_meet_by_normalized_name()
    {
        var sessions = Enumerable.Range(0, 6).Select(i => Session("t", $"s{i}")).Append(Session("t", "failed", SessionStatus.Failed)).ToList();
        var apps = new List<AppInstallSummary>
        {
            App("s0", "Company Portal", 60), App("s1", "company  portal", 70), App("s2", " Company Portal ", 80),
            App("s3", "Company Portal", 90), App("s4", "Company Portal", 100),
            App("s5", "Company Portal", 0),                       // start never observed
            App("failed", "Company Portal", 500),                 // not a succeeded enrollment
            App("s0", "Office", 300), App("s1", "Office", 300), App("s2", "Office", 300), App("s3", "Office", 300),
            App("s4", "Office", 300, collision: true),            // the id matched two apps
        };

        var group = Assert.Single(StatsOf("t", sessions, apps: apps).Groups);

        var app = Assert.Single(group.Apps);
        Assert.Equal("ime|company portal", app.Key);
        Assert.Equal("Company Portal", app.AppName);
        Assert.Equal(5, app.Installs);
        Assert.Equal(80, app.MedianSeconds);
    }

    [Fact]
    public void Step_A_first_time_right_counts_journeys_completed_in_the_window()
    {
        var sessions = new List<SessionSummary> { Session("t", "one-shot", daysAgo: 3), Session("t", "retry-ok", daysAgo: 2), Session("t", "old-ok", daysAgo: 40) };
        DeviceSessionRef Ref(string id, string status, double daysAgo) => new() { SessionId = id, Status = status, StartedAt = Now.AddDays(-daysAgo), CompletedAt = Now.AddDays(-daysAgo).AddHours(1) };
        var histories = new List<DeviceHistory>
        {
            new() { TenantId = "t", Chain = { Ref("one-shot", "Succeeded", 3) } },
            new() { TenantId = "t", Chain = { Ref("retry-fail", "Failed", 4), Ref("retry-ok", "Succeeded", 2) } },
            new() { TenantId = "t", Chain = { Ref("old-ok", "Succeeded", 40) } },   // completed outside the 30-day window
        };

        var group = Assert.Single(StatsOf("t", sessions, histories: histories).Groups);

        Assert.Equal(2, group.CompletedJourneys);
        Assert.Equal(50, group.FirstTimeRightPct);
    }

    // ── Step B ──

    [Fact]
    public void Step_B_compares_with_every_other_organization_and_never_with_itself()
    {
        var results = PeerBenchmarkCalculator.ComputeResults(Orgs(11), NoneExcluded, NoneViewOnly, Now);

        Assert.Equal(11, results.Count);
        Assert.All(results, r =>
        {
            Assert.Single(r.Groups);
            Assert.Equal(10, r.OtherOrganizations[PeerBenchmarkGroups.UserDriven]);
            Assert.Empty(r.NotCompared);
        });
    }

    [Fact]
    public void Step_B_marks_a_group_of_fewer_than_twenty_other_organizations_as_small()
    {
        var nineteenOthers = PeerBenchmarkCalculator.ComputeResults(Orgs(20), NoneExcluded, NoneViewOnly, Now);
        var twentyOthers = PeerBenchmarkCalculator.ComputeResults(Orgs(21), NoneExcluded, NoneViewOnly, Now);

        Assert.All(nineteenOthers, r => Assert.True(Assert.Single(r.Groups).SmallGroup));
        Assert.All(twentyOthers, r => Assert.False(Assert.Single(r.Groups).SmallGroup));
    }

    [Fact]
    public void Step_B_keeps_the_count_of_a_group_it_does_not_compare_for_the_operator()
    {
        var results = PeerBenchmarkCalculator.ComputeResults(Orgs(8), NoneExcluded, NoneViewOnly, Now);

        Assert.All(results, r =>
        {
            Assert.Single(r.NotCompared);
            Assert.Equal(7, r.OtherOrganizations[PeerBenchmarkGroups.UserDriven]);
        });
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(100, 100)]
    [InlineData(0.1, 5)]         // above 0 never reads as "slower than every other organization"
    [InlineData(2.4, 5)]
    [InlineData(9.1, 10)]        // 1 of 11
    [InlineData(42.4, 40)]
    [InlineData(42.5, 45)]       // a midpoint rounds away from zero
    [InlineData(70, 70)]
    [InlineData(90.9, 90)]       // 10 of 11
    [InlineData(97.6, 95)]       // below 100 never reads as "faster than every other organization"
    [InlineData(99.9, 95)]
    public void A_step_of_five_keeps_0_and_100_and_puts_every_other_share_on_a_step_inside_them(double exact, double reported)
        => Assert.Equal(reported, PeerBenchmarkCalculator.RoundPosition(exact, 5));

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0.1, 0.1)]
    [InlineData(9.09, 9.1)]
    [InlineData(64.3, 64.3)]
    [InlineData(99.9, 99.9)]
    [InlineData(100, 100)]
    public void A_step_of_one_keeps_the_exact_share(double exact, double reported)
        => Assert.Equal(reported, PeerBenchmarkCalculator.RoundPosition(exact, 1));

    [Fact]
    public void A_step_of_five_hides_the_group_size_that_exact_shares_reveal()
    {
        // Eleven other organizations put exact shares on a grid of 100 / 11 ≈ 9.1 %.
        var shares = Enumerable.Range(0, 12).Select(beaten => 100.0 * beaten / 11);

        Assert.Equal(new double[] { 0, 10, 20, 25, 35, 45, 55, 65, 75, 80, 90, 100 },
            shares.Select(s => PeerBenchmarkCalculator.RoundPosition(s, 5)));
    }

    [Fact]
    public void The_comparison_reports_positions_in_the_configured_step()
    {
        // The organization takes the place of each of the eleven others in turn: 11, 10, … 0 of them are slower.
        var reported = Enumerable.Range(0, 12)
            .Select(i => Assert.Single(PeerBenchmarkCalculator.ComputeResults(
                Orgs(11, n => 1800 + 60 * n).Append(Org("own", durationSeconds: 1770 + 60 * i)).ToList(), NoneExcluded, NoneViewOnly, Now)
                .Single(r => r.TenantId == "own").Groups).Duration.BetterThanPct);

        Assert.Equal(Enumerable.Range(0, 12).Select(i => PeerBenchmarkCalculator.RoundPosition(100.0 * (11 - i) / 11, PeerBenchmarkRules.PositionStepPct)),
            reported);
    }

    [Fact]
    public void No_peer_benchmark_wire_type_carries_a_count_of_organizations()
    {
        var wireTypes = new[]
        {
            typeof(PeerBenchmarkResponse), typeof(PeerBenchmarkGroupResult), typeof(PeerBenchmarkMetric), typeof(PeerBenchmarkDetails),
            typeof(PeerBenchmarkSegmentComparison), typeof(PeerBenchmarkAppComparison), typeof(PeerBenchmarkNotCompared),
            typeof(PeerBenchmarkOwnSegment), typeof(PeerBenchmarkMonth), typeof(PeerBenchmarkTrendMetric),
        };

        Assert.Empty(wireTypes.SelectMany(t => t.GetProperties()).Where(p => p.Name.Contains("Organization", StringComparison.OrdinalIgnoreCase))
            .Select(p => $"{p.DeclaringType!.Name}.{p.Name}"));
    }

    [Fact]
    public void Step_B_needs_ten_other_organizations()
    {
        var results = PeerBenchmarkCalculator.ComputeResults(Orgs(10), NoneExcluded, NoneViewOnly, Now);

        Assert.All(results, r =>
        {
            Assert.Empty(r.Groups);
            var notCompared = Assert.Single(r.NotCompared);
            Assert.Equal(PeerBenchmarkNotComparedReasons.TooFewOrganizations, notCompared.Reason);
            Assert.Equal(30, notCompared.WindowDays);
            Assert.Equal(20, notCompared.MinEnrollments);
        });
    }

    [Fact]
    public void Step_B_too_few_organizations_wins_over_too_few_own_enrollments()
    {
        var small = Org("small", succeeded: 5);

        var nineOthers = PeerBenchmarkCalculator.ComputeResults(Orgs(9).Append(small).ToList(), NoneExcluded, NoneViewOnly, Now).Single(r => r.TenantId == "small");
        var tenOthers = PeerBenchmarkCalculator.ComputeResults(Orgs(10).Append(small).ToList(), NoneExcluded, NoneViewOnly, Now).Single(r => r.TenantId == "small");

        Assert.Equal(PeerBenchmarkNotComparedReasons.TooFewOrganizations, Assert.Single(nineOthers.NotCompared).Reason);
        Assert.Equal(PeerBenchmarkNotComparedReasons.TooFewOwn, Assert.Single(tenOthers.NotCompared).Reason);
        Assert.Equal(5, tenOthers.NotCompared[0].OwnSucceeded);
    }

    [Fact]
    public void Step_B_typical_is_the_interpolated_median_and_ties_count_half()
    {
        // Others: 10, 20, 30, 30, 40, … 90 minutes; the organization itself takes 30 minutes.
        var minutes = new[] { 10, 20, 30, 30, 40, 50, 60, 70, 80, 90 };
        var stats = minutes.Select((m, i) => Org($"o{i}", durationSeconds: m * 60)).Append(Org("own", durationSeconds: 30 * 60)).ToList();

        var own = PeerBenchmarkCalculator.ComputeResults(stats, NoneExcluded, NoneViewOnly, Now).Single(r => r.TenantId == "own");
        var duration = Assert.Single(own.Groups).Duration;

        Assert.Equal(1800, duration.Own);
        Assert.Equal(2700, duration.Typical);          // between 40 and 50 minutes
        Assert.Equal(1800, duration.P25);
        Assert.Equal(4050, duration.P75);          // three quarters of the way from 60 to 70 minutes
        Assert.Equal(70, duration.BetterThanPct);       // faster than 6, level with 2: (6 + 2 / 2) / 10
    }

    [Fact]
    public void Step_B_an_excluded_tenant_neither_contributes_nor_gets_a_comparison()
    {
        var stats = Orgs(11);
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "T00" };

        var results = PeerBenchmarkCalculator.ComputeResults(stats, excluded, NoneViewOnly, Now);

        Assert.DoesNotContain(results, r => r.TenantId == "t00");
        Assert.Equal(10, results.Count);
        // Without the excluded tenant, every other one has 9 others left.
        Assert.All(results, r => Assert.Equal(PeerBenchmarkNotComparedReasons.TooFewOrganizations, Assert.Single(r.NotCompared).Reason));
    }

    [Fact]
    public void Step_B_an_app_needs_ten_other_organizations_that_install_it()
    {
        PeerBenchmarkTenantStats WithApps(string tenantId, params string[] names)
        {
            var sessions = Enumerable.Range(0, 20).Select(i => Session(tenantId, $"{tenantId}-s{i}")).ToList();
            var apps = names.SelectMany(name => sessions.Take(5).Select(s => App(s.SessionId, name, 120))).ToList();
            return StatsOf(tenantId, sessions, apps: apps);
        }

        var stats = Enumerable.Range(0, 10).Select(i => i < 9 ? WithApps($"o{i}", "Common", "Rare") : WithApps($"o{i}", "Common"))
            .Append(WithApps("own", "Common", "Rare"))
            .ToList();

        var details = Assert.Single(PeerBenchmarkCalculator.ComputeResults(stats, NoneExcluded, NoneViewOnly, Now).Single(r => r.TenantId == "own").Groups).Details!;

        Assert.Equal("Common", Assert.Single(details.Apps).AppName);
    }

    [Fact]
    public void Step_B_compares_RealmJoin_only_among_organizations_that_use_it_and_never_the_wait()
    {
        var stats = Enumerable.Range(0, 10).Select(i => RealmJoinOrg($"o{i}", runSeconds: 600 + i * 60))
            .Append(RealmJoinOrg("plain", withRealmJoin: 0, without: 20))
            .Append(RealmJoinOrg("own"))
            .ToList();

        var results = PeerBenchmarkCalculator.ComputeResults(stats, NoneExcluded, NoneViewOnly, Now);

        var own = Assert.Single(results.Single(r => r.TenantId == "own").Groups);
        var realmJoin = Assert.Single(own.Details!.Segments, s => s.SegmentKey == TimeAttributionSegments.RealmJoin).Duration;
        Assert.Equal(900, realmJoin.Own);
        Assert.Equal(870, realmJoin.Typical);           // the ten organizations with RealmJoin, not the one without
        Assert.DoesNotContain(own.Details.Segments, s => s.SegmentKey == TimeAttributionSegments.WaitingForRealmJoin);
        Assert.Equal(300, Assert.Single(own.OwnSegments, s => s.SegmentKey == TimeAttributionSegments.WaitingForRealmJoin).MedianSeconds);
        Assert.Equal(3300, own.Duration.Own);

        var plain = Assert.Single(results.Single(r => r.TenantId == "plain").Groups);
        Assert.DoesNotContain(plain.OwnSegments, s => s.SegmentKey is TimeAttributionSegments.RealmJoin or TimeAttributionSegments.WaitingForRealmJoin);
        Assert.DoesNotContain(plain.Details!.Segments, s => s.SegmentKey is TimeAttributionSegments.RealmJoin or TimeAttributionSegments.WaitingForRealmJoin);
    }

    [Fact]
    public void Step_B_RealmJoin_needs_ten_other_organizations_that_use_it()
    {
        var stats = Enumerable.Range(0, 9).Select(i => RealmJoinOrg($"o{i}"))
            .Append(RealmJoinOrg("plain1", withRealmJoin: 0, without: 20))
            .Append(RealmJoinOrg("plain2", withRealmJoin: 0, without: 20))
            .Append(RealmJoinOrg("own"))
            .ToList();

        var own = Assert.Single(PeerBenchmarkCalculator.ComputeResults(stats, NoneExcluded, NoneViewOnly, Now).Single(r => r.TenantId == "own").Groups);

        Assert.Contains(own.Details!.Segments, s => s.SegmentKey == TimeAttributionSegments.EspApps);
        Assert.DoesNotContain(own.Details.Segments, s => s.SegmentKey == TimeAttributionSegments.RealmJoin);
        Assert.Contains(own.OwnSegments, s => s.SegmentKey == TimeAttributionSegments.RealmJoin);
    }

    // ── View only ──

    /// <summary>A demo organization's user-driven enrollments, all on virtual machines and older than 30 days.</summary>
    private static List<SessionSummary> DemoSessions(string tenantId, int count)
        => Enumerable.Range(0, count).Select(i => Session(tenantId, $"{tenantId}-vm{i}", daysAgo: 40,
            manufacturer: "Microsoft Corporation", model: "Virtual Machine")).ToList();

    private static PeerBenchmarkTenantStats ViewOnlyStatsOf(string tenantId, IReadOnlyList<SessionSummary> sessions)
        => PeerBenchmarkCalculator.ComputeTenantStats(tenantId, sessions, [], [], [], Now, viewOnly: true);

    [Fact]
    public void Step_A_a_view_only_organization_counts_its_virtual_machines_over_sixty_days()
    {
        var sessions = DemoSessions("demo", 10);

        var normal = StatsOf("demo", sessions);
        Assert.Empty(normal.Groups);
        Assert.Equal(10, normal.VirtualMachineEnrollments);
        Assert.False(normal.ViewOnly);

        var viewOnly = ViewOnlyStatsOf("demo", sessions);
        var group = Assert.Single(viewOnly.Groups);
        Assert.Equal(PeerBenchmarkGroups.UserDriven, group.Group);
        Assert.Equal(10, group.Succeeded);
        Assert.Equal(0, viewOnly.VirtualMachineEnrollments);
        Assert.True(viewOnly.ViewOnly);
    }

    [Fact]
    public void Step_B_a_view_only_organization_is_compared_from_ten_enrollments_and_is_nobodys_peer()
    {
        var stats = Orgs(10).Append(ViewOnlyStatsOf("demo", DemoSessions("demo", 10))).ToList();

        var results = PeerBenchmarkCalculator.ComputeResults(stats, NoneExcluded, new HashSet<string> { "demo" }, Now);

        var demo = results.Single(r => r.TenantId == "demo");
        Assert.True(demo.ViewOnly);
        var group = Assert.Single(demo.Groups);
        Assert.Equal(60, group.WindowDays);
        Assert.Equal(10, group.MinEnrollments);
        // Each of the ten others sees nine organizations: the demo organization is none of them.
        Assert.All(results.Where(r => r.TenantId != "demo"),
            r => Assert.Equal(PeerBenchmarkNotComparedReasons.TooFewOrganizations, Assert.Single(r.NotCompared).Reason));
    }

    [Fact]
    public void Step_B_figures_computed_as_view_only_are_nobodys_peer_after_the_flag_is_gone()
    {
        // The flag was removed, and the organization's own figures failed since: its stored row keeps the marker.
        var demo = ViewOnlyStatsOf("demo", Enumerable.Range(0, 20).Select(i => Session("demo", $"demo-s{i}")).ToList());

        var results = PeerBenchmarkCalculator.ComputeResults(Orgs(10).Append(demo).ToList(), NoneExcluded, NoneViewOnly, Now);

        Assert.True(results.Single(r => r.TenantId == "demo").ViewOnly);
        Assert.All(results.Where(r => r.TenantId != "demo"),
            r => Assert.Equal(PeerBenchmarkNotComparedReasons.TooFewOrganizations, Assert.Single(r.NotCompared).Reason));
    }

    [Fact]
    public void Step_B_the_flag_keeps_figures_computed_before_it_out_of_every_comparison()
    {
        // The flag was set, and the organization's own figures failed since: its stored row has no marker yet.
        var results = PeerBenchmarkCalculator.ComputeResults(Orgs(11), NoneExcluded, new HashSet<string> { "t00" }, Now);

        var flagged = results.Single(r => r.TenantId == "t00");
        Assert.False(flagged.ViewOnly);                    // its figures follow the rules they were computed with
        Assert.Equal(20, Assert.Single(flagged.Groups).MinEnrollments);
        Assert.All(results.Where(r => r.TenantId != "t00"),
            r => Assert.Equal(PeerBenchmarkNotComparedReasons.TooFewOrganizations, Assert.Single(r.NotCompared).Reason));
    }

    [Fact]
    public void Step_B_the_exclusion_wins_over_view_only()
    {
        var both = new HashSet<string> { "demo" };

        var results = PeerBenchmarkCalculator.ComputeResults(
            Orgs(11).Append(ViewOnlyStatsOf("demo", DemoSessions("demo", 10))).ToList(), both, both, Now);

        Assert.DoesNotContain(results, r => r.TenantId == "demo");
        Assert.All(results, r => Assert.Single(r.Groups));
    }

    [Fact]
    public void Step_B_orders_groups_by_own_enrollments()
    {
        static PeerBenchmarkTenantStats Mixed(string tenantId, int userDriven, int hybrid)
            => StatsOf(tenantId, Enumerable.Range(0, userDriven).Select(i => Session(tenantId, $"{tenantId}-u{i}"))
                .Concat(Enumerable.Range(0, hybrid).Select(i => Session(tenantId, $"{tenantId}-h{i}", hybrid: true))).ToList());

        var stats = Enumerable.Range(0, 10).Select(i => Mixed($"o{i}", 20, 10)).Append(Mixed("own", 25, 40)).ToList();

        var own = PeerBenchmarkCalculator.ComputeResults(stats, NoneExcluded, NoneViewOnly, Now).Single(r => r.TenantId == "own");

        Assert.Equal(new[] { PeerBenchmarkGroups.UserDrivenHybrid, PeerBenchmarkGroups.UserDriven }, own.Groups.Select(g => g.Group));
        Assert.Equal(60, own.Groups[0].WindowDays);
        Assert.Equal(10, own.Groups[0].MinEnrollments);
    }

    // ── Finished months ──

    private static readonly DateTime CoverageStart = Now.AddDays(-88);

    private static List<PeerBenchmarkMonthPoint> MonthPoints(IReadOnlyList<PeerBenchmarkTenantStats> stats, DateTime? monthEnd = null,
        DateTime? coverageStart = null, IReadOnlySet<string>? viewOnly = null)
        => PeerBenchmarkCalculator.ComputeMonthPoints(
            stats, NoneExcluded, viewOnly ?? NoneViewOnly, monthEnd ?? Now, coverageStart ?? CoverageStart, Now);

    [Fact]
    public void Step_A_as_of_a_month_end_sees_no_enrollment_and_no_attempt_that_started_later()
    {
        var monthEnd = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var atTheEnd = Session("t", "at-the-end");
        atTheEnd.StartedAt = monthEnd;
        var sessions = new List<SessionSummary>
        {
            Session("t", "one-shot", daysAgo: 20),       // 27 November
            Session("t", "retry-ok", daysAgo: 10),       // 7 December: its attempt failed on 25 November
            Session("t", "kept-ok", daysAgo: 19),        // 28 November, then 20 failed attempts in December
            atTheEnd,
        };
        DeviceSessionRef Ref(string id, string status, DateTime startedAt) => new() { SessionId = id, Status = status, StartedAt = startedAt, CompletedAt = startedAt.AddHours(1) };
        var later = new DeviceHistory { TenantId = "t", Chain = { Ref("kept-ok", "Succeeded", Now.AddDays(-19)) } };
        later.Chain.AddRange(Enumerable.Range(0, 20).Select(i => Ref($"later-{i}", "Failed", Now.AddDays(-9).AddHours(i))));
        var histories = new List<DeviceHistory>
        {
            new() { TenantId = "t", Chain = { Ref("one-shot", "Succeeded", Now.AddDays(-20)) } },
            new() { TenantId = "t", Chain = { Ref("retry-fail", "Failed", Now.AddDays(-22)), Ref("retry-ok", "Succeeded", Now.AddDays(-10)) } },
            later,
        };

        var asOfMonthEnd = Assert.Single(PeerBenchmarkCalculator.ComputeTenantStats("t", sessions, [], [], histories, monthEnd).Groups);
        var today = Assert.Single(StatsOf("t", sessions, histories: histories).Groups);

        Assert.Equal(2, asOfMonthEnd.Succeeded);
        // The chain as it stood: the later attempts neither complete the retry nor push the November success out of
        // the 20 attempts a chain keeps.
        Assert.Equal(2, asOfMonthEnd.CompletedJourneys);
        Assert.Equal(100, asOfMonthEnd.FirstTimeRightPct);
        Assert.Equal(4, today.Succeeded);
        Assert.Equal(2, today.CompletedJourneys);
        Assert.Equal(50, today.FirstTimeRightPct);
    }

    [Fact]
    public void A_month_point_at_the_moment_of_the_tiles_has_the_figures_of_the_tiles()
    {
        var stats = Enumerable.Range(0, 14)
            .Select(i => StatsOf($"t{i:00}", Enumerable.Range(0, 20 + i)
                .Select(j => Session($"t{i:00}", $"t{i:00}-s{j}", durationSeconds: 1200 + 97 * i + 13 * j))
                .Concat(Enumerable.Range(0, i % 4).Select(j => Session($"t{i:00}", $"t{i:00}-f{j}", SessionStatus.Failed)))
                .ToList()))
            .ToList();

        var points = MonthPoints(stats);
        var results = PeerBenchmarkCalculator.ComputeResults(stats, NoneExcluded, NoneViewOnly, Now);

        Assert.Equal(14, points.Count);
        foreach (var point in points)
        {
            var tile = Assert.Single(results.Single(r => r.TenantId == point.TenantId).Groups);
            Assert.Equal(tile.OwnSucceeded, point.OwnSucceeded);
            Assert.Equal(tile.OwnFailed, point.OwnFailed);
            foreach (var (month, tileMetric) in new[] { (point.Duration, tile.Duration), (point.SuccessRate, tile.SuccessRate) })
            {
                Assert.Equal(tileMetric.Own, month.Own);
                Assert.Equal(tileMetric.Typical, month.Typical);
                Assert.Equal(tileMetric.P25, month.P25);
                Assert.Equal(tileMetric.P75, month.P75);
                Assert.Equal(tileMetric.BetterThanPct, month.BetterThanPct);
            }
        }
        // Positions come in the steps of the tiles.
        Assert.All(points, p => Assert.Equal(0, p.Duration.BetterThanPct!.Value % PeerBenchmarkRules.PositionStepPct));
        Assert.Contains(points, p => p.Duration.BetterThanPct is > 0 and < 100);
    }

    [Fact]
    public void A_month_point_compares_with_the_other_organizations_and_never_with_itself()
    {
        var points = MonthPoints(Orgs(11, i => 1200 + 60 * i));

        // With itself, every organization would see the median of all eleven, 1500.
        Assert.Equal(1530, points.Single(p => p.TenantId == "t00").Duration.Typical);
        Assert.Equal(1470, points.Single(p => p.TenantId == "t10").Duration.Typical);
        Assert.All(points, p => Assert.Equal(10, p.OtherOrganizations));
    }

    [Fact]
    public void A_month_keeps_the_others_where_the_organization_has_too_few_and_nothing_without_ten_others()
    {
        var points = MonthPoints(Orgs(10).Append(Org("small", succeeded: 19)).ToList());

        // Each of the ten sees nine others that reach the minimum, the small one ten.
        var small = Assert.Single(points);
        Assert.Equal("small", small.TenantId);
        Assert.Null(small.OwnSucceeded);
        Assert.Null(small.OwnFailed);
        Assert.Null(small.Duration.Own);
        Assert.Null(small.Duration.BetterThanPct);
        Assert.Null(small.SuccessRate.Own);
        Assert.Equal(1800, small.Duration.Typical);
        Assert.Equal(100, small.SuccessRate.Typical);
        Assert.False(small.ViewOnly);
    }

    [Fact]
    public void A_month_holds_first_time_right_once_ten_others_have_it_with_the_own_value_only_where_there_is_one()
    {
        DeviceHistory OneShot(string tenantId) => new() { TenantId = tenantId, Chain = { new DeviceSessionRef
        {
            SessionId = $"{tenantId}-s0", Status = "Succeeded", StartedAt = Now.AddDays(-1), CompletedAt = Now.AddDays(-1).AddHours(1),
        } } };
        PeerBenchmarkTenantStats WithJourney(string tenantId)
            => StatsOf(tenantId, Enumerable.Range(0, 20).Select(i => Session(tenantId, $"{tenantId}-s{i}")).ToList(), histories: [OneShot(tenantId)]);

        var points = MonthPoints(Enumerable.Range(0, 10).Select(i => WithJourney($"t{i:00}")).Append(Org("none")).ToList());

        var none = points.Single(p => p.TenantId == "none");
        Assert.Equal(100, none.FirstTimeRight!.Typical);
        Assert.Null(none.FirstTimeRight.Own);
        Assert.Equal(20, none.OwnSucceeded);
        // Nine others with a journey: too few for the figure.
        Assert.Null(points.Single(p => p.TenantId == "t00").FirstTimeRight);
    }

    [Fact]
    public void A_month_holds_only_the_groups_whose_window_lies_within_the_retained_data()
    {
        static PeerBenchmarkTenantStats Both(string tenantId)
            => StatsOf(tenantId, Enumerable.Range(0, 20).Select(i => Session(tenantId, $"{tenantId}-u{i}"))
                .Concat(Enumerable.Range(0, 10).Select(i => Session(tenantId, $"{tenantId}-h{i}", hybrid: true))).ToList());
        var stats = Enumerable.Range(0, 11).Select(i => Both($"t{i:00}")).ToList();

        // The 60-day window starts one day before the retained data, the 30-day one well after it.
        var points = MonthPoints(stats, coverageStart: Now.AddDays(-59));

        Assert.All(points, p => Assert.Equal(PeerBenchmarkGroups.UserDriven, p.Group));
        Assert.Equal(new[] { PeerBenchmarkGroups.UserDriven, PeerBenchmarkGroups.PreProvisioning },
            PeerBenchmarkCalculator.CoveredGroups(Now, Now.AddDays(-59)));
        Assert.Equal(2 * 11, MonthPoints(stats, coverageStart: Now.AddDays(-60)).Count);
    }

    [Fact]
    public void A_month_point_of_a_view_only_organization_needs_its_long_window_within_the_retained_data()
    {
        var stats = Orgs(10).Append(ViewOnlyStatsOf("demo", DemoSessions("demo", 10))).ToList();
        var viewOnly = new HashSet<string> { "demo" };

        var covered = Assert.Single(MonthPoints(stats, viewOnly: viewOnly));
        var cut = Assert.Single(MonthPoints(stats, coverageStart: Now.AddDays(-59), viewOnly: viewOnly));

        Assert.Equal("demo", covered.TenantId);
        Assert.Equal(10, covered.OwnSucceeded);
        Assert.True(covered.ViewOnly);
        // Its 60-day window reaches before the retained data, the 30-day window of the others does not.
        Assert.Null(cut.OwnSucceeded);
        Assert.False(cut.ViewOnly);
        Assert.Equal(1800, cut.Duration.Typical);
    }

    [Fact]
    public void An_excluded_organization_gets_no_month_and_counts_in_none()
    {
        var points = PeerBenchmarkCalculator.ComputeMonthPoints(
            Orgs(11, i => i == 0 ? 600 : 1800), new HashSet<string> { "t00" }, NoneViewOnly, Now, CoverageStart, Now);

        Assert.Empty(points);   // ten organizations remain, each with nine others
    }
}
