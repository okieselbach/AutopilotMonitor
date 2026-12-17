using System;
using System.Collections.Generic;

namespace AutopilotMonitor.Shared.Models
{
    /// <summary>
    /// Canonical segment keys for the F1 time-attribution partition (insights spec §F1).
    /// A segment may comprise multiple spans (e.g. identity_hello covers the AccountSetup
    /// span AND the FinalizingSetup/Hello-wait span; WhiteGlove sessions split every segment
    /// across two observation windows).
    /// </summary>
    public static class TimeAttributionSegments
    {
        /// <summary>Session start → first ESP apps-phase entry (Start/DevicePreparation/DeviceSetup phases).</summary>
        public const string DevicePrep = "device_prep";

        /// <summary>Device-scope ESP apps phase (EnrollmentPhase.AppsDevice spans).</summary>
        public const string EspApps = "esp_apps";

        /// <summary>
        /// The OOBE quality update (D-310): from the start of the update page that worked on an
        /// update — or, when the agent started after the page, from the update's first evidence —
        /// to the last update evidence before the user is back: download, install, the restarts
        /// and the servicing after them. Takes the time from the phase segment it overlaps; one
        /// <see cref="OsUpdateSpan"/> per interval names the packages and the outcome.
        /// </summary>
        public const string OsUpdate = "os_update";

        /// <summary>
        /// After an OOBE update that restarted the device: from the update's end to the first
        /// evidence of the user (desktop, Hello wizard, user ESP apps) — the restart signed the
        /// user out, so this is the time until someone signs in again.
        /// </summary>
        public const string AwaitingSignIn = "awaiting_sign_in";

        /// <summary>Identity / sign-in / Windows Hello (AccountSetup + FinalizingSetup spans).</summary>
        public const string IdentityHello = "identity_hello";

        /// <summary>User-scope ESP apps phase (EnrollmentPhase.AppsUser spans), when present.</summary>
        public const string UserEsp = "user_esp";

        /// <summary>
        /// Everything else the enrollment waited for is done and RealmJoin has not begun (v6,
        /// D-512): from the first <c>completion_waiting</c> whose missing set is exactly
        /// <c>realmjoin_resolution</c> to RealmJoin's first deployment phase (100 or above), or to
        /// RealmJoin's end when it never began. Takes the time from the phase segment it overlaps;
        /// <see cref="SessionTimeBreakdown.RealmJoin"/> names the outcome.
        /// </summary>
        public const string WaitingForRealmJoin = "waiting_for_realmjoin";

        /// <summary>
        /// RealmJoin deploys after everything else is done (v6, D-512): from its first deployment
        /// phase, or from the moment only RealmJoin was left when it began earlier, to its end —
        /// phase 110, the release after an aborted first deployment or the agent's timeout — or the
        /// session end. What RealmJoin does before everything else is done runs alongside Intune
        /// and stays in the phase segment.
        /// </summary>
        public const string RealmJoin = "realmjoin";

        /// <summary>Last phase exit (desktop_arrived / Complete declaration) → terminal timestamp.</summary>
        public const string DesktopHandoff = "desktop_handoff";

        /// <summary>
        /// Explicit remainder — time inside the observation window(s) no observed signal
        /// accounts for. Reported, never redistributed (truthfulness rule 2: the partition
        /// is exact and never normalized to 100 %).
        /// </summary>
        public const string Unattributed = "unattributed";
    }

    /// <summary>
    /// Data-quality flags for a <see cref="SessionTimeBreakdown"/> (truthfulness rule 7:
    /// problems flag the record and exclude it from fleet aggregates with a disclosed count,
    /// rather than silently skewing them).
    /// </summary>
    [Flags]
    public enum TimeAttributionFlags
    {
        None = 0,

        /// <summary>At least one anchor/interval was dropped for going backward in time or falling outside the observation window.</summary>
        ClockSkewDropped = 1,

        /// <summary>The agent started late (<c>agent_late_start</c>): early phases are underobserved; excluded from fleet segment medians.</summary>
        PartialObservation = 2,

        /// <summary>No <c>esp_config_detected</c> tracking lists observed — per-app blocking membership is entirely unknown.</summary>
        BlockingSetUnknown = 4,

        /// <summary>The tracking lists hit the 50-per-category emission cap — positive evidence is incomplete.</summary>
        BlockingSetTruncated = 8,

        /// <summary>
        /// WhiteGlove window boundaries rest on fallback anchors (no <c>whiteglove_part1_complete</c>
        /// event, missing ResumedAt, or a derived part-1 length that contradicts the stored
        /// combined duration) — the two-window split is best-effort rather than event-anchored.
        /// </summary>
        WhiteGloveAnchorsIncomplete = 16,

        /// <summary>
        /// The device carries state from a previous enrollment (<c>historic_ime_replay_detected</c>:
        /// the IME log on disk predates this enrollment by more than the staleness threshold — the
        /// machine was re-enrolled without a wipe). Pre-installed apps then complete as instant
        /// detections, which pulls the phase anchors far ahead of the real ESP page (session
        /// f475e697: the AccountSetup anchor fired 6.5 min before device setup actually finished),
        /// so the segment durations misrepresent the enrollment.
        /// </summary>
        PriorEnrollmentResidue = 32
    }

    /// <summary>
    /// Interpretation helpers for <see cref="TimeAttributionFlags"/>. The duration mask lives
    /// here as a const rather than as a composite enum member on purpose: the wire format
    /// serializes flag combinations as comma-joined member names (the web splits that string),
    /// and a composite member would hijack ToString for combinations that happen to equal it.
    /// </summary>
    public static class TimeAttributionFlagQuality
    {
        /// <summary>
        /// Flags that make the SEGMENT DURATIONS themselves untrustworthy — dropped anchors,
        /// underobserved early phases, best-effort WhiteGlove window boundaries, phase anchors
        /// distorted by prior-enrollment residue. Only these
        /// exclude a breakdown from fleet segment statistics. The blocking-set flags
        /// (<see cref="TimeAttributionFlags.BlockingSetUnknown"/> / BlockingSetTruncated) say
        /// nothing about the measured spans — they only limit per-app blocking evidence, which
        /// is positive-evidence-based anyway (unknown contributes no intervals). Gating fleet
        /// stats on ANY flag starved the aggregates in production (2026-07-27: 903/1000
        /// breakdowns carried BlockingSetUnknown → CleanSessionCount 12 vs 331 excluded).
        /// </summary>
        public const TimeAttributionFlags DurationCriticalFlags =
            TimeAttributionFlags.ClockSkewDropped |
            TimeAttributionFlags.PartialObservation |
            TimeAttributionFlags.WhiteGloveAnchorsIncomplete |
            TimeAttributionFlags.PriorEnrollmentResidue;

        /// <summary>True when the breakdown's segment durations are unfit for fleet statistics.</summary>
        public static bool ExcludesFromFleetStats(TimeAttributionFlags flags)
            => (flags & DurationCriticalFlags) != TimeAttributionFlags.None;
    }

    /// <summary>One contiguous attributed span inside an observation window.</summary>
    public class TimeAttributionSpan
    {
        /// <summary>Segment key — one of the <see cref="TimeAttributionSegments"/> constants (never "unattributed": the remainder is a scalar, not a span claim).</summary>
        public string SegmentKey { get; set; } = string.Empty;

        public DateTime StartUtc { get; set; }
        public DateTime EndUtc { get; set; }

        /// <summary>Whole seconds (floored). The sub-second dust lands in the unattributed remainder — never invented into a segment.</summary>
        public int Seconds { get; set; }
    }

    /// <summary>
    /// Install interval of one ESP-blocking app, measured from EVENT timestamps
    /// (first started/download event → last terminal event; source-data audit Q1 forbids the
    /// agent payload timing, which freezes at the first terminal state across IME retries).
    /// </summary>
    public class BlockingAppInterval
    {
        public string AppId { get; set; } = string.Empty;
        public string AppName { get; set; } = string.Empty;
        public DateTime StartUtc { get; set; }
        public DateTime EndUtc { get; set; }
        public int Seconds { get; set; }
    }

    /// <summary>
    /// One observed reboot outage: the gap between the last pre-reboot event and the first
    /// post-reboot event, located via the <c>lastBootUtc</c> payload (audit Q7: the
    /// <c>system_reboot_detected</c> event itself is detection-time-stamped by the NEXT agent
    /// run and is never used as the reboot moment).
    /// </summary>
    public class RebootSpan
    {
        public DateTime StartUtc { get; set; }
        public DateTime EndUtc { get; set; }
        public int Seconds { get; set; }

        /// <summary>Segment the reboot started in (<see cref="TimeAttributionSegments"/> key, or "unattributed" when it began in an unattributed hole).</summary>
        public string SegmentKey { get; set; } = string.Empty;
    }

    /// <summary>
    /// One completed sleep episode observed during the session (<c>system_sleep_episode</c>
    /// payload — <c>enteredAt</c>/<c>exitedAt</c> are the authoritative instants, never the
    /// event's own timestamp, which is stamped at wake and may be clamped). Cross-cutting
    /// annotation like <see cref="RebootSpan"/>: sleep overlaps the segment it started in and is
    /// NOT part of the wall-clock partition — the session really took that long; the span
    /// explains where the time went.
    /// </summary>
    public class SleepSpan
    {
        public DateTime StartUtc { get; set; }
        public DateTime EndUtc { get; set; }
        public int Seconds { get; set; }

        /// <summary>Segment the episode started in (<see cref="TimeAttributionSegments"/> key, or "unattributed").</summary>
        public string SegmentKey { get; set; } = string.Empty;

        /// <summary>Episode kind from the agent payload: "sleep", "hibernate" or "modern_standby".</summary>
        public string Kind { get; set; } = string.Empty;
    }

    /// <summary>
    /// One OOBE quality update behind an <see cref="TimeAttributionSegments.OsUpdate"/> span
    /// (D-310) — the interval and what the evidence names. Annotation like
    /// <see cref="RebootSpan"/>; the partition itself is in <see cref="SessionTimeBreakdown.Segments"/>.
    /// </summary>
    public class OsUpdateSpan
    {
        public DateTime StartUtc { get; set; }
        public DateTime EndUtc { get; set; }

        /// <summary>In-window seconds of the interval.</summary>
        public int Seconds { get; set; }

        /// <summary>KB numbers of the packages that reached "Installed" in the interval ("KB5129195"), in order of first appearance; empty when none did or no package named one.</summary>
        public List<string> Kbs { get; set; } = new List<string>();

        /// <summary>KB numbers of the packages Windows serviced in the interval without reaching "Installed" (for example only staged before a failed download).</summary>
        public List<string> NotInstalledKbs { get; set; } = new List<string>();

        /// <summary>How the update ended — one of <see cref="OsUpdateOutcomes"/>; the latest outcome evidence in the interval decides.</summary>
        public string Outcome { get; set; } = OsUpdateOutcomes.Unknown;

        /// <summary>Restarts that began inside the interval.</summary>
        public int RebootCount { get; set; }
    }

    /// <summary>
    /// Outcome of an OOBE quality update (<see cref="OsUpdateSpan.Outcome"/>), decided by the
    /// latest outcome evidence in its interval. Exported to the portal via shared-manifests.json.
    /// </summary>
    public static class OsUpdateOutcomes
    {
        /// <summary>A package reached "Installed", or the update page reported the install as succeeded.</summary>
        public const string Installed = "installed";

        /// <summary>The update page or servicing reported the download or install as failed.</summary>
        public const string Failed = "failed";

        /// <summary>Someone selected Skip on the update page; the update was not installed.</summary>
        public const string Skipped = "skipped";

        /// <summary>No outcome evidence before the interval ended (for example the session ended first).</summary>
        public const string Unknown = "unknown";

        public static readonly string[] All = { Installed, Failed, Skipped, Unknown };
    }

    /// <summary>
    /// RealmJoin in one session (v6, D-512): what the <see cref="TimeAttributionSegments.WaitingForRealmJoin"/>
    /// and <see cref="TimeAttributionSegments.RealmJoin"/> spans hold and how RealmJoin ended. Annotation
    /// like <see cref="OsUpdateSpan"/>; the partition itself is in <see cref="SessionTimeBreakdown.Segments"/>.
    /// </summary>
    public class RealmJoinAttribution
    {
        /// <summary>How RealmJoin ended — one of <see cref="RealmJoinOutcomes"/>.</summary>
        public string Outcome { get; set; } = RealmJoinOutcomes.Unknown;

        /// <summary>Seconds of the <see cref="TimeAttributionSegments.WaitingForRealmJoin"/> spans; 0 without a wait.</summary>
        public int WaitSeconds { get; set; }

        /// <summary>Seconds of the <see cref="TimeAttributionSegments.RealmJoin"/> spans; 0 when RealmJoin was done before everything else or never began.</summary>
        public int RunSeconds { get; set; }

        /// <summary>When the agent first found RealmJoin on the device.</summary>
        public DateTime? DetectedUtc { get; set; }

        /// <summary>
        /// When everything else was done and only RealmJoin kept the enrollment open; null when the
        /// agent never reported that moment (RealmJoin was done first, ended first, or the agent
        /// predates the report) — the partition is then the phase partition unchanged.
        /// </summary>
        public DateTime? EverythingElseDoneUtc { get; set; }

        /// <summary>RealmJoin's first deployment phase of 100 or above; null when it never began.</summary>
        public DateTime? StartedUtc { get; set; }

        /// <summary>RealmJoin's end (phase 110, the aborted first deployment, or the timeout); null when the session ended first.</summary>
        public DateTime? EndedUtc { get; set; }

        /// <summary>Packages RealmJoin reported finished (installed or failed), each scope and package once.</summary>
        public int CompletedPackages { get; set; }
    }

    /// <summary>
    /// How RealmJoin ended in a session (<see cref="RealmJoinAttribution.Outcome"/>), decided by its first
    /// end after everything else was done. Exported to the portal via shared-manifests.json.
    /// </summary>
    public static class RealmJoinOutcomes
    {
        /// <summary>RealmJoin finished its first deployment (phase 110).</summary>
        public const string Completed = "completed";

        /// <summary>RealmJoin left its first deployment without finishing it (phase 200 or 210 without 110), typically after someone signed in during it.</summary>
        public const string FirstDeploymentIncomplete = "first_deployment_incomplete";

        /// <summary>RealmJoin began, then the agent's wait for it ran out.</summary>
        public const string TimedOut = "timed_out";

        /// <summary>The agent's wait for RealmJoin ran out before RealmJoin began.</summary>
        public const string NotStarted = "not_started";

        /// <summary>The session ended before RealmJoin reached an end.</summary>
        public const string Unknown = "unknown";

        public static readonly string[] All = { Completed, FirstDeploymentIncomplete, TimedOut, NotStarted, Unknown };
    }

    /// <summary>
    /// Per-session enrollment time attribution (F1, insights spec) — an exact partition of the
    /// session's authoritative wall clock into named segments plus an explicit unattributed
    /// remainder. Invariant (unit-enforced): sum of all span seconds + <see cref="UnattributedSeconds"/>
    /// == <see cref="WallClockSeconds"/> == the session's <c>DurationSeconds</c> (which excludes
    /// the WhiteGlove pause by design — never CompletedAt − StartedAt, which diverges in 25 % of
    /// terminal sessions). Computed once at session-terminal processing by
    /// <c>TimeAttributionCalculator</c>; persisted in <c>SessionTimeBreakdowns</c> (F1 PR2).
    /// </summary>
    public class SessionTimeBreakdown
    {
        public string TenantId { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;

        /// <summary>Attribution algorithm version — a definition change bumps this so aggregates never silently mix semantics (truthfulness rule 8).</summary>
        public int AttributionVersion { get; set; }

        /// <summary>
        /// The session's EventCount when this breakdown was computed — the maintenance sweep's
        /// change signal: late or replayed event batches move the session's count, so a mismatch
        /// means the row was computed from an incomplete stream and gets recomputed (Codex
        /// review: the inline terminal compute is one-shot). 0 = row written before this column
        /// existed → recomputed once by the next sweep.
        /// </summary>
        public int EventCountAtCompute { get; set; }

        /// <summary>The session's authoritative DurationSeconds at compute time.</summary>
        public int WallClockSeconds { get; set; }

        /// <summary>Attributed spans, ordered by StartUtc. Multiple spans may share a segment key.</summary>
        public List<TimeAttributionSpan> Segments { get; set; } = new List<TimeAttributionSpan>();

        /// <summary>Exact remainder: <see cref="WallClockSeconds"/> − sum of span seconds.</summary>
        public int UnattributedSeconds { get; set; }

        /// <summary>Total observed reboot outage seconds. Cross-cutting annotation — reboots overlap the segments they occur in and are NOT part of the wall-clock partition.</summary>
        public int RebootSeconds { get; set; }

        public List<RebootSpan> RebootSpans { get; set; } = new List<RebootSpan>();

        /// <summary>Total observed in-window sleep seconds. Cross-cutting annotation like <see cref="RebootSeconds"/> — the wall clock keeps the pause; this discloses it.</summary>
        public int SleepSeconds { get; set; }

        public List<SleepSpan> SleepSpans { get; set; } = new List<SleepSpan>();

        /// <summary>The OOBE quality updates behind the <see cref="TimeAttributionSegments.OsUpdate"/> spans (at most one per observation window).</summary>
        public List<OsUpdateSpan> OsUpdates { get; set; } = new List<OsUpdateSpan>();

        /// <summary>RealmJoin in this session, behind the <see cref="TimeAttributionSegments.WaitingForRealmJoin"/> and <see cref="TimeAttributionSegments.RealmJoin"/> spans; null when the agent never found RealmJoin.</summary>
        public RealmJoinAttribution? RealmJoin { get; set; }

        /// <summary>
        /// Install intervals of ESP-blocking apps (positive-evidence join against the latest
        /// <c>esp_config_detected</c> lists), top 20 by duration. <see cref="BlockingAppCount"/>
        /// carries the uncapped count of matched blocking apps (including those without a
        /// measurable interval, e.g. unobserved start).
        /// </summary>
        public List<BlockingAppInterval> BlockingApps { get; set; } = new List<BlockingAppInterval>();

        /// <summary>Uncapped count of apps matched against the blocking set (see <see cref="BlockingApps"/>).</summary>
        public int BlockingAppCount { get; set; }

        /// <summary>
        /// Overlap-merged union of the blocking-app intervals clipped to the esp_apps spans —
        /// the critical-path occupancy. esp_apps total − occupancy = in-phase wait (provider
        /// stalls, settle, IME idle). Null when the blocking set is unknown (no lists observed):
        /// unknown, not zero.
        /// </summary>
        public int? EspAppsOccupancySeconds { get; set; }

        public TimeAttributionFlags QualityFlags { get; set; }

        /// <summary>Convenience rollup: total seconds per segment key across all spans (unattributed NOT included — read <see cref="UnattributedSeconds"/>).</summary>
        public Dictionary<string, int> GetSegmentTotals()
        {
            var totals = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var span in Segments)
            {
                totals.TryGetValue(span.SegmentKey, out var current);
                totals[span.SegmentKey] = current + span.Seconds;
            }
            return totals;
        }
    }
}
