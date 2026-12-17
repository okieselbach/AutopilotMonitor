using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Shared.Models;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Golden fixtures for RealmJoin in the time attribution (AttributionVersion 6, D-512):
/// <c>waiting_for_realmjoin</c> from the first <c>completion_waiting</c> that names only
/// <c>realmjoin_resolution</c> to RealmJoin's first deployment phase, <c>realmjoin</c> from then to
/// RealmJoin's end, both cut out of the phase segment they overlap. The four field fixtures follow
/// sessions of 2026-11 and 2026-12 — event types, payload keys and offsets from the window start as
/// the agent wrote them; ids, package names and dates are synthetic. EVERY fixture asserts the
/// exact-partition invariant.
/// </summary>
public class TimeAttributionRealmJoinTests
{
    private static readonly DateTime W = new(2026, 1, 12, 8, 0, 0, DateTimeKind.Utc);

    private static long _seq;

    private static EnrollmentEvent Evt(
        DateTime ts, string eventType,
        EnrollmentPhase phase = EnrollmentPhase.Unknown,
        Dictionary<string, object>? data = null)
        => new()
        {
            EventType = eventType,
            Timestamp = ts,
            Sequence = ++_seq,
            Phase = phase,
            Data = data ?? new Dictionary<string, object>(),
        };

    /// <summary>Seconds after <paramref name="origin"/>, to the tick (the fixtures keep the field offsets' sub-second parts).</summary>
    private static DateTime At(double seconds, DateTime? origin = null)
        => (origin ?? W).AddTicks((long)Math.Round(seconds * TimeSpan.TicksPerSecond));

    private static EnrollmentEvent Declared(DateTime ts, EnrollmentPhase phase) =>
        Evt(ts, phase is EnrollmentPhase.DeviceSetup or EnrollmentPhase.AccountSetup ? "esp_phase_changed" : "phase_transition", phase);

    private static EnrollmentEvent Desktop(DateTime ts) => Evt(ts, "desktop_arrived");

    private static EnrollmentEvent Waiting(DateTime ts, string missing, string? trigger = null)
    {
        var data = new Dictionary<string, object> { ["missingPrerequisites"] = missing };
        if (trigger != null) data["trigger"] = trigger;
        return Evt(ts, "completion_waiting", data: data);
    }

    private static EnrollmentEvent Finalizing(double seconds) => Declared(At(seconds), EnrollmentPhase.FinalizingSetup);

    private static EnrollmentEvent Complete(double seconds) => Declared(At(seconds), EnrollmentPhase.Complete);

    /// <summary>Orders by timestamp (ties keep their order) and numbers the sequence the way the agent does.</summary>
    private static List<EnrollmentEvent> InTimeOrder(IEnumerable<EnrollmentEvent> events)
    {
        var ordered = events.OrderBy(e => e.Timestamp).ToList();
        for (var i = 0; i < ordered.Count; i++) ordered[i].Sequence = i + 1;
        return ordered;
    }

    private static EnrollmentEvent Detected(DateTime ts, int phase = 0) =>
        Evt(ts, "realmjoin_detected", data: new()
        {
            ["deploymentPhase"] = phase.ToString(),
            ["registryKey"] = @"HKLM\SYSTEM\CurrentControlSet\Services\realmjoin\Parameters",
            ["productVersion"] = "4.21.23",
            ["releaseChannel"] = "release",
        });

    private static EnrollmentEvent PhaseChanged(DateTime ts, int previous, int current) =>
        Evt(ts, "realmjoin_phase_changed", data: new() { ["deploymentPhase"] = current.ToString(), ["previousPhase"] = previous.ToString() });

    private static EnrollmentEvent PackageCompleted(DateTime ts, string packageId, string scope = "machine") =>
        Evt(ts, "realmjoin_package_completed", data: new()
        {
            ["packageId"] = packageId,
            ["displayName"] = packageId,
            ["scope"] = scope,
            ["success"] = "true",
            ["lastExitCode"] = "0",
        });

    private static EnrollmentEvent Resolved(DateTime ts) =>
        Evt(ts, "realmjoin_resolved", data: new() { ["deploymentPhase"] = "110" });

    private static EnrollmentEvent TimedOut(DateTime ts, int lastSeenPhase, int tracked = 0, int completed = 0) =>
        Evt(ts, "realmjoin_timeout", data: new()
        {
            ["lastSeenPhase"] = lastSeenPhase.ToString(),
            ["packagesTracked"] = tracked.ToString(),
            ["packagesCompleted"] = completed.ToString(),
            ["reason"] = "hard_timeout",
        });

    private static EnrollmentEvent FirstDeploymentIncomplete(DateTime ts) =>
        Evt(ts, "realmjoin_first_deployment_incomplete", data: new() { ["previousPhase"] = "101", ["deploymentPhase"] = "210" });

    private static TimeAttributionInput Input(
        List<EnrollmentEvent> events, DateTime completedAt, int durationSeconds,
        bool wg = false, DateTime? resumedAt = null)
        => new()
        {
            TenantId = "00000000-0000-0000-0000-0000000000t2",
            SessionId = "00000000-0000-0000-0000-0000000000s2",
            Status = "Succeeded",
            StartedAt = W,
            CompletedAt = completedAt,
            DurationSeconds = durationSeconds,
            IsPreProvisioned = wg,
            ResumedAt = resumedAt,
            Events = events,
        };

    private static void AssertExactPartition(SessionTimeBreakdown b)
    {
        Assert.Equal(b.WallClockSeconds, b.Segments.Sum(s => s.Seconds) + b.UnattributedSeconds);
        Assert.True(b.UnattributedSeconds >= 0, "unattributed must never be negative");
        // No second is claimed twice: the spans never overlap.
        var ordered = b.Segments.OrderBy(s => s.StartUtc).ToList();
        for (var i = 1; i < ordered.Count; i++)
            Assert.True(ordered[i].StartUtc >= ordered[i - 1].EndUtc, $"{ordered[i - 1].SegmentKey} overlaps {ordered[i].SegmentKey}");
    }

    private static int Total(SessionTimeBreakdown b, string segment) =>
        b.GetSegmentTotals().TryGetValue(segment, out var seconds) ? seconds : 0;

    // ── golden: RealmJoin never started (user-driven, 2026-12-15) ───────────

    /// <summary>The device waited 43 min for a RealmJoin that never began, then the agent's 60-min wait ran out.</summary>
    private static List<EnrollmentEvent> NeverStarted() => InTimeOrder(new[]
    {
        Detected(At(103)),
        Declared(At(112.3228), EnrollmentPhase.DeviceSetup),
        Declared(At(113.9584), EnrollmentPhase.AppsDevice),
        Declared(At(498.8723), EnrollmentPhase.AccountSetup),
        Desktop(At(520.9251)),
        Waiting(At(520.9251), "account_setup_provisioning_complete,hello_resolution,realmjoin_resolution", "DesktopArrived"),
        Declared(At(706.9762), EnrollmentPhase.AppsUser),
        Waiting(At(1121.1212), "realmjoin_resolution", "DeadlineFired:hello_safety:RealmJoinGateClosed"),
        TimedOut(At(3703), lastSeenPhase: 0),
        Finalizing(3703),
        Complete(3708),
        Evt(At(3708), "enrollment_complete"),
    });

    [Fact]
    public void NeverStarted_WaitsFromEverythingElseDoneToTheTimeout()
    {
        var b = TimeAttributionCalculator.Compute(Input(NeverStarted(), At(3708), 3708))!;

        AssertExactPartition(b);
        Assert.Equal(TimeAttributionCalculator.CurrentVersion, b.AttributionVersion);
        Assert.Equal(113, Total(b, TimeAttributionSegments.DevicePrep));
        Assert.Equal(384, Total(b, TimeAttributionSegments.EspApps));
        Assert.Equal(22 + 5, Total(b, TimeAttributionSegments.IdentityHello));
        Assert.Equal(186, Total(b, TimeAttributionSegments.DesktopHandoff));
        Assert.Equal(414, Total(b, TimeAttributionSegments.UserEsp));                     // was 2996 before v6
        Assert.Equal(2581, Total(b, TimeAttributionSegments.WaitingForRealmJoin));
        Assert.Equal(0, Total(b, TimeAttributionSegments.RealmJoin));
        Assert.Equal(3, b.UnattributedSeconds);

        var rj = b.RealmJoin!;
        Assert.Equal(RealmJoinOutcomes.NotStarted, rj.Outcome);
        Assert.Equal(2581, rj.WaitSeconds);
        Assert.Equal(0, rj.RunSeconds);
        Assert.Equal(At(103), rj.DetectedUtc);
        Assert.Equal(At(1121.1212), rj.EverythingElseDoneUtc);
        Assert.Null(rj.StartedUtc);
        Assert.Equal(At(3703), rj.EndedUtc);
        Assert.Equal(0, rj.CompletedPackages);
    }

    [Fact]
    public void WithoutRealmJoin_TheSameSessionKeepsItsPhasePartition()
    {
        // The stored v5 breakdown of the field session: v6 changes nothing without RealmJoin.
        var events = InTimeOrder(NeverStarted()
            .Where(e => !e.EventType.StartsWith("realmjoin_", StringComparison.Ordinal) && e.EventType != "completion_waiting"));

        var b = TimeAttributionCalculator.Compute(Input(events, At(3708), 3708))!;

        AssertExactPartition(b);
        Assert.Null(b.RealmJoin);
        Assert.Equal(113, Total(b, TimeAttributionSegments.DevicePrep));
        Assert.Equal(384, Total(b, TimeAttributionSegments.EspApps));
        Assert.Equal(27, Total(b, TimeAttributionSegments.IdentityHello));
        Assert.Equal(186, Total(b, TimeAttributionSegments.DesktopHandoff));
        Assert.Equal(2996, Total(b, TimeAttributionSegments.UserEsp));
        Assert.Equal(2, b.UnattributedSeconds);
        Assert.DoesNotContain(b.Segments, s => s.SegmentKey is TimeAttributionSegments.WaitingForRealmJoin or TimeAttributionSegments.RealmJoin);
    }

    [Fact]
    public void WithoutTheEverythingElseDoneReport_ThePartitionStaysAsIs_AndTheOutcomeIsKept()
    {
        // RealmJoin ended before everything else was done (field: the timeout ran out before the user
        // signed in), or the agent predates the report: nothing to cut.
        var withoutReport = InTimeOrder(NeverStarted().Where(e => e.EventType != "completion_waiting"));
        var withoutRealmJoin = InTimeOrder(withoutReport.Where(e => !e.EventType.StartsWith("realmjoin_", StringComparison.Ordinal)));

        var b = TimeAttributionCalculator.Compute(Input(withoutReport, At(3708), 3708))!;
        var reference = TimeAttributionCalculator.Compute(Input(withoutRealmJoin, At(3708), 3708))!;

        AssertExactPartition(b);
        Assert.Equal(
            reference.Segments.Select(s => (s.SegmentKey, s.StartUtc, s.EndUtc, s.Seconds)),
            b.Segments.Select(s => (s.SegmentKey, s.StartUtc, s.EndUtc, s.Seconds)));
        Assert.Equal(reference.UnattributedSeconds, b.UnattributedSeconds);
        Assert.Equal(RealmJoinOutcomes.NotStarted, b.RealmJoin!.Outcome);
        Assert.Null(b.RealmJoin.EverythingElseDoneUtc);
        Assert.Equal(0, b.RealmJoin.WaitSeconds);
        Assert.Equal(0, b.RealmJoin.RunSeconds);
    }

    // ── the writer's breakdowns for the fleet aggregate tests ──────────────

    /// <summary>The never-started fixture: the device waited for RealmJoin until the agent's wait ran out.</summary>
    internal static SessionTimeBreakdown NotStartedAfterAWait()
        => TimeAttributionCalculator.Compute(Input(NeverStarted(), At(3708), 3708))!;

    /// <summary>The same session with the agent's wait run out before everything else was done: nothing waited.</summary>
    internal static SessionTimeBreakdown NotStartedBeforeEverythingElseWasDone()
        => TimeAttributionCalculator.Compute(Input(InTimeOrder(NeverStarted().Where(e => e.EventType != "completion_waiting")), At(3708), 3708))!;

    /// <summary>The started-after-the-desktop fixture: a wait, then a finished first deployment.</summary>
    internal static SessionTimeBreakdown CompletedAfterAWait()
        => TimeAttributionCalculator.Compute(Input(StartedAfterTheDesktop(), At(4151), 4151))!;

    // ── golden: RealmJoin started after the desktop (2026-11-17) ────────────

    private static List<EnrollmentEvent> StartedAfterTheDesktop()
    {
        var events = new List<EnrollmentEvent>
        {
            Declared(At(648.4224), EnrollmentPhase.DeviceSetup),
            Declared(At(664.3060), EnrollmentPhase.AppsDevice),
            Detected(At(735.5644)),
            Declared(At(771.6685), EnrollmentPhase.AccountSetup),
            Desktop(At(1125.1057)),
            Waiting(At(1125.1057), "account_setup_provisioning_complete,realmjoin_resolution", "DesktopArrived"),
            Declared(At(1327.9620), EnrollmentPhase.AppsUser),
            Waiting(At(1329.7625), "realmjoin_resolution"),
            PhaseChanged(At(1807.8046), 0, 100),
        };
        var packages = new (double At, string Scope)[]
        {
            (1878.9879, "machine"), (2047.7840, "machine"), (2127.2193, "machine"), (2168.0437, "user"),
            (2204.1235, "machine"), (2307.7939, "machine"), (2319.1124, "machine"), (2338.8090, "user"),
            (3221.9261, "machine"), (3782.4712, "machine"), (3786.6155, "user"), (3843.8939, "machine"),
            (4010.5980, "machine"), (4048.3044, "machine"), (4062.3593, "user"), (4098.3902, "machine"),
            (4105.8494, "machine"), (4121.7415, "machine"), (4145.7754, "machine"),
        };
        for (var i = 0; i < packages.Length; i++)
            events.Add(PackageCompleted(At(packages[i].At), $"package-{i + 1:00}", packages[i].Scope));
        events.AddRange(new[]
        {
            PhaseChanged(At(4145.9960), 100, 110),
            Resolved(At(4146)),
            Finalizing(4146),
            Complete(4151),
            Evt(At(4151), "enrollment_complete"),
        });
        return InTimeOrder(events);
    }

    [Fact]
    public void StartedAfterTheDesktop_WaitsUntilTheFirstPhase_ThenRuns()
    {
        var b = TimeAttributionCalculator.Compute(Input(StartedAfterTheDesktop(), At(4151), 4151))!;

        AssertExactPartition(b);
        Assert.Equal(663, Total(b, TimeAttributionSegments.DevicePrep));
        Assert.Equal(107, Total(b, TimeAttributionSegments.EspApps));
        Assert.Equal(353 + 5, Total(b, TimeAttributionSegments.IdentityHello));
        Assert.Equal(202, Total(b, TimeAttributionSegments.DesktopHandoff));
        Assert.Equal(1, Total(b, TimeAttributionSegments.UserEsp));                       // was 2818 before v6
        Assert.Equal(478, Total(b, TimeAttributionSegments.WaitingForRealmJoin));
        Assert.Equal(2338, Total(b, TimeAttributionSegments.RealmJoin));
        Assert.Equal(4, b.UnattributedSeconds);

        var rj = b.RealmJoin!;
        Assert.Equal(RealmJoinOutcomes.Completed, rj.Outcome);
        Assert.Equal(478, rj.WaitSeconds);
        Assert.Equal(2338, rj.RunSeconds);
        Assert.Equal(At(1807.8046), rj.StartedUtc);
        Assert.Equal(At(4146), rj.EndedUtc);
        Assert.Equal(19, rj.CompletedPackages);
    }

    // ── golden: self-deploying, 22 packages, a long standby (2026-12-16) ────

    private static List<EnrollmentEvent> SelfDeploying()
    {
        var events = new List<EnrollmentEvent>
        {
            Declared(At(77.7059), EnrollmentPhase.DeviceSetup),
            Declared(At(90.3121), EnrollmentPhase.AppsDevice),
            Detected(At(486.7828)),
            Waiting(At(810.0223), "desktop_arrival,realmjoin_resolution"),
            Desktop(At(10034.8207)),
            Waiting(At(10034.8207), "realmjoin_resolution", "DesktopArrived"),
            Declared(At(10083.8242), EnrollmentPhase.AccountSetup),
            PhaseChanged(At(10085.2460), 0, 100),
            Declared(At(10092.4706), EnrollmentPhase.AppsUser),
        };
        var packages = new[]
        {
            10121.9174, 10149.8269, 10447.0249, 10474.1531, 10483.8110, 10577.1770, 10582.8452, 10654.2275,
            10696.3482, 10720.8607, 11259.3840, 11287.1681, 11323.4276, 11358.8942, 11388.4637, 11393.9846,
            11403.4446, 11406.8792, 11412.1442, 11417.1050, 11421.9995, 11451.9304,
        };
        for (var i = 0; i < packages.Length; i++)
            events.Add(PackageCompleted(At(packages[i]), $"package-{i + 1:00}"));
        events.AddRange(new[]
        {
            PhaseChanged(At(11452.9821), 100, 110),
            Resolved(At(11453)),
            Finalizing(11453),
            Complete(11458),
            Evt(At(11458), "enrollment_complete"),
        });
        return InTimeOrder(events);
    }

    [Fact]
    public void SelfDeploying_TheWaitAtTheDesktopAndTheDeploymentReplaceTheUserPart()
    {
        var b = TimeAttributionCalculator.Compute(Input(SelfDeploying(), At(11458), 11458))!;

        AssertExactPartition(b);
        Assert.Equal(89, Total(b, TimeAttributionSegments.DevicePrep));
        Assert.Equal(9944, Total(b, TimeAttributionSegments.EspApps));
        Assert.Equal(50, Total(b, TimeAttributionSegments.WaitingForRealmJoin));
        Assert.Equal(1367, Total(b, TimeAttributionSegments.RealmJoin));
        // Desktop, Hello and the user part ran inside the wait and the deployment (v5: 49 + 8 + 1360).
        Assert.Equal(0, Total(b, TimeAttributionSegments.DesktopHandoff));
        Assert.Equal(0, Total(b, TimeAttributionSegments.UserEsp));
        Assert.Equal(5, Total(b, TimeAttributionSegments.IdentityHello));
        Assert.Equal(3, b.UnattributedSeconds);

        var rj = b.RealmJoin!;
        Assert.Equal(RealmJoinOutcomes.Completed, rj.Outcome);
        Assert.Equal(At(10034.8207), rj.EverythingElseDoneUtc);
        Assert.Equal(22, rj.CompletedPackages);
    }

    // ── golden: pre-provisioning, RealmJoin in the user part (2026-12-10/16) ──

    [Fact]
    public void WhiteGlove_RealmJoinRunsInThePartTwoWindow_ThePauseIsNeverAttributed()
    {
        var resumedAt = new DateTime(2026, 1, 17, 9, 30, 0, DateTimeKind.Utc);
        DateTime Part2(double seconds) => At(seconds, resumedAt);

        var events = InTimeOrder(new[]
        {
            Declared(At(91.2349), EnrollmentPhase.DeviceSetup),
            Declared(At(104.5656), EnrollmentPhase.AppsDevice),
            Detected(At(157.3918)),
            Evt(At(181), "whiteglove_part1_complete"),
            // Part 2: the agent restarts twice before the user part begins.
            Detected(Part2(21.7451)),
            Detected(Part2(48.3553)),
            Declared(Part2(174.0333), EnrollmentPhase.DeviceSetup),
            Declared(Part2(192.4005), EnrollmentPhase.AccountSetup),
            Waiting(Part2(202.0215), "account_setup_provisioning_complete,hello_resolution,desktop_arrival,realmjoin_resolution", "EspExiting:GuardBlocked"),
            Desktop(Part2(233.9265)),
            Waiting(Part2(233.9265), "account_setup_provisioning_complete,hello_resolution,realmjoin_resolution", "DesktopArrived"),
            Declared(Part2(341.4119), EnrollmentPhase.AppsUser),
            Waiting(Part2(342.9839), "hello_resolution,realmjoin_resolution"),
            Waiting(Part2(435.6910), "realmjoin_resolution"),
            PhaseChanged(Part2(468.3822), 0, 100),
            PhaseChanged(Part2(875.2629), 100, 110),
            Resolved(Part2(875.2629)),
            Declared(Part2(875.2629), EnrollmentPhase.FinalizingSetup),
            Declared(Part2(880.2629), EnrollmentPhase.Complete),
            Evt(Part2(880.2629), "enrollment_complete"),
        });

        var b = TimeAttributionCalculator.Compute(Input(events, Part2(880.2629), 1061, wg: true, resumedAt: resumedAt))!;

        AssertExactPartition(b);
        Assert.Equal(TimeAttributionFlags.None, b.QualityFlags & TimeAttributionFlags.WhiteGloveAnchorsIncomplete);
        Assert.Equal(91 + 13 + 18, Total(b, TimeAttributionSegments.DevicePrep));
        Assert.Equal(76, Total(b, TimeAttributionSegments.EspApps));
        Assert.Equal(41 + 5, Total(b, TimeAttributionSegments.IdentityHello));
        Assert.Equal(107, Total(b, TimeAttributionSegments.DesktopHandoff));
        Assert.Equal(94, Total(b, TimeAttributionSegments.UserEsp));                      // was 533 before v6
        Assert.Equal(32, Total(b, TimeAttributionSegments.WaitingForRealmJoin));
        Assert.Equal(406, Total(b, TimeAttributionSegments.RealmJoin));
        Assert.Equal(178, b.UnattributedSeconds);                                         // part 2 before its first declaration
        Assert.All(b.Segments.Where(s => s.SegmentKey is TimeAttributionSegments.WaitingForRealmJoin or TimeAttributionSegments.RealmJoin),
            s => Assert.True(s.StartUtc >= resumedAt));

        var rj = b.RealmJoin!;
        Assert.Equal(RealmJoinOutcomes.Completed, rj.Outcome);
        Assert.Equal(At(157.3918), rj.DetectedUtc);                                       // the first detection, in part 1
    }

    // ── the rules behind the fixtures ───────────────────────────────────────

    /// <summary>Device ESP, the user part, everything else done at second 1800; each test adds RealmJoin and the end.</summary>
    private static List<EnrollmentEvent> UserDriven(params EnrollmentEvent[] rest)
    {
        var events = new List<EnrollmentEvent>
        {
            Declared(At(0), EnrollmentPhase.DeviceSetup),
            Detected(At(60)),
            Declared(At(120), EnrollmentPhase.AppsDevice),
            Declared(At(600), EnrollmentPhase.AccountSetup),
            Desktop(At(900)),
            Declared(At(1200), EnrollmentPhase.AppsUser),
            Waiting(At(1800), "realmjoin_resolution"),
        };
        events.AddRange(rest);
        return InTimeOrder(events);
    }

    [Fact]
    public void StartedBeforeEverythingElseWasDone_NoWait_TheRunCountsFromThatMoment()
    {
        // What RealmJoin did before minute 30 ran alongside Intune and stays User ESP.
        var events = UserDriven(PhaseChanged(At(1500), 0, 100), Resolved(At(2400)), Finalizing(2400), Complete(2410));

        var b = TimeAttributionCalculator.Compute(Input(events, At(2410), 2410))!;

        AssertExactPartition(b);
        Assert.Equal(600, Total(b, TimeAttributionSegments.UserEsp));
        Assert.Equal(0, Total(b, TimeAttributionSegments.WaitingForRealmJoin));
        Assert.Equal(600, Total(b, TimeAttributionSegments.RealmJoin));
        Assert.Equal(RealmJoinOutcomes.Completed, b.RealmJoin!.Outcome);
        Assert.Equal(0, b.RealmJoin.WaitSeconds);
        Assert.Equal(600, b.RealmJoin.RunSeconds);
    }

    [Fact]
    public void WithoutAnEnd_BothRunToTheSessionEnd_TheOutcomeIsUnknown()
    {
        // Field: RealmJoin ran, the agent's window was extended, the session ended first.
        var events = UserDriven(PhaseChanged(At(2000), 0, 101));

        var b = TimeAttributionCalculator.Compute(Input(events, At(2600), 2600))!;

        AssertExactPartition(b);
        Assert.Equal(200, Total(b, TimeAttributionSegments.WaitingForRealmJoin));
        Assert.Equal(600, Total(b, TimeAttributionSegments.RealmJoin));
        Assert.Equal(RealmJoinOutcomes.Unknown, b.RealmJoin!.Outcome);
        Assert.Null(b.RealmJoin.EndedUtc);
    }

    [Fact]
    public void AbortedFirstDeployment_EndsTheRun()
    {
        var events = UserDriven(
            PhaseChanged(At(1900), 0, 101), PhaseChanged(At(2300), 101, 210), FirstDeploymentIncomplete(At(2300)),
            Finalizing(2300), Complete(2310));

        var b = TimeAttributionCalculator.Compute(Input(events, At(2310), 2310))!;

        AssertExactPartition(b);
        Assert.Equal(100, Total(b, TimeAttributionSegments.WaitingForRealmJoin));
        Assert.Equal(400, Total(b, TimeAttributionSegments.RealmJoin));
        Assert.Equal(RealmJoinOutcomes.FirstDeploymentIncomplete, b.RealmJoin!.Outcome);
    }

    [Fact]
    public void TimeoutAfterTheStart_IsTimedOut()
    {
        var events = UserDriven(
            PhaseChanged(At(1900), 0, 100), TimedOut(At(5400), lastSeenPhase: 100, tracked: 4, completed: 3),
            Finalizing(5400), Complete(5405));

        var b = TimeAttributionCalculator.Compute(Input(events, At(5405), 5405))!;

        AssertExactPartition(b);
        Assert.Equal(100, Total(b, TimeAttributionSegments.WaitingForRealmJoin));
        Assert.Equal(3500, Total(b, TimeAttributionSegments.RealmJoin));
        Assert.Equal(RealmJoinOutcomes.TimedOut, b.RealmJoin!.Outcome);
    }

    [Fact]
    public void StartAfterTheTimeout_IsNotStarted_AndNeverARun()
    {
        var events = UserDriven(TimedOut(At(3660), lastSeenPhase: 0), Finalizing(3660), PhaseChanged(At(3700), 0, 100), Complete(3800));

        var b = TimeAttributionCalculator.Compute(Input(events, At(3800), 3800))!;

        AssertExactPartition(b);
        Assert.Equal(1860, Total(b, TimeAttributionSegments.WaitingForRealmJoin));
        Assert.Equal(0, Total(b, TimeAttributionSegments.RealmJoin));
        Assert.Equal(RealmJoinOutcomes.NotStarted, b.RealmJoin!.Outcome);
        Assert.Equal(At(3700), b.RealmJoin.StartedUtc);
    }

    [Fact]
    public void SelfDeployingDeferral_WaitsFromTheDeferralToTheTimeout()
    {
        // Self-deploying: the IME's AccountSetup entry, then neither a desktop nor a user part. The
        // device-only ESP deadline finds RealmJoin open and defers the end; RealmJoin never begins.
        var events = InTimeOrder(new[]
        {
            Declared(At(0), EnrollmentPhase.DeviceSetup),
            Detected(At(60)),
            Declared(At(120), EnrollmentPhase.AppsDevice),
            Declared(At(600), EnrollmentPhase.AccountSetup),
            Waiting(At(900), "realmjoin_resolution", "DeadlineFired:device_only_esp_detection:RealmJoinGateClosed"),
            TimedOut(At(3660), lastSeenPhase: 0),
            Finalizing(3660),
            Complete(3660),
            Evt(At(3660), "enrollment_complete", data: new() { ["trigger"] = "DeadlineFired:realmjoin_timeout:SelfDeployingDeferred" }),
        });

        var b = TimeAttributionCalculator.Compute(Input(events, At(3660), 3660))!;

        AssertExactPartition(b);
        Assert.Equal(120, Total(b, TimeAttributionSegments.DevicePrep));
        Assert.Equal(480, Total(b, TimeAttributionSegments.EspApps));
        Assert.Equal(300, Total(b, TimeAttributionSegments.IdentityHello));
        Assert.Equal(2760, Total(b, TimeAttributionSegments.WaitingForRealmJoin));
        Assert.Equal(0, Total(b, TimeAttributionSegments.RealmJoin));
        Assert.Equal(0, b.UnattributedSeconds);
        var wait = Assert.Single(b.Segments, s => s.SegmentKey == TimeAttributionSegments.WaitingForRealmJoin);
        Assert.Equal((At(900), At(3660)), (wait.StartUtc, wait.EndUtc));

        var rj = b.RealmJoin!;
        Assert.Equal(RealmJoinOutcomes.NotStarted, rj.Outcome);
        Assert.Equal(At(900), rj.EverythingElseDoneUtc);
        Assert.Null(rj.StartedUtc);
        Assert.Equal(At(3660), rj.EndedUtc);
        Assert.Equal(2760, rj.WaitSeconds);
        Assert.Equal(0, rj.RunSeconds);

        // Without the deferral's report the whole wait stays in identity_hello.
        var withoutReport = TimeAttributionCalculator.Compute(
            Input(InTimeOrder(events.Where(e => e.EventType != "completion_waiting")), At(3660), 3660))!;
        Assert.Equal(3060, Total(withoutReport, TimeAttributionSegments.IdentityHello));
        Assert.Equal(0, Total(withoutReport, TimeAttributionSegments.WaitingForRealmJoin));
    }

    [Fact]
    public void DetectionAfterAnAgentRestart_CarriesTheRunningPhase()
    {
        // The first agent run's phase change was not uploaded; the next run detects RealmJoin at 101.
        var events = UserDriven(Detected(At(2100), phase: 101), Resolved(At(2700)), Finalizing(2700), Complete(2705));

        var b = TimeAttributionCalculator.Compute(Input(events, At(2705), 2705))!;

        AssertExactPartition(b);
        Assert.Equal(300, Total(b, TimeAttributionSegments.WaitingForRealmJoin));
        Assert.Equal(600, Total(b, TimeAttributionSegments.RealmJoin));
        Assert.Equal(At(2100), b.RealmJoin!.StartedUtc);
        Assert.Equal(At(60), b.RealmJoin.DetectedUtc);
    }

    [Fact]
    public void AnEndBeforeEverythingElseWasDone_BelongsToAnEarlierWait()
    {
        // A timeout before the report, RealmJoin detected again after a restart, resolved later.
        var events = UserDriven(
            TimedOut(At(1000), lastSeenPhase: 0), Detected(At(1700)), PhaseChanged(At(2000), 0, 100), Resolved(At(2500)),
            Finalizing(2500), Complete(2505));

        var b = TimeAttributionCalculator.Compute(Input(events, At(2505), 2505))!;

        AssertExactPartition(b);
        Assert.Equal(200, Total(b, TimeAttributionSegments.WaitingForRealmJoin));
        Assert.Equal(500, Total(b, TimeAttributionSegments.RealmJoin));
        Assert.Equal(RealmJoinOutcomes.Completed, b.RealmJoin!.Outcome);
        Assert.Equal(At(2500), b.RealmJoin.EndedUtc);
    }

    [Fact]
    public void OnlyTheExactReportCounts_AnyOtherMissingPrerequisiteKeepsWaiting()
    {
        // The agent joins the list with "," or ", ".
        var events = InTimeOrder(new[]
        {
            Declared(At(0), EnrollmentPhase.DeviceSetup),
            Detected(At(60)),
            Declared(At(120), EnrollmentPhase.AccountSetup),
            Waiting(At(600), "hello_resolution, realmjoin_resolution"),
            Waiting(At(700), " realmjoin_resolution"),
            PhaseChanged(At(800), 0, 100),
            PhaseChanged(At(900), 100, 110),
            Resolved(At(900)),
            Finalizing(900),
            Complete(905),
        });

        var b = TimeAttributionCalculator.Compute(Input(events, At(905), 905))!;

        AssertExactPartition(b);
        Assert.Equal(At(700), b.RealmJoin!.EverythingElseDoneUtc);
        Assert.Equal(100, Total(b, TimeAttributionSegments.WaitingForRealmJoin));
        Assert.Equal(100, Total(b, TimeAttributionSegments.RealmJoin));
    }

    [Fact]
    public void Packages_CountOncePerScopeAndId()
    {
        var events = UserDriven(
            PhaseChanged(At(1900), 0, 100),
            PackageCompleted(At(1950), "package-a"),
            PackageCompleted(At(2000), "package-a"),
            PackageCompleted(At(2050), "package-a", "user"),
            PackageCompleted(At(2100), "package-b"),
            Resolved(At(2200)),
            Finalizing(2200),
            Complete(2205));

        var b = TimeAttributionCalculator.Compute(Input(events, At(2205), 2205))!;

        Assert.Equal(3, b.RealmJoin!.CompletedPackages);
    }

    [Fact]
    public void OverlapWithTheOobeUpdate_RealmJoinTakesTheSecondsAndNoneCountsTwice()
    {
        // No field session shows this overlap; if one ever does, RealmJoin's cut wins and no second
        // counts twice.
        var events = InTimeOrder(new[]
        {
            Declared(At(0), EnrollmentPhase.DeviceSetup),
            Detected(At(30)),
            Declared(At(120), EnrollmentPhase.AppsDevice),
            Evt(At(1200), "esp_exiting"),
            Evt(At(1202), "oobe_update_page", data: new() { ["cxhEvent"] = "page_started", ["page"] = "OobeNDUP" }),
            Waiting(At(1230), "realmjoin_resolution", "DeadlineFired:hello_safety:RealmJoinGateClosed"),
            Evt(At(1240), "oobe_update_page", data: new() { ["cxhEvent"] = "event_name", ["name"] = "ExpeditedUpdate_commitExpeditionDownloadInstallAsyncSucceeded" }),
            PhaseChanged(At(1245), 0, 100),
            Evt(At(1250), "oobe_update_page", data: new() { ["cxhEvent"] = "page_stopped", ["page"] = "OobeNDUP", ["result"] = "success" }),
            Declared(At(1260), EnrollmentPhase.AccountSetup),
            Resolved(At(1500)),
            Finalizing(1500),
            Complete(1510),
        });

        var b = TimeAttributionCalculator.Compute(Input(events, At(1510), 1510))!;

        AssertExactPartition(b);
        Assert.Equal(1082, Total(b, TimeAttributionSegments.EspApps));
        Assert.Equal(28, Total(b, TimeAttributionSegments.OsUpdate));                     // page start → everything else done
        Assert.Equal(15, Total(b, TimeAttributionSegments.WaitingForRealmJoin));
        Assert.Equal(255, Total(b, TimeAttributionSegments.RealmJoin));
        Assert.Equal(10, Total(b, TimeAttributionSegments.IdentityHello));               // Finalizing → Complete only
    }
}
