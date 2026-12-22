namespace AutopilotMonitor.DecisionCore.Engine
{
    /// <summary>
    /// Canonical deadline identifiers. Plan §2.6 pflicht-deadlines.
    /// <para>
    /// Every decision-relevant timer in the engine uses one of these names. The
    /// <see cref="State.ActiveDeadline"/> record is keyed on <see cref="State.ActiveDeadline.Name"/>,
    /// so a re-scheduled deadline with the same name replaces the prior entry (see
    /// <c>DecisionStateBuilder.AddDeadline</c>). The name also appears in the
    /// <c>DeadlineFired</c> signal payload under <see cref="SignalPayloadKeys.Deadline"/>.
    /// </para>
    /// </summary>
    public static class DeadlineNames
    {
        /// <summary>
        /// Post-ESP-exit grace period for Hello resolution. Plan §2.7 (300 s built in; a tenant
        /// can extend it to 3600 s via <c>HelloWaitTimeoutSeconds</c>).
        /// </summary>
        public const string HelloSafety = "hello_safety";

        /// <summary>Brief settle window after ESP exit before we emit completion.</summary>
        public const string EspSettle = "esp_settle";

        /// <summary>Detects "no ESP at all" for self-deploying / device-only paths.</summary>
        public const string DeviceOnlyEspDetection = "device_only_esp_detection";

        /// <summary>Safety net for device-only sessions that never arrive at a terminal signal.</summary>
        public const string DeviceOnlySafety = "device_only_safety";

        /// <summary>Secondary Hello wait window (separate from HelloSafety; plan §2.7).</summary>
        public const string HelloWait = "hello_wait";

        /// <summary>Periodic classifier-tick every 30 s — replaces legacy signal-correlated loop.</summary>
        public const string ClassifierTick = "classifier_tick";

        /// <summary>
        /// Brief grace window (~5 s) between both-prerequisites-resolved and Completed.
        /// Gives the reducer-emitted <c>phase_transition(FinalizingSetup)</c> and the terminal
        /// <c>enrollment_complete</c> effect time to reach the backend before
        /// <see cref="State.SessionStageExtensions.IsTerminal"/> fires and
        /// <c>EnrollmentTerminationHandler</c> drains the spool. Plan §5 Fix 6.
        /// </summary>
        public const string FinalizingGrace = "finalizing_grace";

        /// <summary>
        /// Hard 60-min timeout from RealmJoin-detected. When fired without phase 110 being
        /// observed, the gate closes anyway with <c>realmjoinOutcome=Timeout</c> so the
        /// session can complete (Classic Finalizing or SelfDeploying-direct path).
        /// </summary>
        public const string RealmJoinTimeout = "realmjoin_timeout";

        /// <summary>
        /// Completion-dead-end resolution window. Armed by two sites: (a) an
        /// <c>EspTerminalFailure</c> defanged to an <c>esp_failure_advisory</c> (session
        /// 8bc1180f — Apps subcategory failed, so the registry-driven
        /// <c>AccountSetupProvisioningComplete</c> can never arrive), and (b) a guard-blocked
        /// <c>esp_exiting</c> observed after AccountSetup entry (session 1ec8f4c6 — the ESP
        /// page closed normally while AccountSetup/Apps was still in_progress; no failure ever
        /// fires, same dead-end). Without it the session would idle until the max-lifetime
        /// watchdog with no terminal verdict. When this deadline fires the engine resolves the
        /// session either way: Completed when the real-user completion conjunction holds
        /// (Desktop + Hello + genuine IME user-session evidence), Failed otherwise — except
        /// that the esp-exit variant first checks two false-positive guards (session 1924092e,
        /// 2026-07-10: a pre-sign-in IME AccountSetup line let a Device→Account handoff exit
        /// arm the window, which then failed a live enrollment mid-install): a reboot while
        /// armed cancels the window, and enforcement progress since arming re-arms it instead
        /// of failing. During the OOBE update phase (Windows/.NET update activity after the ESP
        /// exit, no real user yet — D-310) the window re-arms within the phase's own bounds: the
        /// update cap, the sign-in window after the update, one window after the sign-in.
        /// </summary>
        public const string AdvisoryCompletion = "advisory_completion";

        /// <summary>
        /// Device Preparation completion backstop (afee7ae0, 2026-08-18). WDP has no ESP,
        /// so none of the ESP-derived resolution deadlines (HelloSafety, AdvisoryCompletion)
        /// can ever arm there — a WDP session whose Hello never resolves would park until
        /// the agent max-lifetime watchdog with no verdict. Armed by
        /// <c>HandleDesktopArrivedV1</c> when the desktop arrives on a DevicePreparation
        /// session without completing in the same step; on fire the session resolves like
        /// the HelloSafety timeout (synthetic <c>HelloOutcome=Timeout</c> + completion —
        /// the desktop is present by construction of the arming site).
        /// </summary>
        public const string DevicePrepCompletion = "device_prep_completion";
    }

    /// <summary>
    /// Well-known payload keys on a <see cref="Signals.DecisionSignal"/>.
    /// </summary>
    public static class SignalPayloadKeys
    {
        /// <summary>On <c>DeadlineFired</c>: the deadline name from <see cref="DeadlineNames"/>.</summary>
        public const string Deadline = "deadline";

        /// <summary>
        /// On <c>DeadlineFired</c>: the deadline's <see cref="State.ActiveDeadline.DueAtUtc"/> as an
        /// ISO-8601 round-trip string. The signal's <c>OccurredAtUtc</c> is the time the timer
        /// actually fired (which trails the due time after standby or an agent restart); stale-fire
        /// guards that must identify the deadline incarnation read this key via
        /// <c>DecisionEngine.DeadlineDueAtUtc</c>.
        /// </summary>
        public const string DeadlineDueAtUtc = "deadlineDueAtUtc";

        /// <summary>On <c>EspPhaseChanged</c>: the raw phase name as observed by the collector.</summary>
        public const string EspPhase = "phase";

        /// <summary>On <c>HelloResolved</c>: outcome string (e.g. Success, Timeout, Skipped).</summary>
        public const string HelloOutcome = "outcome";

        /// <summary>On <c>AadUserJoinedLate</c>: user presence indicator ("true" / "false").</summary>
        public const string AadJoinedWithUser = "aadJoinedWithUser";

        /// <summary>
        /// On <c>WhiteGloveShellCoreSuccess</c>: "true" / "false" — whether the ESP registry
        /// showed an AccountSetup subcategory past <c>notStarted</c> when the agent observed the
        /// Shell-Core WhiteGlove_Success event. Missing (registry not read yet, or agents
        /// predating the key) → the fact stays unset and the sealing classifier keeps the
        /// IME-phase AccountSetup excluder.
        /// </summary>
        public const string AccountSetupProgress = "accountSetupProgress";

        /// <summary>On <c>ImeUserSessionCompleted</c>: matched pattern id.</summary>
        public const string ImePatternId = "patternId";

        /// <summary>On <c>EspConfigDetected</c>: "true" / "false"; missing → fact is not set.</summary>
        public const string SkipUserEsp = "skipUserEsp";

        /// <summary>On <c>EspConfigDetected</c>: "true" / "false"; missing → fact is not set.</summary>
        public const string SkipDeviceEsp = "skipDeviceEsp";

        /// <summary>
        /// On <c>EspConfigDetected</c>: integer minutes parsed from the FirstSync
        /// <c>SyncFailureTimeout</c> registry value (Intune ESP setting
        /// "Show error when installation takes longer than"). Missing → fact stays unset.
        /// Surfaced into <c>app_install_failed</c> messages on terminal ESP-Apps timeout and
        /// into the <c>enrollment_failed</c> audit payload.
        /// </summary>
        public const string EspSyncFailureTimeoutMinutes = "espSyncFailureTimeoutMinutes";

        /// <summary>
        /// On <c>EspConfigDetected</c>: "true" / "false" decoded from bit 4 of the FirstSync
        /// <c>BlockInStatusPage</c> bitmask (Intune ESP setting "Allow users to use device if
        /// installation error occurs"). When true the ESP failure screen presents a
        /// "Continue anyway" button — the user can dismiss the ESP and reach the desktop
        /// after the monitor already observed a terminal failure on the agent side.
        /// Missing → fact stays unset.
        /// </summary>
        public const string EspAllowContinueAnyway = "espAllowContinueAnyway";

        /// <summary>
        /// On <c>EspConfigDetected</c>: "true" when the tenant opted into the
        /// Continue-Anyway observation mode (operator-set
        /// <c>EnableEspContinueAnywayObservation</c> tenant setting, stamped into the signal
        /// payload by the agent from RemoteConfig — NOT an ESP registry fact). Only stamped
        /// when enabled; missing → fact stays unset and a Device-phase ESP terminal failure
        /// keeps the immediate hard-fail semantics.
        /// </summary>
        public const string EspContinueAnywayObservationEnabled = "espContinueAnywayObservationEnabled";

        /// <summary>On <c>HelloPolicyDetected</c>: "true" / "false". PR4 (882fef64 debrief).</summary>
        public const string HelloEnabled = "helloEnabled";

        /// <summary>On <c>HelloPolicyDetected</c>: source string (e.g. "csp", "gpo", "registry"). Optional.</summary>
        public const string HelloPolicySource = "policySource";

        /// <summary>On <c>SessionStarted</c>: literal "v1" / "v2" from <c>EnrollmentRegistryDetector.DetectEnrollmentType()</c>.</summary>
        public const string EnrollmentType = "enrollmentType";

        /// <summary>
        /// On <c>EnrollmentFactsObserved</c>: "true" when the v2 verdict came from the
        /// deterministic Device Preparation marker (BootstrapperAgent ExecutionContext)
        /// rather than the CloudAssigned* fallback rules. Lifts the DevicePreparation
        /// profile seed to High confidence — the fallback rules stay Medium because they
        /// can in principle fire on ESP-less classic profiles.
        /// </summary>
        public const string EnrollmentTypeDeterministic = "enrollmentTypeDeterministic";

        /// <summary>On <c>SessionStarted</c>: "true" / "false" from <c>EnrollmentRegistryDetector.DetectHybridJoin()</c>.</summary>
        public const string IsHybridJoin = "isHybridJoin";

        /// <summary>
        /// On <c>EnrollmentFactsObserved</c>: "true" / "false" from
        /// <c>EnrollmentRegistryDetector.DetectSelfDeployingProfile()</c> —
        /// <c>CloudAssignedOobeConfig</c> bits 0x20|0x40, the registry-deterministic
        /// self-deploying profile marker (session 320b3bf7 kiosk completion fix).
        /// </summary>
        public const string IsSelfDeployingProfile = "isSelfDeployingProfile";

        /// <summary>
        /// On <c>EnrollmentFactsObserved</c>: "true" / "false" from
        /// <c>CloudPcDetector.DetectIsCloudPc()</c> — the Windows 365 Cloud PC marker AND
        /// (Windows365 registry key + CloudManagedDesktopExtension service). On a Cloud PC
        /// first connect the Device-ESP phase already ran headless at provisioning time, so
        /// the engine must expect the session to start at Account Setup with no DeviceSetup
        /// signals ever arriving.
        /// </summary>
        public const string IsCloudPc = "isCloudPc";

        /// <summary>
        /// On <c>EnrollmentFactsObserved</c>: the tenant's Hello wait in seconds (remote config
        /// <c>HelloWaitTimeoutSeconds</c>, stamped by the agent — NOT a registry fact). Only
        /// stamped when it extends the built-in 300 s <see cref="DeadlineNames.HelloSafety"/>
        /// window; missing → the built-in window.
        /// </summary>
        public const string HelloWaitTimeoutSeconds = "helloWaitTimeoutSeconds";

        /// <summary>
        /// On <c>EnrollmentFactsObserved</c>: the mode of the OOBE update phase (remote config
        /// <c>OobeUpdatePhaseMode</c>, stamped by the agent at every start — <c>Off</c>,
        /// <c>Shadow</c> or <c>Active</c>, see <see cref="State.OobeUpdatePhaseModes"/>). Missing →
        /// the engine treats the phase as <c>Shadow</c>.
        /// </summary>
        public const string OobeUpdatePhaseMode = "oobeUpdatePhaseMode";

        /// <summary>
        /// On <c>SystemRebootObserved</c>: file name of the process that initiated the restart, or one
        /// of <see cref="RestartInitiators"/>. Missing → the agent predates the field.
        /// </summary>
        public const string RestartInitiator = "restartInitiator";

        /// <summary>On <c>SystemRebootObserved</c>: the shutdown reason code; missing without a process.</summary>
        public const string RestartReasonCode = "restartReasonCode";

        // --- InformationalEvent payload (plan §1.3, single-rail refactor) ------------
        // Mirrors the EnrollmentEvent fields the reducer must reconstruct for the
        // EmitEventTimelineEntry effect. EventType / Source are mandatory; the rest are
        // optional. Missing Severity defaults to Info, missing ImmediateUpload defaults
        // to false. DataJson, when present, is a JSON object whose properties are merged
        // into the effect parameter dictionary as individual string entries.

        /// <summary>On <c>InformationalEvent</c>: mandatory. Becomes <c>EnrollmentEvent.EventType</c>.</summary>
        public const string EventType = "eventType";

        /// <summary>On <c>InformationalEvent</c>: mandatory. Becomes <c>EnrollmentEvent.Source</c>.</summary>
        public const string Source = "source";

        /// <summary>On <c>InformationalEvent</c>: optional. Becomes <c>EnrollmentEvent.Message</c>.</summary>
        public const string Message = "message";

        /// <summary>On <c>InformationalEvent</c>: optional. Enum-name string (e.g. "Info", "Warning", "Error"); unknown / missing → Info.</summary>
        public const string Severity = "severity";

        /// <summary>On <c>InformationalEvent</c>: optional. "true" / "false"; missing → false.</summary>
        public const string ImmediateUpload = "immediateUpload";

        /// <summary>
        /// On <c>InformationalEvent</c>: reserved for future JSON-blob expansion in the
        /// emitter (plan §1.3). Currently pass-through — the reducer forwards this key
        /// verbatim into the effect parameters, where it ends up as a flat string in
        /// <c>EnrollmentEvent.Data</c>. Senders should prefer flat payload keys directly;
        /// keeping the constant avoids churn if a later commit wires up JSON parsing.
        /// </summary>
        public const string DataJson = "dataJson";
    }
}
