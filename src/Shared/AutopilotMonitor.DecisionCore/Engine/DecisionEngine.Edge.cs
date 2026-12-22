using System;
using System.Collections.Generic;
using System.Globalization;
using AutopilotMonitor.DecisionCore.Signals;
using AutopilotMonitor.DecisionCore.State;
using AutopilotMonitor.Shared.Models;
using SharedConstants = AutopilotMonitor.Shared.Constants;

namespace AutopilotMonitor.DecisionCore.Engine
{
    // Edge-case handlers: hybrid reboot, ESP terminal failure, system reboot observation.
    // Plan §2.5 / §M3.5.
    public sealed partial class DecisionEngine
    {
        /// <summary>
        /// Handle <see cref="DecisionSignalKind.EspResumed"/>. Emitted by
        /// <c>EspAndHelloTracker</c> after a reboot mid-ESP. The session's stage is preserved
        /// (we were already somewhere in the ESP phase sequence), but the reboot fact is
        /// recorded so downstream classifiers (WhiteGloveSealingClassifier) can factor it in.
        /// A reboot also re-bases an esp-exit-variant AdvisoryCompletion window — see
        /// <see cref="RebaseEspExitVariantAdvisoryWindowOnReboot"/>.
        /// </summary>
        private DecisionStep HandleEspResumedV1(DecisionState state, DecisionSignal signal)
        {
            var nextStep = state.StepIndex + 1;
            var builder = state.ToBuilder()
                .WithStepIndex(nextStep)
                .WithLastAppliedSignalOrdinal(signal.SessionSignalOrdinal);

            // Record the reboot fact on first observation. Subsequent EspResumed signals
            // keep the original timestamp so the hash over SystemRebootUtc is stable.
            if (state.SystemRebootUtc == null)
            {
                builder.SystemRebootUtc = new SignalFact<DateTime>(signal.OccurredAtUtc, signal.SessionSignalOrdinal);
            }

            RecordOobeUpdateRestart(state, builder, signal);
            var rebaseEffects = RebaseEspExitVariantAdvisoryWindowOnReboot(state, builder, signal);

            var newState = builder.Build();
            var transition = BuildTakenTransition(
                before: state,
                signal: signal,
                toStage: state.Stage,
                nextStepIndex: nextStep,
                trigger: nameof(DecisionSignalKind.EspResumed));

            return new DecisionStep(newState, transition, rebaseEffects);
        }

        /// <summary>
        /// Session 1924092e (2026-07-10) — false-positive guard for the esp-exit-variant
        /// <see cref="DeadlineNames.AdvisoryCompletion"/> window. The 1ec8f4c6 dead-end shape
        /// is "the ESP page closed normally and then NOTHING happens on the device". A reboot
        /// observed while that window is armed disproves the shape: the arming exit predates
        /// the reboot, so it was a pre-reboot page close (Device→Account handoff, autologon
        /// restart), not a final exit the user is now staring past. In session 1924092e the
        /// IME logged an AccountSetup phase line pre-sign-in (defaultuser0/AutoLogon frame),
        /// the handoff exit armed the window, and the deadline survived two reboots via state
        /// recovery — then failed the session mid-AccountSetup while apps were actively
        /// installing.
        /// <para>
        /// Session 7443317c (2026-07-10): a pure cancel left the post-AccountSetup dead-end
        /// zone with no resolution-capable deadline and tripped the
        /// <c>session_parked_without_deadline</c> liveness tripwire. So instead of cancelling,
        /// RE-BASE: replace the stale window with a fresh one whose enforcement baselines
        /// (<see cref="AdvisoryArmOrdinalKey"/> / <see cref="AdvisoryArmAppTerminalCountKey"/>)
        /// anchor at the reboot signal. A live enrollment keeps disproving the dead-end at
        /// each fire via <see cref="HasEnforcementProgressSinceArming"/>; a true dead-end
        /// where the user rebooted inside the window now resolves one window later (30–60 min)
        /// instead of idling to the max-lifetime watchdog.
        /// </para>
        /// <para>
        /// The advisory variant (<see cref="DecisionState.EspAdvisoryFailureRecordedUtc"/>
        /// set) is deliberately NOT touched: its anchor is a real ESP terminal failure and
        /// a reboot does not un-happen that failure — the window must still un-defang it.
        /// EXCEPTION (session 4910a5a5, 2026-07-23): when
        /// <see cref="DecisionState.EspAdvisoryFailureResolvedUtc"/> is set the failed
        /// category demonstrably recovered to success — the failure DID un-happen, and a
        /// reboot mid-recovery (ESP continuing into AccountSetup) must re-base the window
        /// exactly like the esp-exit variant instead of letting it fail a live enrollment.
        /// </para>
        /// Returns the effects (cancel + schedule + a fingerprint-bypassing
        /// <c>completion_waiting</c> carrying the re-based due-time, mirroring the
        /// enforcement-progress re-arm site), or an empty array when no esp-exit-variant
        /// window is armed. Mutates <paramref name="builder"/> accordingly.
        /// </summary>
        private DecisionEffect[] RebaseEspExitVariantAdvisoryWindowOnReboot(
            DecisionState state,
            DecisionStateBuilder builder,
            DecisionSignal signal)
        {
            var unresolvedAdvisoryAnchored = state.EspAdvisoryFailureRecordedUtc != null
                && state.EspAdvisoryFailureResolvedUtc == null;
            if (unresolvedAdvisoryAnchored || !HasAdvisoryCompletionDeadline(state))
            {
                return Array.Empty<DecisionEffect>();
            }

            builder.CancelDeadline(DeadlineNames.AdvisoryCompletion);
            var rebasedDeadline = BuildAdvisoryCompletionDeadline(state, signal);
            builder.AddDeadline(rebasedDeadline);

            return new[]
            {
                new DecisionEffect(
                    DecisionEffectKind.CancelDeadline,
                    cancelDeadlineName: DeadlineNames.AdvisoryCompletion),
                new DecisionEffect(DecisionEffectKind.ScheduleDeadline, deadline: rebasedDeadline),
                // Deliberately bypasses BuildCompletionWaitingEffect's fingerprint dedupe:
                // the missing-prerequisites set is unchanged by a reboot, but the re-based
                // resolution due-time is what an operator debugging the session needs on the
                // timeline. Bounded by construction — at most one event per observed reboot
                // signal.
                new DecisionEffect(
                    DecisionEffectKind.EmitEventTimelineEntry,
                    parameters: new Dictionary<string, string>
                    {
                        ["eventType"] = SharedConstants.EventTypes.CompletionWaiting,
                        ["source"] = "DecisionEngine",
                        ["severity"] = "Info",
                        ["immediateUpload"] = "false",
                        ["message"] = "Completion resolution window re-based across reboot: the arming ESP exit predates the reboot",
                        ["missingPrerequisites"] = string.Join(",", BuildMissingCompletionPrerequisites(state)),
                        ["trigger"] = $"{signal.Kind}:AdvisoryRebase",
                        ["stage"] = state.Stage.ToString(),
                        ["resolutionDeadlineDueAtUtc"] = rebasedDeadline.DueAtUtc.ToString("o"),
                    }),
            };
        }

        /// <summary>
        /// Whitelist of <c>parameters</c>-keys that are merged into the audit-trail typed payload
        /// for ESP-failure-related timeline events (PR1, Session 4fa5a2d4). Emitter-metadata
        /// keys like <c>eventType</c>, <c>severity</c>, <c>source</c>, <c>phase</c> are
        /// deliberately NOT in the whitelist — they belong on the event header, not duplicated
        /// into wire-data. Codex review finding #18.
        /// </summary>
        private static readonly string[] FailureContextKeysWhitelist = new[]
        {
            "failureType",
            "errorCode",
            "failedSubcategory",
            "category",
            "espSyncFailureTimeoutMinutes",
            "espAllowContinueAnyway",
            "mayHaveContinuedAnyway",
            "continueAnywayHint",
            "advisoryReason",
            // Session 4910a5a5 — recovery story context.
            "failureRecovered",
            "likelyCulpritApps",
            "likelyCulpritAppCount",
        };

        /// <summary>
        /// Handle <see cref="DecisionSignalKind.EspTerminalFailure"/>. Two paths:
        /// <list type="bullet">
        ///   <item>
        ///   <b>Advisory defang</b> — when the ESP profile permits "Continue anyway"
        ///   (<c>ScenarioObservations.EspAllowContinueAnyway == true</c>) AND
        ///   <see cref="DecisionState.AccountSetupEnteredUtc"/> is already set, the device has
        ///   demonstrably progressed past DeviceSetup. The signal is downgraded to an
        ///   <c>esp_failure_advisory</c> timeline entry, the stage stays unchanged, deadlines
        ///   remain armed, and normal completion paths (Hello/Desktop, IME pattern,
        ///   AccountSetupProvisioningComplete) continue to drive the session. Session 4fa5a2d4
        ///   (2026-05-22) — defangs the 199/202 false-positive failures observed in one
        ///   tenant where ContinueAnyway was on and the device kept progressing.
        ///   </item>
        ///   <item>
        ///   <b>Terminal failure</b> — default path. Transitions to <see cref="SessionStage.Failed"/>
        ///   with <see cref="SessionOutcome.EnrollmentFailed"/>, clears deadlines, and emits
        ///   <c>enrollment_failed</c>. No classifier re-run — ESP terminal failure is definitive.
        ///   </item>
        /// </list>
        /// Duplicates: once <c>EspAdvisoryFailureRecordedUtc</c> is set, subsequent
        /// <c>EspTerminalFailure</c> signals (e.g. from <c>ShellCoreTracker</c> in addition to
        /// <c>ProvisioningStatusTracker</c>) dead-end without effects so the timeline does not
        /// accumulate redundant advisories.
        /// <para>
        /// The terminal-event reason is always the stable enum literal <c>esp_terminal_failure</c>.
        /// Session 9d052230: registry-derived failures additionally carry <c>failureType</c>,
        /// <c>errorCode</c> (HRESULT), <c>failedSubcategory</c>, and <c>category</c> on the signal
        /// payload — those propagate verbatim to the timeline-event parameters so the UI can
        /// render the HRESULT badge + description without re-parsing the ESP statusText.
        /// </para>
        /// </summary>
        private DecisionStep HandleEspTerminalFailureV1(DecisionState state, DecisionSignal signal)
        {
            // After an advisory was recorded: a duplicate EspTerminalFailure from another tracker
            // source may either be a true duplicate (same context, no new info) OR an enrichment
            // (e.g. ShellCoreTracker fired first with sparse payload, then ProvisioningStatusTracker
            // fires later with the registry-derived errorCode/failedSubcategory/category). The two
            // sources can fire in either order (eventlog and registry race). We don't want to
            // drop the richer payload if it arrives second — that would hide the HRESULT and
            // subcategory the UI/KQL need.
            //
            // Gate the enrichment on registry-specific keys ONLY (errorCode/failedSubcategory/
            // category). failureType is posted by BOTH ShellCoreTracker and ProvisioningStatusTracker
            // (their adapters always include it), so a ShellCoreTracker signal arriving AFTER a
            // rich Provisioning advisory would otherwise be misclassified as enrichment and emit
            // a redundant follow-up event.
            if (state.EspAdvisoryFailureRecordedUtc != null)
            {
                var carriesRegistryDetail = signal.Payload != null && (
                    signal.Payload.ContainsKey("errorCode")
                    || signal.Payload.ContainsKey("failedSubcategory")
                    || signal.Payload.ContainsKey("category"));

                if (carriesRegistryDetail)
                {
                    return BuildAdvisoryEnrichmentStep(state, signal);
                }

                var dupNextStep = state.StepIndex + 1;
                var dupState = BumpStepBookkeeping(state, signal);
                var dupTransition = BuildDeadEndTransition(
                    state: state,
                    signal: signal,
                    nextStepIndex: dupNextStep,
                    trigger: nameof(DecisionSignalKind.EspTerminalFailure),
                    deadEndReason: "esp_terminal_failure_advisory_already_recorded");
                return new DecisionStep(dupState, dupTransition, Array.Empty<DecisionEffect>());
            }

            var nextStep = state.StepIndex + 1;

            // Default to the stable enum literal so the timeline-event "reason" is predictable
            // across all sources of EspTerminalFailure. Direct test signals (and any future
            // adapter that wants to override) can still inject a specific reason via payload.
            var reason = signal.Payload != null
                && signal.Payload.TryGetValue("reason", out var r)
                && !string.IsNullOrEmpty(r)
                ? r
                : "esp_terminal_failure";

            // Build parameter bag once — both paths consume it via BuildEspFailureAuditTrail.
            var observations = state.ScenarioObservations;
            var continueAnywayEnabled = observations?.EspAllowContinueAnyway?.Value == true;
            var advisoryEligible = continueAnywayEnabled && state.AccountSetupEnteredUtc != null;

            // Continue-Anyway observation mode (field case 2026-08-08):
            // a Device-phase ESP terminal failure (AccountSetup never entered) is a hard fail
            // by default — the classic advisory gate above requires AccountSetupEnteredUtc.
            // Fleets held at the ESP timeout wall by one slow blocking app then show 100%
            // Failed although the profile allows "Continue anyway" and users demonstrably
            // reach the desktop. When the tenant explicitly opted in
            // (EnableEspContinueAnywayObservation → EspContinueAnywayObservationEnabled
            // observation), defang this case too: arm a 60-min observation window instead of
            // failing immediately. The DAD-validated real-user desktop + the Hello gate then
            // detect the true end (see HandleDesktopArrivedV1's observation completion and
            // the observation branch in HandleAdvisoryCompletionDeadlineFired); an expired
            // window un-defangs to the original esp_terminal_failure. Scope: Classic /
            // Unknown user-driven flows only — WhiteGlove / SelfDeploying / DevicePreparation
            // have no Continue-Anyway user desktop to observe.
            var observationEligible = !advisoryEligible
                && continueAnywayEnabled
                && observations?.EspContinueAnywayObservationEnabled?.Value == true
                && state.AccountSetupEnteredUtc == null
                && IsObservationEligibleScenario(state);

            var parameters = BuildEspFailureParameters(
                signal: signal,
                reason: reason,
                advisoryPath: advisoryEligible || observationEligible,
                observations: observations);

            if (advisoryEligible || observationEligible)
            {
                if (observationEligible)
                {
                    parameters["advisoryReason"] = "esp_failure_defanged_continueanyway_observation";
                }
                return BuildAdvisoryStep(state, signal, nextStep, reason, parameters, observationVariant: observationEligible);
            }

            return BuildFailedStep(state, signal, nextStep, reason, parameters);
        }

        /// <summary>
        /// Scenario gate for the Continue-Anyway observation defang: only Classic (or
        /// still-unclassified) non-pre-provisioning flows qualify. WhiteGlove technician
        /// sessions, SelfDeploying/kiosk profiles and DevicePreparation have no interactive
        /// user who could press "Continue anyway" and produce a real-user desktop, so the
        /// observation window could only ever expire — the immediate hard fail is more
        /// truthful there.
        /// </summary>
        private static bool IsObservationEligibleScenario(DecisionState state)
        {
            var profile = state.ScenarioProfile;
            return (profile.Mode == EnrollmentMode.Unknown || profile.Mode == EnrollmentMode.Classic)
                && profile.PreProvisioningSide == PreProvisioningSide.None
                && state.ScenarioObservations?.RegistrySelfDeployingProfile?.Value != true;
        }

        /// <summary>
        /// Build the advisory-enrichment step that runs when an EspTerminalFailure duplicate
        /// arrives AFTER an advisory was already recorded AND the duplicate carries new
        /// failure-context (failureType/errorCode/failedSubcategory/category). Stage and the
        /// EspAdvisoryFailureRecordedUtc-fact stay unchanged — the first signal's anchor wins.
        /// A second <c>esp_failure_advisory</c> event is emitted carrying the enriched payload
        /// so the timeline / UI gain the registry-derived HRESULT and subcategory detail.
        /// </summary>
        private DecisionStep BuildAdvisoryEnrichmentStep(DecisionState state, DecisionSignal signal)
        {
            var nextStep = state.StepIndex + 1;
            var reason = signal.Payload != null
                && signal.Payload.TryGetValue("reason", out var r)
                && !string.IsNullOrEmpty(r)
                ? r
                : "esp_terminal_failure";

            var parameters = BuildEspFailureParameters(
                signal: signal,
                reason: reason,
                advisoryPath: true,
                observations: state.ScenarioObservations);

            // Override advisoryReason so the timeline can distinguish "first advisory at gate-set"
            // from "later enrichment of the same advisory". Both events share eventType so the
            // UI render path is identical.
            parameters["advisoryReason"] = "esp_failure_advisory_enriched_from_duplicate";

            // Bookkeeping-only state update — the advisory-anchor (EspAdvisoryFailureRecordedUtc)
            // intentionally stays at the first signal's ordinal/UTC.
            var newState = BumpStepBookkeeping(state, signal);

            var transition = BuildTakenTransition(
                before: state,
                signal: signal,
                toStage: state.Stage,
                nextStepIndex: nextStep,
                trigger: nameof(DecisionSignalKind.EspTerminalFailure));

            var effects = new[]
            {
                new DecisionEffect(
                    DecisionEffectKind.EmitEventTimelineEntry,
                    parameters: parameters,
                    typedPayload: BuildEspFailureAuditTrail(
                        postState: newState,
                        decidedStage: state.Stage,
                        trigger: nameof(DecisionSignalKind.EspTerminalFailure),
                        failureReason: reason,
                        parameters: parameters)),
            };

            return new DecisionStep(newState, transition, effects);
        }

        /// <summary>
        /// Resolution window for a completion dead-end. 30 minutes is long enough for the user
        /// to dismiss/leave the ESP page, reach the desktop, and for IME's user-session
        /// processing to settle — and short enough to kill the multi-hour "InProgress until
        /// max-lifetime" tail. Two arming sites share it:
        /// <list type="bullet">
        ///   <item>the advisory-defang path (session 8bc1180f: Apps subcategory failed →
        ///         AccountSetupProvisioningComplete impossible, IME settle probe starved), and</item>
        ///   <item>the guard-blocked post-AccountSetup <c>esp_exiting</c> path (session
        ///         1ec8f4c6: ESP page closes normally — Shell-Core 62407, errorCode=0 — while
        ///         AccountSetup/Apps is still in_progress; no failure ever fires, same dead-end,
        ///         see <c>HandleEspExitingV1</c>).</item>
        /// </list>
        /// </summary>
        private static readonly TimeSpan s_advisoryCompletionWindow = TimeSpan.FromMinutes(30);

        /// <summary>
        /// Observation window for the Continue-Anyway observation defang (Device-phase ESP
        /// terminal failure, tenant opt-in — see <c>HandleEspTerminalFailureV1</c>). Longer
        /// than <see cref="s_advisoryCompletionWindow"/> because the user must first notice
        /// the failure screen, press "Continue anyway", sign in and reach the desktop —
        /// or press "Try again" and let the ESP re-run the whole device phase. Fixed 60 min
        /// (user decision 2026-08-08): well under the agent max lifetime, and every observed
        /// session still gets a terminal verdict when the window expires.
        /// </summary>
        private static readonly TimeSpan s_observationCompletionWindow = TimeSpan.FromMinutes(60);

        /// <summary>
        /// Arming-time baseline keys carried on the AdvisoryCompletion deadline's
        /// <see cref="ActiveDeadline.FiresPayload"/> (session 1924092e enforcement-progress
        /// guard). The baselines live on the deadline — not on <see cref="DecisionState"/>
        /// facts — because they are meaningful only relative to a specific arming: replay
        /// reconstructs them deterministically and the snapshot serializer round-trips the
        /// payload with the deadline. Deadlines armed by pre-fix agents lack the keys; the
        /// progress guard then reports no progress and the fire resolves exactly as before.
        /// </summary>
        private const string AdvisoryArmOrdinalKey = "armSignalOrdinal";

        /// <inheritdoc cref="AdvisoryArmOrdinalKey"/>
        private const string AdvisoryArmAppTerminalCountKey = "armAppTerminalCount";

        /// <summary>
        /// Build the <see cref="DeadlineNames.AdvisoryCompletion"/> resolution deadline for
        /// either arming site. Floored at AgentBootUtc so a replayed signal can't fire it
        /// immediately at boot. Carries the arming-time enforcement baselines so
        /// <see cref="HasEnforcementProgressSinceArming"/> can tell an idle dead-end from a
        /// still-progressing enrollment at fire time.
        /// </summary>
        internal static ActiveDeadline BuildAdvisoryCompletionDeadline(DecisionState state, DecisionSignal signal, TimeSpan? window = null) =>
            new ActiveDeadline(
                name: DeadlineNames.AdvisoryCompletion,
                dueAtUtc: EffectiveDeadlineBase(state, signal).Add(window ?? s_advisoryCompletionWindow),
                firesSignalKind: DecisionSignalKind.DeadlineFired,
                firesPayload: new Dictionary<string, string>
                {
                    [SignalPayloadKeys.Deadline] = DeadlineNames.AdvisoryCompletion,
                    [AdvisoryArmOrdinalKey] =
                        signal.SessionSignalOrdinal.ToString(CultureInfo.InvariantCulture),
                    [AdvisoryArmAppTerminalCountKey] =
                        (state.AppInstallFacts.CompletedCount + state.AppInstallFacts.FailedCount)
                            .ToString(CultureInfo.InvariantCulture),
                });

        /// <summary>
        /// True while a Continue-Anyway observation advisory is live: an ESP-failure advisory
        /// is recorded, not resolved, and AccountSetup was never entered. Only the
        /// observation arming site in <see cref="HandleEspTerminalFailureV1"/> can produce
        /// this shape — the classic advisory requires <see cref="DecisionState.AccountSetupEnteredUtc"/>
        /// at arm time and neither fact is ever retracted — so no separate opt-in re-check is
        /// needed. Consumed by the observation completion path in
        /// <c>HandleDesktopArrivedV1</c> and the observation branches in
        /// <see cref="HandleAdvisoryCompletionDeadlineFired"/>. Deliberately flips false when
        /// AccountSetup IS entered later (user pressed "Try again" and the ESP re-ran into
        /// the user phase) — from that point the classic advisory semantics apply.
        /// </summary>
        internal static bool IsContinueAnywayObservationActive(DecisionState state) =>
            state.EspAdvisoryFailureRecordedUtc != null
            && state.EspAdvisoryFailureResolvedUtc == null
            && state.AccountSetupEnteredUtc == null;

        /// <summary>True when <see cref="DeadlineNames.AdvisoryCompletion"/> is armed in <paramref name="state"/>.</summary>
        internal static bool HasAdvisoryCompletionDeadline(DecisionState state)
            => FindAdvisoryCompletionDeadline(state) != null;

        /// <summary>True when a deadline with the given name is currently armed.</summary>
        internal static bool HasDeadline(DecisionState state, string name)
        {
            foreach (var d in state.Deadlines)
            {
                if (d.Name == name) return true;
            }
            return false;
        }

        /// <summary>The armed <see cref="DeadlineNames.AdvisoryCompletion"/> deadline, or null.</summary>
        internal static ActiveDeadline? FindAdvisoryCompletionDeadline(DecisionState state)
        {
            foreach (var d in state.Deadlines)
            {
                if (d.Name == DeadlineNames.AdvisoryCompletion) return d;
            }
            return null;
        }

        /// <summary>
        /// Session 1924092e (2026-07-10) — true when the device demonstrably kept enforcing
        /// user-phase work AFTER the AdvisoryCompletion window was armed, i.e. the "page
        /// closed and nothing happens" dead-end shape (1ec8f4c6) is disproven:
        /// <list type="bullet">
        ///   <item>an app reached a terminal install state since arming
        ///         (<see cref="DecisionState.AppInstallFacts"/> terminal count grew past the
        ///         arming-time baseline), or</item>
        ///   <item>the ESP/IME re-asserted a user-phase enrollment phase
        ///         (<see cref="EnrollmentPhase.AccountSetup"/> / <see cref="EnrollmentPhase.AppsUser"/>)
        ///         with a signal ordinal newer than the arming.</item>
        /// </list>
        /// Missing baselines (deadline armed by a pre-fix agent, then recovered) report no
        /// progress so legacy windows resolve with the pre-fix semantics.
        /// </summary>
        private static bool HasEnforcementProgressSinceArming(DecisionState state, ActiveDeadline armedDeadline)
        {
            var payload = armedDeadline.FiresPayload;
            if (payload == null) return false;

            if (payload.TryGetValue(AdvisoryArmAppTerminalCountKey, out var rawCount)
                && int.TryParse(rawCount, NumberStyles.Integer, CultureInfo.InvariantCulture, out var armAppTerminalCount))
            {
                var appTerminalNow = state.AppInstallFacts.CompletedCount + state.AppInstallFacts.FailedCount;
                if (appTerminalNow > armAppTerminalCount) return true;
            }

            if (payload.TryGetValue(AdvisoryArmOrdinalKey, out var rawOrdinal)
                && long.TryParse(rawOrdinal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var armOrdinal)
                && state.CurrentEnrollmentPhase != null
                && state.CurrentEnrollmentPhase.SourceSignalOrdinal > armOrdinal
                && (state.CurrentEnrollmentPhase.Value == EnrollmentPhase.AccountSetup
                    || state.CurrentEnrollmentPhase.Value == EnrollmentPhase.AppsUser))
            {
                return true;
            }

            return false;
        }

        private DecisionStep BuildAdvisoryStep(
            DecisionState state,
            DecisionSignal signal,
            int nextStep,
            string reason,
            Dictionary<string, string> parameters,
            bool observationVariant = false)
        {
            // Session 4910a5a5: remember WHICH category failed so the recovery hook
            // (TryResolveAdvisoryOnCategoryRecovery) can later match a ProvisioningComplete
            // signal of the same category against this advisory. Absent on event-log-derived
            // failures — the hook then never matches.
            string? failedCategory = null;
            signal.Payload?.TryGetValue("category", out failedCategory);

            var builder = state.ToBuilder()
                .WithStepIndex(nextStep)
                .WithLastAppliedSignalOrdinal(signal.SessionSignalOrdinal)
                .WithEspAdvisoryFailureRecorded(signal.OccurredAtUtc, signal.SessionSignalOrdinal, failedCategory);

            // Stage / Outcome deliberately untouched — monitoring continues. The session's
            // normal completion paths (Hello/Desktop, IME pattern, AccountSetup provisioning
            // complete) still drive it and win whenever they fire first.
            //
            // Session 8bc1180f (2026-06-12): additionally arm the AdvisoryCompletion deadline.
            // When the failure is AccountSetup/Apps, every normal completion path can be dead
            // (registry never flips, IME settle probe starved by a never-started app, Hello
            // disabled) and the session would otherwise stay InProgress until the max-lifetime
            // watchdog — which by design issues no session verdict. The deadline resolves the
            // session either way (see HandleAdvisoryCompletionDeadlineFired). AddDeadline
            // replaces by name, so an earlier esp_exiting arm is intentionally re-based on the
            // (later) failure instant — the freshest dead-end signal owns the window.
            //
            // Observation variant (2026-08-08): the Device-phase Continue-Anyway observation
            // uses the longer 60-min window — the user must traverse failure screen →
            // Continue anyway → sign-in → desktop (or a full device-phase re-run via
            // "Try again") before completion evidence can exist.
            var advisoryCompletion = BuildAdvisoryCompletionDeadline(
                state, signal, observationVariant ? s_observationCompletionWindow : (TimeSpan?)null);
            builder.AddDeadline(advisoryCompletion);

            var newState = builder.Build();

            var transition = BuildTakenTransition(
                before: state,
                signal: signal,
                toStage: state.Stage,
                nextStepIndex: nextStep,
                trigger: nameof(DecisionSignalKind.EspTerminalFailure));

            var effects = new[]
            {
                new DecisionEffect(DecisionEffectKind.ScheduleDeadline, deadline: advisoryCompletion),
                new DecisionEffect(
                    DecisionEffectKind.EmitEventTimelineEntry,
                    parameters: parameters,
                    typedPayload: BuildEspFailureAuditTrail(
                        postState: newState,
                        decidedStage: state.Stage,
                        trigger: nameof(DecisionSignalKind.EspTerminalFailure),
                        failureReason: reason,
                        parameters: parameters)),
            };

            return new DecisionStep(newState, transition, effects);
        }

        /// <summary>
        /// Session 4910a5a5 (2026-07-23) — recovery hook for a defanged ESP failure. When a
        /// <c>DeviceSetupProvisioningComplete</c> / <c>AccountSetupProvisioningComplete</c>
        /// signal reports the SAME category the advisory failure was recorded for, the failure
        /// demonstrably un-happened (DeviceSetup/Apps failed → user pressed "Try again" ~23 min
        /// later → apps re-ran to 10/10 → category resolved). Sets the set-once
        /// <see cref="DecisionState.EspAdvisoryFailureResolvedUtc"/> fact on
        /// <paramref name="builder"/> and returns an <c>esp_failure_advisory_resolved</c>
        /// timeline effect telling the recovery story; returns null (builder untouched) when
        /// there is no advisory, it is already resolved, or the category does not match.
        /// <para>
        /// The fact lifts the advisory variant's exemption from the AdvisoryCompletion
        /// re-arm/rebase guards (see <see cref="HandleAdvisoryCompletionDeadlineFired"/> and
        /// <see cref="RebaseEspExitVariantAdvisoryWindowOnReboot"/>) — without it the window
        /// un-defangs the stale failure and fails a live enrollment mid-AccountSetup.
        /// </para>
        /// </summary>
        private static DecisionEffect? TryResolveAdvisoryOnCategoryRecovery(
            DecisionState state,
            DecisionStateBuilder builder,
            DecisionSignal signal,
            string resolvedCategory)
        {
            if (state.EspAdvisoryFailureRecordedUtc == null) return null;
            if (state.EspAdvisoryFailureResolvedUtc != null) return null;

            var advisoryCategory = state.EspAdvisoryFailureCategory?.Value;
            if (!string.Equals(advisoryCategory, resolvedCategory, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            builder.WithEspAdvisoryFailureResolved(signal.OccurredAtUtc, signal.SessionSignalOrdinal);

            var minutesSinceAdvisory = Math.Max(0,
                (int)Math.Round((signal.OccurredAtUtc - state.EspAdvisoryFailureRecordedUtc.Value).TotalMinutes));
            var continueAnywayAllowed = state.ScenarioObservations?.EspAllowContinueAnyway?.Value == true;

            var parameters = new Dictionary<string, string>
            {
                ["eventType"] = SharedConstants.EventTypes.EspFailureAdvisoryResolved,
                ["source"] = "DecisionEngine",
                ["severity"] = "Info",
                ["immediateUpload"] = "false",
                ["message"] = $"ESP failure advisory resolved: {resolvedCategory} completed successfully "
                    + $"{minutesSinceAdvisory} min after the advisory — the ESP re-ran the failed step "
                    + "(consistent with a user-initiated retry on the ESP failure page"
                    + (continueAnywayAllowed ? "; the profile allows Try again / Continue anyway" : "")
                    + "). The earlier failure no longer blocks completion.",
                ["category"] = resolvedCategory,
                ["minutesSinceAdvisory"] = minutesSinceAdvisory.ToString(CultureInfo.InvariantCulture),
                ["espAllowContinueAnyway"] = continueAnywayAllowed ? "true" : "false",
            };

            return new DecisionEffect(DecisionEffectKind.EmitEventTimelineEntry, parameters: parameters);
        }

        /// <summary>
        /// <see cref="DeadlineNames.AdvisoryCompletion"/> fired — the resolution window after a
        /// completion dead-end expired without one of the normal completion paths terminating
        /// the session. Two arming sites lead here: the advisory-defanged ESP terminal failure
        /// (session 8bc1180f) and the guard-blocked post-AccountSetup <c>esp_exiting</c>
        /// (session 1ec8f4c6 — ESP page closed normally while AccountSetup/Apps was still
        /// in_progress; no failure ever fired). Resolve the session now, either way:
        /// <list type="bullet">
        ///   <item>
        ///   <b>Complete</b> — when the real-user completion conjunction holds:
        ///   <see cref="DecisionState.DesktopArrivedUtc"/> is set (DAD-validated real user;
        ///   defaultuser0/SYSTEM are excluded at the detector), Hello is resolved or the policy
        ///   is explicitly disabled, AND <see cref="DecisionState.ImeUserSessionCompletedUtc"/>
        ///   is at-or-after <see cref="DecisionState.AccountSetupEnteredUtc"/>. The IME
        ///   timestamp gate kills defaultuser0 ghosts: an OOBE/technician IME session completes
        ///   in the pre-AccountSetup frame, so its timestamp can never satisfy the conjunction,
        ///   and in flows that never enter AccountSetup the anchor is missing entirely. The
        ///   conjunction deliberately REPLACES <c>ShouldTransitionToAwaitingHello</c>'s strong
        ///   registry gate — in both dead-end variants that gate is unsatisfiable by
        ///   construction, and IME's own user-session completion plus the real-user desktop is
        ///   the independent evidence that user-phase enforcement actually finished.
        ///   </item>
        ///   <item>
        ///   <b>Fail</b> — otherwise; the device had 30 minutes to produce completion evidence
        ///   and did not. The two arming variants fail with distinct context:
        ///   <i>advisory variant</i> — un-defang: reason stays <c>esp_terminal_failure</c> and
        ///   <see cref="DecisionState.LastFailureTrigger"/> is stamped <c>EspTerminalFailure</c>
        ///   so the <c>EnrollmentTerminationHandler</c> likely-stuck app promotion treats it
        ///   exactly like a direct ESP terminal failure (the failure cause IS the ESP failure,
        ///   the deadline merely lifted the defang).
        ///   <i>esp-exit variant</i> — no ESP failure ever existed, so claiming
        ///   <c>esp_terminal_failure</c> would be wrong: reason is
        ///   <c>esp_exit_without_completion_evidence</c> and LastFailureTrigger stays the
        ///   deadline (<c>DeadlineFired</c>), which keeps the likely-stuck promotion OFF — the
        ///   ESP never gave up on those apps, the page just closed.
        ///   </item>
        ///   <item>
        ///   <b>Re-arm</b> (esp-exit variant only; session 1924092e, 2026-07-10) — before
        ///   failing, check <see cref="HasEnforcementProgressSinceArming"/>: when apps kept
        ///   reaching terminal install states or the ESP re-asserted a user phase AFTER the
        ///   arming, the device is demonstrably still enrolling — failing it would be a false
        ///   positive on a live enrollment. Re-arm a fresh window (with updated baselines)
        ///   instead. Convergent: each re-arm demands NEW progress; a session that stalls
        ///   fails one window later, a session that finishes completes via the normal paths.
        ///   </item>
        /// </list>
        /// Stale-fire guards mirror <c>HandleRealmJoinTimeoutDeadlineFired</c>: a fire without
        /// any arming anchor (advisory recorded OR a post-AccountSetup final exit), without the
        /// deadline still armed, or while a Finalizing transition is already in flight
        /// dead-ends as bookkeeping.
        /// </summary>
        private DecisionStep HandleAdvisoryCompletionDeadlineFired(DecisionState state, DecisionSignal signal)
        {
            var armedDeadline = FindAdvisoryCompletionDeadline(state);
            var deadlineStillArmed = armedDeadline != null;

            var hasAdvisoryAnchor = state.EspAdvisoryFailureRecordedUtc != null;
            // Session 4910a5a5: once the failed category demonstrably recovered
            // (TryResolveAdvisoryOnCategoryRecovery set the fact), the advisory variant's
            // "a real ESP terminal failure does not un-happen" premise is disproven — the
            // guards below that protect live enrollments (enforcement-progress re-arm,
            // hello-never-observed promote) apply to it again.
            var advisoryResolved = state.EspAdvisoryFailureResolvedUtc != null;
            // Presence-only anchor (L5, delta review 2026-07-02). The esp-exit arming site only
            // runs when AccountSetupEnteredUtc is already set, so both facts being present is
            // the anchor; `deadlineStillArmed` below is what rejects stray timer fires. The old
            // additional `EspFinalExitUtc >= AccountSetupEnteredUtc` comparison rejected fires
            // whose arming exit carried a backfilled/out-of-order source timestamp — returning
            // the session to the idle-until-max-lifetime dead-end this deadline exists to close.
            // An intermediate Device→Account exit normally happens BEFORE AccountSetup entry,
            // never arms the window, and dead-ends on
            // `advisory_completion_stale_deadline_not_armed`. Session 1924092e (2026-07-10)
            // showed it CAN slip in when the IME logs an AccountSetup phase line pre-sign-in
            // (defaultuser0/AutoLogon frame) — that misfire is defused downstream by the
            // reboot rebase (RebaseEspExitVariantAdvisoryWindowOnReboot) and the
            // enforcement-progress re-arm below, not by the anchor.
            var hasEspExitAnchor = state.EspFinalExitUtc != null
                && state.AccountSetupEnteredUtc != null;

            string? staleReason = null;
            if (!hasAdvisoryAnchor && !hasEspExitAnchor) staleReason = "advisory_completion_without_anchor";
            else if (!deadlineStillArmed) staleReason = "advisory_completion_stale_deadline_not_armed";
            else if (state.Stage == SessionStage.Finalizing) staleReason = "advisory_completion_finalizing_already_in_flight";

            if (staleReason != null)
            {
                var bookkept = BumpStepBookkeeping(state, signal);
                var staleTransition = BuildDeadEndTransition(
                    state: state,
                    signal: signal,
                    nextStepIndex: bookkept.StepIndex,
                    trigger: $"DeadlineFired:{DeadlineNames.AdvisoryCompletion}",
                    deadEndReason: staleReason);
                return new DecisionStep(bookkept, staleTransition, Array.Empty<DecisionEffect>());
            }

            var nextStep = state.StepIndex + 1;
            var builder = state.ToBuilder()
                .WithStepIndex(nextStep)
                .WithLastAppliedSignalOrdinal(signal.SessionSignalOrdinal)
                .CancelDeadline(DeadlineNames.AdvisoryCompletion);

            var desktopArrived = state.DesktopArrivedUtc != null;
            var helloSatisfied = HelloSatisfiedForCompletion(state);
            // Shared with ShouldTransitionToAwaitingHello's proactive arm C (session a4537c36).
            var imeUserSessionGenuine = IsImeUserSessionGenuine(state);

            // Continue-Anyway observation variant (2026-08-08): a Device-phase advisory —
            // AccountSetup never entered — cannot satisfy the IME user-session gate by
            // construction (the gate anchors on AccountSetupEnteredUtc). The DAD-validated
            // real-user desktop plus the Hello gate ARE the completion evidence there: the
            // user pressed "Continue anyway" and reached a working desktop. Only the
            // observation arming site can produce this shape (the classic advisory requires
            // AccountSetupEnteredUtc at arm time and the fact is never retracted), so the
            // predicate needs no separate opt-in re-check.
            var isObservationAdvisory = IsContinueAnywayObservationActive(state);

            if (desktopArrived && helloSatisfied && (imeUserSessionGenuine || isObservationAdvisory))
            {
                if (state.HelloResolvedUtc == null)
                {
                    SynthesizeHelloSkipped(builder, signal);
                }

                // Dispose a still-armed HelloSafety scheduler timer (8b8d611d pattern) so it
                // cannot fire post-Completion and re-enter the completion path.
                var helloSafetyCancelEffect = BuildHelloSafetyCancelEffectIfArmed(state);
                if (helloSafetyCancelEffect != null)
                {
                    builder.CancelDeadline(DeadlineNames.HelloSafety);
                }

                return CompleteThroughFinalizingOrDefer(
                    state: state,
                    signal: signal,
                    preparedBuilder: builder,
                    nextStepIndex: nextStep,
                    trigger: $"DeadlineFired:{DeadlineNames.AdvisoryCompletion}",
                    leadingEffects: helloSafetyCancelEffect != null
                        ? new[] { helloSafetyCancelEffect }
                        : null);
            }

            // Wizard-observed promote (session 772fe502, 2026-07-13). When the completion
            // conjunction failed ONLY because an observed Hello-wizard start vetoed the
            // policy-disabled stand-in (HelloSatisfiedForCompletion), this handler's
            // fallthrough would otherwise FAIL a session whose user is demonstrably inside
            // the Hello wizard right now. Promote to AwaitingHello and let a real
            // HelloResolved — or the HelloSafety timeout — decide instead.
            if (desktopArrived
                && (imeUserSessionGenuine || isObservationAdvisory)
                && state.HelloResolvedUtc == null
                && state.HelloPolicyEnabled?.Value == false
                && state.HelloWizardStartedUtc != null)
            {
                var wizardHelloSafety = BuildHelloSafetyDeadline(state, signal);

                builder = builder
                    .WithStage(SessionStage.AwaitingHello)
                    .AddDeadline(wizardHelloSafety);

                var wizardPromoteTrigger =
                    $"DeadlineFired:{DeadlineNames.AdvisoryCompletion}:HelloWizardObservedPromote";
                var wizardWaitingEffect = BuildCompletionWaitingEffect(
                    state, builder, signal, trigger: wizardPromoteTrigger);

                var wizardPromotedState = builder.Build();
                var wizardPromotedTransition = BuildTakenTransition(
                    before: state,
                    signal: signal,
                    toStage: SessionStage.AwaitingHello,
                    nextStepIndex: nextStep,
                    trigger: wizardPromoteTrigger);

                var wizardPromotedEffects = new List<DecisionEffect>(2)
                {
                    new DecisionEffect(DecisionEffectKind.ScheduleDeadline, deadline: wizardHelloSafety),
                };
                if (wizardWaitingEffect != null) wizardPromotedEffects.Add(wizardWaitingEffect);

                return new DecisionStep(wizardPromotedState, wizardPromotedTransition, wizardPromotedEffects.ToArray());
            }

            // Enforcement-progress guard (session 1924092e, 2026-07-10) — esp-exit variant
            // only. The arming exit can be a misclassified handoff (IME logs an AccountSetup
            // phase line pre-sign-in, then the Device→Account page close arms the window).
            // When user-phase enforcement demonstrably progressed since arming, the dead-end
            // shape is disproven: re-arm a fresh window with updated baselines instead of
            // failing a live enrollment mid-install. The advisory variant is exempt — its
            // anchor is a real ESP terminal failure that a busy IME does not un-happen —
            // UNLESS the failed category later resolved to success (session 4910a5a5:
            // DeviceSetup/Apps failed, user retried, apps reached 10/10, DeviceSetup resolved
            // — the failure DID un-happen, so a live AccountSetup must not be failed on the
            // stale advisory). Convergent either way: each re-arm renews the baselines, so a
            // session that stalls after the recovery still fails one window later.
            // The observation variant participates too (2026-08-08): its whole point is to
            // keep watching while there is evidence of life — a user who pressed "Try again"
            // late in the window keeps apps reaching terminal states, and failing mid-retry
            // would be exactly the false positive the guard exists to prevent. Convergent:
            // each re-arm (30 min) demands NEW progress.
            if ((!hasAdvisoryAnchor || advisoryResolved || isObservationAdvisory)
                && HasEnforcementProgressSinceArming(state, armedDeadline!))
            {
                var rearmedDeadline = BuildAdvisoryCompletionDeadline(state, signal);
                builder.AddDeadline(rearmedDeadline);

                var rearmedState = builder.Build();
                var rearmedTransition = BuildTakenTransition(
                    before: state,
                    signal: signal,
                    toStage: state.Stage,
                    nextStepIndex: nextStep,
                    trigger: $"DeadlineFired:{DeadlineNames.AdvisoryCompletion}");

                // Deliberately bypasses BuildCompletionWaitingEffect's fingerprint dedupe:
                // the missing-prerequisites set is typically unchanged since arming, but the
                // re-based resolution due-time is exactly what an operator debugging the
                // session needs on the timeline. Bounded by construction — at most one event
                // per 30-min window.
                var rearmedEffects = new[]
                {
                    new DecisionEffect(DecisionEffectKind.ScheduleDeadline, deadline: rearmedDeadline),
                    new DecisionEffect(
                        DecisionEffectKind.EmitEventTimelineEntry,
                        parameters: new Dictionary<string, string>
                        {
                            ["eventType"] = SharedConstants.EventTypes.CompletionWaiting,
                            ["source"] = "DecisionEngine",
                            ["severity"] = "Info",
                            ["immediateUpload"] = "false",
                            ["message"] = "Completion resolution window re-armed: enforcement still active after the ESP page exit",
                            ["missingPrerequisites"] = string.Join(",", BuildMissingCompletionPrerequisites(state)),
                            ["trigger"] = $"DeadlineFired:{DeadlineNames.AdvisoryCompletion}:EnforcementActive",
                            ["stage"] = state.Stage.ToString(),
                            ["resolutionDeadlineDueAtUtc"] = rearmedDeadline.DueAtUtc.ToString("o"),
                        }),
                };

                return new DecisionStep(rearmedState, rearmedTransition, rearmedEffects);
            }

            // Hello-never-observed promote (misclassification audit 2026-07-16, sessions
            // 2dac8298/7635ab18) — esp-exit variant only. When the Hello policy read never
            // committed (HelloPolicyEnabled == null: no PassportForWork value ever appeared,
            // so the tracker never emitted hello_policy_detected) AND no wizard was ever
            // seen, the hello_resolution prerequisite is STRUCTURALLY unresolvable: no
            // policy fact activates the disabled stand-in, and hello_safety was never armed
            // because the AwaitingHello promotion path was never taken. The DAD-validated
            // real-user desktop has been up for the whole 30-min window with no wizard and
            // no enforcement progress (the re-arm guard above ran first) — failing now would
            // declare a provably finished enrollment failed. Promote to AwaitingHello with
            // the safety deadline instead of completing outright: a genuinely late wizard
            // start still blocks completion (HelloWizardStarted re-arms the wait), otherwise
            // the safety timeout resolves Hello synthetically and the session completes
            // through Finalizing. Deliberately does NOT require the IME user-session gate —
            // the FP sessions never saw an IME user-session completion (that gate guards
            // completion evidence, not user presence; presence is the DAD-validated desktop).
            if ((!hasAdvisoryAnchor || advisoryResolved || isObservationAdvisory)
                && desktopArrived
                && state.HelloResolvedUtc == null
                && state.HelloPolicyEnabled == null
                && state.HelloWizardStartedUtc == null)
            {
                var neverObservedSafety = BuildHelloSafetyDeadline(state, signal);

                builder = builder
                    .WithStage(SessionStage.AwaitingHello)
                    .AddDeadline(neverObservedSafety);

                var neverObservedTrigger =
                    $"DeadlineFired:{DeadlineNames.AdvisoryCompletion}:HelloNeverObservedPromote";
                var neverObservedWaitingEffect = BuildCompletionWaitingEffect(
                    state, builder, signal, trigger: neverObservedTrigger);

                var neverObservedState = builder.Build();
                var neverObservedTransition = BuildTakenTransition(
                    before: state,
                    signal: signal,
                    toStage: SessionStage.AwaitingHello,
                    nextStepIndex: nextStep,
                    trigger: neverObservedTrigger);

                var neverObservedEffects = new List<DecisionEffect>(2)
                {
                    new DecisionEffect(DecisionEffectKind.ScheduleDeadline, deadline: neverObservedSafety),
                };
                if (neverObservedWaitingEffect != null) neverObservedEffects.Add(neverObservedWaitingEffect);

                return new DecisionStep(neverObservedState, neverObservedTransition, neverObservedEffects.ToArray());
            }

            // Completion-gate guard (sessions 81daa77f / 75d6ae8e, 2026-08-25) — a completion
            // gate that is deliberately holding this session must not be overrun by this
            // window. The RealmJoin gate blocks completion until phase 110, and it carries its
            // own bounded resolution: 60 min from detection, re-armed on deployment activity,
            // hard-capped at 4 h. This 30-min window is simply shorter, so on every device
            // whose RealmJoin first deployment outlives it the session was failed while the
            // engine's own `completion_waiting` still read "waiting on: realmjoin_resolution"
            // — 75d6ae8e installed 25 RealmJoin packages successfully inside the window, the
            // last one 2 min before the failure. Re-arm and let the gate's own deadline decide.
            //
            // Convergent: the gate resolves itself either way (Resolved / FirstDeploymentIncomplete
            // / Timeout all set RealmJoinFacts.Outcome, which opens RealmJoinGateOpen), after
            // which this guard stops applying and the next fire resolves the session normally.
            // Requiring the gate's deadline to still be armed keeps a gate that can no longer
            // resolve itself from parking the session forever; AgentMaxLifetimeMinutes bounds
            // it regardless.
            if (!RealmJoinGateOpen(state) && HasDeadline(state, DeadlineNames.RealmJoinTimeout))
            {
                var gateRearmedDeadline = BuildAdvisoryCompletionDeadline(state, signal);
                builder.AddDeadline(gateRearmedDeadline);

                var gateTrigger = $"DeadlineFired:{DeadlineNames.AdvisoryCompletion}:CompletionGateHolding";
                var gateRearmedState = builder.Build();
                var gateRearmedTransition = BuildTakenTransition(
                    before: state,
                    signal: signal,
                    toStage: state.Stage,
                    nextStepIndex: nextStep,
                    trigger: gateTrigger);

                // Same deliberate dedupe bypass as the enforcement-progress re-arm: the missing
                // set is unchanged since arming, but the new due-time is exactly what an
                // operator debugging the session needs. Bounded to one per window.
                var gateRearmedEffects = new[]
                {
                    new DecisionEffect(DecisionEffectKind.ScheduleDeadline, deadline: gateRearmedDeadline),
                    new DecisionEffect(
                        DecisionEffectKind.EmitEventTimelineEntry,
                        parameters: new Dictionary<string, string>
                        {
                            ["eventType"] = SharedConstants.EventTypes.CompletionWaiting,
                            ["source"] = "DecisionEngine",
                            ["severity"] = "Info",
                            ["immediateUpload"] = "false",
                            ["message"] = "Completion resolution window re-armed: a completion gate is still holding the session",
                            ["missingPrerequisites"] = string.Join(",", BuildMissingCompletionPrerequisites(state)),
                            ["trigger"] = gateTrigger,
                            ["stage"] = state.Stage.ToString(),
                            ["resolutionDeadlineDueAtUtc"] = gateRearmedDeadline.DueAtUtc.ToString("o"),
                        }),
                };

                return new DecisionStep(gateRearmedState, gateRearmedTransition, gateRearmedEffects);
            }

            // OOBE update phase (D-310, report 3a2207978e4c). The arming exit was the Device-ESP
            // handoff and Windows has been installing its OOBE quality update since — 20–40 min
            // plus a restart to the lock screen, where the device then waits for the user. No
            // real user has signed in yet, so "the page closed and nothing happens" is not
            // the shape this window resolves. The phase holds the window, each state bounded on
            // its own (see DecisionEngine.OsUpdate.cs): while the update runs up to its cap, after
            // it for the sign-in window, and for one window after the sign-in so the user's own
            // setup (User ESP, Hello wizard) is not failed by a window re-armed against the
            // update. Each re-arm is clamped to the state's bound, so its expiry is decided on
            // time. Expired: a still-running update fails as oobe_update_not_finished below; an
            // ended update without a sign-in stops waiting — no verdict, the backend classifies.
            // The advisory variant is exempt for the same reason as above, unless the failure
            // recovered or this is the Continue-Anyway observation (the user must still continue
            // past the update page).
            //
            // Measurement before enforcement: only the Active mode lets the phase act. In Shadow
            // mode the evaluation is reported next to today's verdict below; Off ignores it.
            var oobePhaseMode = OobeUpdatePhaseModes.Normalize(state.ScenarioObservations.OobeUpdatePhaseMode?.Value);
            var evaluatedOobePhase = (!hasAdvisoryAnchor || advisoryResolved || isObservationAdvisory)
                    && oobePhaseMode != OobeUpdatePhaseModes.Off
                ? EvaluateOobeUpdatePhase(state, EffectiveDeadlineBase(state, signal))
                : new OobeUpdatePhaseStatus(OobeUpdatePhaseKind.None);
            var oobePhase = oobePhaseMode == OobeUpdatePhaseModes.Active
                ? evaluatedOobePhase
                : new OobeUpdatePhaseStatus(OobeUpdatePhaseKind.None);
            if (oobePhase.Holds)
            {
                var untilBound = oobePhase.BoundUtc!.Value - EffectiveDeadlineBase(state, signal);
                var phaseRearmedDeadline = BuildAdvisoryCompletionDeadline(state, signal,
                    untilBound < s_advisoryCompletionWindow ? untilBound : s_advisoryCompletionWindow);
                builder.AddDeadline(phaseRearmedDeadline);

                var (triggerSuffix, message) = DescribeOobeUpdateHold(oobePhase.Kind);
                var phaseTrigger = $"DeadlineFired:{DeadlineNames.AdvisoryCompletion}:{triggerSuffix}";
                var phaseRearmedState = builder.Build();
                var phaseRearmedTransition = BuildTakenTransition(
                    before: state,
                    signal: signal,
                    toStage: state.Stage,
                    nextStepIndex: nextStep,
                    trigger: phaseTrigger);

                var phaseParameters = new Dictionary<string, string>
                {
                    ["eventType"] = SharedConstants.EventTypes.CompletionWaiting,
                    ["source"] = "DecisionEngine",
                    ["severity"] = "Info",
                    ["immediateUpload"] = "false",
                    ["message"] = message,
                    ["missingPrerequisites"] = string.Join(",", BuildMissingCompletionPrerequisites(state)),
                    ["trigger"] = phaseTrigger,
                    ["stage"] = state.Stage.ToString(),
                    ["resolutionDeadlineDueAtUtc"] = phaseRearmedDeadline.DueAtUtc.ToString("o"),
                    ["oobeUpdateHoldsUntilUtc"] = oobePhase.BoundUtc.Value.ToString("o"),
                };
                AddOobeUpdateContext(phaseParameters, state, oobePhase.UpdateEndedUtc);

                // Same deliberate dedupe bypass as the re-arm sites above — bounded to one event
                // per window; the phase's own bounds cap the count.
                var phaseRearmedEffects = new[]
                {
                    new DecisionEffect(DecisionEffectKind.ScheduleDeadline, deadline: phaseRearmedDeadline),
                    new DecisionEffect(DecisionEffectKind.EmitEventTimelineEntry, parameters: phaseParameters),
                };

                return new DecisionStep(phaseRearmedState, phaseRearmedTransition, phaseRearmedEffects);
            }

            if (oobePhase.Kind == OobeUpdatePhaseKind.SignInWaitExpired)
            {
                return BuildOobeUpdateStopWaitingStep(state, builder, signal, nextStep, oobePhase);
            }

            // Conjunction not met — the session is failed. The two arming variants carry
            // distinct context (see method doc): the advisory variant un-defangs the original
            // ESP failure; the esp-exit variant never had an ESP failure, so it gets its own
            // reason literal and keeps the likely-stuck app promotion off (LastFailureTrigger
            // stays the deadline, not EspTerminalFailure).
            string reason;
            Dictionary<string, string> parameters;
            var failTrigger = $"DeadlineFired:{DeadlineNames.AdvisoryCompletion}";
            if (oobePhase.Kind == OobeUpdatePhaseKind.UpdateNotFinished)
            {
                // D-310: the OOBE update still ran when its cap passed — a hanging update, not a
                // device that went quiet after the ESP page. Its own reason, so the failure names
                // the update instead of the generic window expiry.
                reason = "oobe_update_not_finished";
                parameters = BuildOobeUpdateNotFinishedParameters(state);
                failTrigger += ":OobeUpdateNotFinished";
                builder.WithLastFailureTrigger(nameof(DecisionSignalKind.DeadlineFired), signal.SessionSignalOrdinal);
            }
            else if (hasAdvisoryAnchor && advisoryResolved)
            {
                // Session 4910a5a5: the original ESP failure demonstrably recovered (failed
                // category resolved to success after the advisory), so claiming
                // `esp_terminal_failure` would blame a failure that un-happened. The device
                // recovered its device phase but then produced no completion evidence for a
                // whole (re-armed, progress-gated) window. LastFailureTrigger stays the
                // deadline so the EnrollmentTerminationHandler's likely-stuck app promotion
                // stays OFF — the apps are not stuck, they succeeded.
                reason = "esp_recovered_without_completion_evidence";
                parameters = BuildEspFailureParameters(
                    signal: signal,
                    reason: reason,
                    advisoryPath: false,
                    observations: state.ScenarioObservations);
                parameters["advisoryReason"] = "advisory_recovered_window_expired_without_completion_evidence";
                parameters["failureRecovered"] = "true";
                if (state.EspAdvisoryFailureCategory != null)
                {
                    parameters["category"] = state.EspAdvisoryFailureCategory.Value;
                }
                builder.WithLastFailureTrigger(nameof(DecisionSignalKind.DeadlineFired), signal.SessionSignalOrdinal);
            }
            else if (hasAdvisoryAnchor)
            {
                // Registry-derived failure context (failureType/errorCode/...) lived on the
                // original signal and is already on the wire via the esp_failure_advisory
                // event; the terminal event carries the resolution reason instead.
                reason = "esp_terminal_failure";
                parameters = BuildEspFailureParameters(
                    signal: signal,
                    reason: reason,
                    advisoryPath: false,
                    observations: state.ScenarioObservations);
                // Observation variant: the 60-min Continue-Anyway observation produced no
                // real-user desktop — either nobody pressed the button or the device truly
                // is stuck at the failure screen. The un-defang is identical (the failure
                // cause IS the ESP failure), only the advisoryReason tells the two windows
                // apart on the timeline.
                parameters["advisoryReason"] = isObservationAdvisory
                    ? "continue_anyway_observation_window_expired_without_completion_evidence"
                    : "advisory_completion_window_expired_without_completion_evidence";
                builder.WithLastFailureTrigger(nameof(DecisionSignalKind.EspTerminalFailure), signal.SessionSignalOrdinal);
            }
            else
            {
                // esp-exit variant: minimal bag — no ContinueAnyway "failure screen" hints,
                // there was no failure screen. The ESP page closed normally and the device
                // then produced no completion evidence for the whole window.
                reason = "esp_exit_without_completion_evidence";
                parameters = new Dictionary<string, string>
                {
                    ["eventType"] = SharedConstants.EventTypes.EnrollmentFailed,
                    ["reason"] = reason,
                    ["advisoryReason"] = "esp_exit_resolution_window_expired_without_completion_evidence",
                };
                builder.WithLastFailureTrigger(nameof(DecisionSignalKind.DeadlineFired), signal.SessionSignalOrdinal);
            }

            builder
                .WithStage(SessionStage.Failed)
                .WithOutcome(SessionOutcome.EnrollmentFailed)
                .ClearDeadlines();

            var failedState = builder.Build();
            var failedTransition = BuildTakenTransition(
                before: state,
                signal: signal,
                toStage: SessionStage.Failed,
                nextStepIndex: nextStep,
                trigger: failTrigger);

            var failedEffects = new List<DecisionEffect>(2);
            // Shadow mode: what the OOBE update phase would have decided, ahead of today's verdict.
            if (evaluatedOobePhase.Kind != OobeUpdatePhaseKind.None && oobePhaseMode == OobeUpdatePhaseModes.Shadow)
            {
                failedEffects.Add(BuildOobeUpdateShadowEffect(state, evaluatedOobePhase, reason));
            }
            failedEffects.Add(new DecisionEffect(
                DecisionEffectKind.EmitEventTimelineEntry,
                parameters: parameters,
                typedPayload: BuildEspFailureAuditTrail(
                    postState: failedState,
                    decidedStage: SessionStage.Failed,
                    trigger: failTrigger,
                    failureReason: reason,
                    parameters: parameters)));

            return new DecisionStep(failedState, failedTransition, failedEffects.ToArray());
        }

        private DecisionStep BuildFailedStep(
            DecisionState state,
            DecisionSignal signal,
            int nextStep,
            string reason,
            Dictionary<string, string> parameters)
        {
            var builder = state.ToBuilder()
                .WithStage(SessionStage.Failed)
                .WithOutcome(SessionOutcome.EnrollmentFailed)
                .WithStepIndex(nextStep)
                .WithLastAppliedSignalOrdinal(signal.SessionSignalOrdinal)
                .WithLastFailureTrigger(nameof(DecisionSignalKind.EspTerminalFailure), signal.SessionSignalOrdinal)
                .ClearDeadlines();

            var newState = builder.Build();

            var transition = BuildTakenTransition(
                before: state,
                signal: signal,
                toStage: SessionStage.Failed,
                nextStepIndex: nextStep,
                trigger: nameof(DecisionSignalKind.EspTerminalFailure));

            var effects = new[]
            {
                new DecisionEffect(
                    DecisionEffectKind.EmitEventTimelineEntry,
                    parameters: parameters,
                    typedPayload: BuildEspFailureAuditTrail(
                        postState: newState,
                        decidedStage: SessionStage.Failed,
                        trigger: nameof(DecisionSignalKind.EspTerminalFailure),
                        failureReason: reason,
                        parameters: parameters)),
            };

            return new DecisionStep(newState, transition, effects);
        }

        /// <summary>
        /// Build the timeline-event parameter bag for the advisory and failed paths. The
        /// <c>eventType</c> distinguishes the two; failure-context keys
        /// (failureType/errorCode/failedSubcategory/category) carry the registry-derived detail
        /// from the originating ESP signal so the UI / KQL can render the HRESULT badge without
        /// re-parsing the ESP statusText. ContinueAnyway hint keys are only added when the
        /// ScenarioObservations actually carry an <c>EspAllowContinueAnyway</c> fact — absence
        /// of those keys distinguishes "ContinueAnyway unknown" from "ContinueAnyway explicitly
        /// false" in the wire payload.
        /// </summary>
        private static Dictionary<string, string> BuildEspFailureParameters(
            DecisionSignal signal,
            string reason,
            bool advisoryPath,
            State.EnrollmentScenarioObservations? observations)
        {
            var parameters = new Dictionary<string, string>
            {
                ["eventType"] = advisoryPath
                    ? SharedConstants.EventTypes.EspFailureAdvisory
                    : SharedConstants.EventTypes.EnrollmentFailed,
                ["reason"] = reason,
            };

            if (advisoryPath)
            {
                // Advisory is a non-terminal hint: ESP reported a failure but the device kept
                // progressing past it. Warning matches the UI's amber badge and the semantic
                // weight ("something worth knowing but not session-fatal"). The Failed path
                // relies on the emitter's DeriveSeverity("_failed" → Error) default.
                parameters["severity"] = "Warning";
                parameters["advisoryReason"] = "esp_failure_defanged_continueanyway_with_accountsetup";
            }

            // Session 9d052230 — surface registry-derived ESP failure detail (HRESULT etc) on
            // the terminal event so the UI can render it without parsing nested ESP statusText.
            if (signal.Payload != null)
            {
                if (signal.Payload.TryGetValue("failureType", out var failureType) && !string.IsNullOrEmpty(failureType))
                    parameters["failureType"] = failureType;
                if (signal.Payload.TryGetValue("errorCode", out var errorCode) && !string.IsNullOrEmpty(errorCode))
                    parameters["errorCode"] = errorCode;
                if (signal.Payload.TryGetValue("failedSubcategory", out var failedSubcategory) && !string.IsNullOrEmpty(failedSubcategory))
                    parameters["failedSubcategory"] = failedSubcategory;
                if (signal.Payload.TryGetValue("category", out var category) && !string.IsNullOrEmpty(category))
                    parameters["category"] = category;
                // Session 4910a5a5 — tracker-snapshotted culprit-app names for Apps failures,
                // so the advisory/terminal event tells WHICH app ESP most likely failed on.
                if (signal.Payload.TryGetValue("likelyCulpritApps", out var culpritApps) && !string.IsNullOrEmpty(culpritApps))
                    parameters["likelyCulpritApps"] = culpritApps;
                if (signal.Payload.TryGetValue("likelyCulpritAppCount", out var culpritCount) && !string.IsNullOrEmpty(culpritCount))
                    parameters["likelyCulpritAppCount"] = culpritCount;
            }

            // FirstSync-derived ESP failure-handling settings — observable hint that
            // Microsoft's ESP profile may have offered the user a "Continue anyway" button.
            if (observations?.EspSyncFailureTimeoutMinutes != null)
            {
                parameters["espSyncFailureTimeoutMinutes"] = observations.EspSyncFailureTimeoutMinutes.Value
                    .ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            if (observations?.EspAllowContinueAnyway != null)
            {
                parameters["espAllowContinueAnyway"] = observations.EspAllowContinueAnyway.Value
                    ? "true"
                    : "false";
                if (observations.EspAllowContinueAnyway.Value)
                {
                    parameters["mayHaveContinuedAnyway"] = "true";
                    parameters["continueAnywayHint"] = advisoryPath
                        ? "ESP reported a subcategory failure but the device had already progressed to AccountSetup; the agent continues monitoring instead of declaring the session failed."
                        : "ESP profile allows 'Continue anyway' — the user may have dismissed the failure screen and reached the desktop; this monitor only sees the ESP terminal failure on the agent side.";
                }
            }

            return parameters;
        }

        /// <summary>
        /// Builds the audit-trail typed payload for ESP-failure timeline events by combining
        /// <see cref="DecisionAuditTrailBuilder.Build"/> with a whitelisted merge of
        /// failure-context keys from <paramref name="parameters"/>. The base builder owns
        /// scenario/signal-census/trigger fields; this helper layers in the registry-derived
        /// detail (failureType/errorCode/failedSubcategory/category) plus the conditional
        /// ContinueAnyway hint keys. Emitter-metadata keys (<c>eventType</c>, <c>severity</c>,
        /// etc.) are NOT merged — they belong on the event header. Codex review finding #18.
        /// </summary>
        private static Dictionary<string, object> BuildEspFailureAuditTrail(
            DecisionState postState,
            SessionStage decidedStage,
            string trigger,
            string failureReason,
            IReadOnlyDictionary<string, string> parameters)
        {
            var trail = DecisionAuditTrailBuilder.Build(
                postState: postState,
                decidedStage: decidedStage,
                trigger: trigger,
                failureReason: failureReason);
            for (var i = 0; i < FailureContextKeysWhitelist.Length; i++)
            {
                var key = FailureContextKeysWhitelist[i];
                if (parameters.TryGetValue(key, out var value) && !string.IsNullOrEmpty(value))
                {
                    trail[key] = value;
                }
            }
            return trail;
        }

        /// <summary>
        /// Handle <see cref="DecisionSignalKind.SystemRebootObserved"/>. Records the fact so
        /// WhiteGlove scoring (plan §2.4) can credit the +15 reboot-observed weight, and emits
        /// the <c>system_reboot_detected</c> timeline entry so the session timeline shows the
        /// split between pre-reboot and post-reboot collection. A reboot also re-bases an
        /// esp-exit-variant AdvisoryCompletion window — see
        /// <see cref="RebaseEspExitVariantAdvisoryWindowOnReboot"/>.
        /// </summary>
        private DecisionStep HandleSystemRebootObservedV1(DecisionState state, DecisionSignal signal)
        {
            var nextStep = state.StepIndex + 1;
            var builder = state.ToBuilder()
                .WithStepIndex(nextStep)
                .WithLastAppliedSignalOrdinal(signal.SessionSignalOrdinal);

            if (state.SystemRebootUtc == null)
            {
                builder.SystemRebootUtc = new SignalFact<DateTime>(signal.OccurredAtUtc, signal.SessionSignalOrdinal);
            }

            RecordOobeUpdateRestart(state, builder, signal);
            var rebaseEffects = RebaseEspExitVariantAdvisoryWindowOnReboot(state, builder, signal);

            var newState = builder.Build();
            var transition = BuildTakenTransition(
                before: state,
                signal: signal,
                toStage: state.Stage,
                nextStepIndex: nextStep,
                trigger: nameof(DecisionSignalKind.SystemRebootObserved));

            var timelineParams = new Dictionary<string, string>
            {
                ["eventType"] = SharedConstants.EventTypes.SystemRebootDetected,
                ["reason"] = "prior agent process was terminated by the reboot",
            };
            if (signal.Payload != null)
            {
                if (signal.Payload.TryGetValue("previousExitType", out var previousExitType))
                    timelineParams["previousExitType"] = previousExitType ?? string.Empty;
                if (signal.Payload.TryGetValue("lastBootUtc", out var lastBootUtc))
                    timelineParams["lastBootUtc"] = lastBootUtc ?? string.Empty;
                if (signal.Payload.TryGetValue(SignalPayloadKeys.RestartInitiator, out var initiator)
                    && !string.IsNullOrEmpty(initiator))
                {
                    timelineParams[SignalPayloadKeys.RestartInitiator] = initiator;
                    timelineParams["message"] = RestartInitiators.Describe(initiator);
                    if (signal.Payload.TryGetValue(SignalPayloadKeys.RestartReasonCode, out var reasonCode)
                        && !string.IsNullOrEmpty(reasonCode))
                        timelineParams[SignalPayloadKeys.RestartReasonCode] = reasonCode;
                }
            }

            var timelineEffect = new DecisionEffect(
                DecisionEffectKind.EmitEventTimelineEntry,
                parameters: timelineParams);
            var effects = AppendEffect(rebaseEffects, timelineEffect);

            return new DecisionStep(newState, transition, effects);
        }
    }
}
