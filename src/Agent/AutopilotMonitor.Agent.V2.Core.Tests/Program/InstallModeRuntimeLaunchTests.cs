using System;
using AutopilotMonitor.Agent.V2;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Program
{
    /// <summary>
    /// Pins the two-tier runtime-launch fallback orchestration. A customer device
    /// failed bootstrap 2026-05-11 because WMI Win32_Process.Create returned 2
    /// (Access Denied — Defender ASR rule d1e49aac-...) and the install threw, which
    /// the bootstrap script translated into exit 1, which the next IME run SKIPped
    /// via its pre-flight, leaving the device stuck without a runtime until manual
    /// intervention. These tests fail loudly if a future refactor silently
    /// reintroduces throw-on-WMI-failure or skips the schtasks fallback.
    /// </summary>
    public sealed class InstallModeRuntimeLaunchTests
    {
        [Fact]
        public void Wmi_success_returns_wmi_outcome_and_skips_schtasks_fallback()
        {
            var schtasksInvocations = 0;

            var result = AutopilotMonitor.Agent.V2.Program.DecideRuntimeLaunchOutcome(
                wmiReturnValue: 0u,
                wmiPid: 1234,
                trySchtasks: () => { schtasksInvocations++; return 0; });

            Assert.Equal(AutopilotMonitor.Agent.V2.Program.RuntimeLaunchMethod.Wmi, result.Method);
            Assert.Equal(1234, result.Pid);
            Assert.Equal(0u, result.WmiReturnValue);
            Assert.Equal(0, result.SchtasksExitCode);
            Assert.Equal(0, schtasksInvocations);
            Assert.Contains("PID=1234", result.Diagnostic);
        }

        [Fact]
        public void Wmi_access_denied_falls_back_to_schtasks_success()
        {
            var result = AutopilotMonitor.Agent.V2.Program.DecideRuntimeLaunchOutcome(
                wmiReturnValue: 2u,
                wmiPid: 0,
                trySchtasks: () => 0);

            Assert.Equal(AutopilotMonitor.Agent.V2.Program.RuntimeLaunchMethod.Schtasks, result.Method);
            Assert.Equal(0, result.Pid);
            Assert.Equal(2u, result.WmiReturnValue);
            Assert.Equal(0, result.SchtasksExitCode);
            Assert.Contains("schtasks", result.Diagnostic, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Wmi_access_denied_diagnostic_names_the_defender_asr_rule()
        {
            // Customer-facing log line should make the AV/EDR root cause obvious to support
            // without forcing them to look up WMI return codes or ASR rule GUIDs.
            var result = AutopilotMonitor.Agent.V2.Program.DecideRuntimeLaunchOutcome(
                wmiReturnValue: 2u,
                wmiPid: 0,
                trySchtasks: () => 1);

            Assert.Contains("d1e49aac-8f56-4280-b9ba-993a6d77406c", result.Diagnostic);
            Assert.Contains("Access Denied", result.Diagnostic);
        }

        [Fact]
        public void Non_access_denied_wmi_failure_omits_the_asr_specific_hint()
        {
            // returnValue=8 ('Unknown failure') is not ASR-shaped — don't mislead support.
            var result = AutopilotMonitor.Agent.V2.Program.DecideRuntimeLaunchOutcome(
                wmiReturnValue: 8u,
                wmiPid: 0,
                trySchtasks: () => 1);

            Assert.DoesNotContain("d1e49aac", result.Diagnostic);
            Assert.Contains("returnValue=8", result.Diagnostic);
        }

        [Fact]
        public void Both_paths_fail_returns_deferred_with_both_codes_captured()
        {
            var result = AutopilotMonitor.Agent.V2.Program.DecideRuntimeLaunchOutcome(
                wmiReturnValue: 2u,
                wmiPid: 0,
                trySchtasks: () => 1);

            Assert.Equal(AutopilotMonitor.Agent.V2.Program.RuntimeLaunchMethod.Deferred, result.Method);
            Assert.Equal(0, result.Pid);
            Assert.Equal(2u, result.WmiReturnValue);
            Assert.Equal(1, result.SchtasksExitCode);
            Assert.Contains("BootTrigger", result.Diagnostic);
        }

        [Fact]
        public void Wmi_returnvalue_zero_but_pid_zero_does_not_count_as_success()
        {
            // Defensive: if WBEM lies about success (returnValue=0 but no real ProcessId),
            // treat as failure and exercise the fallback rather than logging a bogus PID.
            var schtasksInvocations = 0;

            var result = AutopilotMonitor.Agent.V2.Program.DecideRuntimeLaunchOutcome(
                wmiReturnValue: 0u,
                wmiPid: 0,
                trySchtasks: () => { schtasksInvocations++; return 0; });

            Assert.Equal(AutopilotMonitor.Agent.V2.Program.RuntimeLaunchMethod.Schtasks, result.Method);
            Assert.Equal(1, schtasksInvocations);
        }

        [Fact]
        public void Try_schtasks_delegate_is_evaluated_lazily()
        {
            // Pins that the WMI-success path costs zero — important because schtasks
            // /Run on the BootTrigger task in OOBE has its own queue-defer cost.
            var schtasksInvocations = 0;

            AutopilotMonitor.Agent.V2.Program.DecideRuntimeLaunchOutcome(
                wmiReturnValue: 0u,
                wmiPid: 9999,
                trySchtasks: () => { schtasksInvocations++; return 1; });

            Assert.Equal(0, schtasksInvocations);
        }

        [Fact]
        public void Null_schtasks_delegate_is_rejected()
        {
            Assert.Throws<ArgumentNullException>(
                () => AutopilotMonitor.Agent.V2.Program.DecideRuntimeLaunchOutcome(
                    wmiReturnValue: 2u,
                    wmiPid: 0,
                    trySchtasks: null!));
        }
    }

    /// <summary>
    /// Pins the task-first launch ordering and the rule that sends an install there
    /// (<c>ClassifyWmiLaunchHazard</c>). WMI Win32_Process.Create runs the runtime with the
    /// caller's token in the caller's session, so two kinds of installer must start it through
    /// the Scheduled Task (fresh full SYSTEM token, session 0) first:
    /// <list type="bullet">
    /// <item><description>MDM LOB MSI installs (EnterpriseDesktopAppManagement CSP → msiexec chain,
    ///   2026-08-17) carry a SYSTEM token with SeTimeZonePrivilege / SeSystemEnvironmentPrivilege
    ///   REMOVED; WMI is only the degraded fallback.</description></item>
    /// <item><description>An installer that is not SYSTEM in session 0 (an administrator's console;
    ///   in OOBE the Shift+F10 window of defaultuser0): its WMI runtime ends when that account
    ///   logs off, in OOBE at the end of the device phase, and the multi-instance guard does not
    ///   see it.</description></item>
    /// </list>
    /// These tests fail loudly if a refactor silently restores WMI-first for either case, drops
    /// the process verification after schtasks /Run, or lets a console installer add a WMI
    /// runtime next to a queued task.
    /// </summary>
    public sealed class InstallModeTaskFirstLaunchTests
    {
        private const AutopilotMonitor.Agent.V2.Program.WmiLaunchHazard Stripped =
            AutopilotMonitor.Agent.V2.Program.WmiLaunchHazard.StrippedToken;
        private const AutopilotMonitor.Agent.V2.Program.WmiLaunchHazard Foreign =
            AutopilotMonitor.Agent.V2.Program.WmiLaunchHazard.ForeignLogonSession;

        // ------------------------------------------------------------ which install goes task-first

        [Theory]
        // SYSTEM in session 0 with a full token: the Intune platform script.
        [InlineData(true, 0, true, nameof(AutopilotMonitor.Agent.V2.Program.WmiLaunchHazard.None))]
        // SYSTEM in session 0, privileges removed: the MSI that the MDM channel installs.
        [InlineData(true, 0, false, nameof(AutopilotMonitor.Agent.V2.Program.WmiLaunchHazard.StrippedToken))]
        // An administrator's console: in OOBE the Shift+F10 window of defaultuser0.
        [InlineData(false, 1, true, nameof(AutopilotMonitor.Agent.V2.Program.WmiLaunchHazard.ForeignLogonSession))]
        // SYSTEM, but inside a user's session: it ends with that session all the same.
        [InlineData(true, 2, true, nameof(AutopilotMonitor.Agent.V2.Program.WmiLaunchHazard.ForeignLogonSession))]
        // Not SYSTEM in session 0: a service account.
        [InlineData(false, 0, true, nameof(AutopilotMonitor.Agent.V2.Program.WmiLaunchHazard.ForeignLogonSession))]
        // Both hazards at once: the session decides.
        [InlineData(false, 1, false, nameof(AutopilotMonitor.Agent.V2.Program.WmiLaunchHazard.ForeignLogonSession))]
        // A session that could not be read counts as a foreign one.
        [InlineData(true, -1, true, nameof(AutopilotMonitor.Agent.V2.Program.WmiLaunchHazard.ForeignLogonSession))]
        public void The_caller_decides_whether_wmi_may_start_the_runtime(
            bool isSystem, int sessionId, bool holdsTimeZonePrivilege, string expected)
        {
            // The hazard travels as its name: the enum is internal to the agent.
            Assert.Equal(
                expected,
                AutopilotMonitor.Agent.V2.Program.ClassifyWmiLaunchHazard(isSystem, sessionId, holdsTimeZonePrivilege).ToString());
        }

        // ------------------------------------------------------------ an installer in a foreign session

        [Fact]
        public void A_foreign_session_gets_the_task_runtime_and_never_touches_wmi()
        {
            var wmiInvocations = 0;

            var result = AutopilotMonitor.Agent.V2.Program.DecideTaskFirstLaunchOutcome(
                hazard: Foreign,
                trySchtasks: () => 0,
                verifyRuntimePid: () => 4321,
                tryWmi: () => { wmiInvocations++; return new AutopilotMonitor.Agent.V2.Program.WmiLaunchAttempt(0u, 9999); });

            Assert.Equal(AutopilotMonitor.Agent.V2.Program.RuntimeLaunchMethod.Schtasks, result.Method);
            Assert.Equal(4321, result.Pid);
            Assert.Equal(0, wmiInvocations);
            Assert.Contains("not SYSTEM in session 0", result.Diagnostic);
            Assert.DoesNotContain("restricted", result.Diagnostic, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void A_foreign_session_waits_for_a_queued_task_instead_of_doubling_it_with_wmi()
        {
            // The queued task may start a moment later, as SYSTEM in session 0. A WMI runtime in
            // the caller's session is invisible to that start's multi-instance guard.
            var wmiInvocations = 0;

            var result = AutopilotMonitor.Agent.V2.Program.DecideTaskFirstLaunchOutcome(
                hazard: Foreign,
                trySchtasks: () => 0,
                verifyRuntimePid: () => 0,
                tryWmi: () => { wmiInvocations++; return new AutopilotMonitor.Agent.V2.Program.WmiLaunchAttempt(0u, 777); });

            Assert.Equal(AutopilotMonitor.Agent.V2.Program.RuntimeLaunchMethod.Schtasks, result.Method);
            Assert.Equal(0, result.Pid);
            Assert.Equal(0, result.SchtasksExitCode);
            Assert.Equal(0, wmiInvocations);
            Assert.Contains("WMI is not tried", result.Diagnostic);
            Assert.Contains("BootTrigger", result.Diagnostic);
        }

        [Fact]
        public void A_foreign_session_falls_back_to_wmi_when_the_task_cannot_be_queued_and_says_what_that_costs()
        {
            var verifyInvocations = 0;

            var result = AutopilotMonitor.Agent.V2.Program.DecideTaskFirstLaunchOutcome(
                hazard: Foreign,
                trySchtasks: () => 1,
                verifyRuntimePid: () => { verifyInvocations++; return 0; },
                tryWmi: () => new AutopilotMonitor.Agent.V2.Program.WmiLaunchAttempt(0u, 555));

            Assert.Equal(AutopilotMonitor.Agent.V2.Program.RuntimeLaunchMethod.Wmi, result.Method);
            Assert.Equal(555, result.Pid);
            Assert.Equal(1, result.SchtasksExitCode);
            Assert.Equal(0, verifyInvocations);
            Assert.Contains("INSTALLING ACCOUNT", result.Diagnostic);
            Assert.Contains("logs off", result.Diagnostic);
            Assert.DoesNotContain("RESTRICTED TOKEN", result.Diagnostic);
        }

        [Fact]
        public void A_foreign_session_defers_to_the_boot_trigger_when_both_paths_fail()
        {
            var result = AutopilotMonitor.Agent.V2.Program.DecideTaskFirstLaunchOutcome(
                hazard: Foreign,
                trySchtasks: () => 1,
                verifyRuntimePid: () => 0,
                tryWmi: () => new AutopilotMonitor.Agent.V2.Program.WmiLaunchAttempt(2u, 0));

            Assert.Equal(AutopilotMonitor.Agent.V2.Program.RuntimeLaunchMethod.Deferred, result.Method);
            Assert.Equal(2u, result.WmiReturnValue);
            Assert.Equal(1, result.SchtasksExitCode);
            Assert.Contains("BootTrigger", result.Diagnostic);
        }

        // ------------------------------------------------------------ a stripped SYSTEM token

        [Fact]
        public void Schtasks_success_with_verified_pid_returns_schtasks_and_never_touches_wmi()
        {
            var wmiInvocations = 0;

            var result = AutopilotMonitor.Agent.V2.Program.DecideTaskFirstLaunchOutcome(
                hazard: Stripped,
                trySchtasks: () => 0,
                verifyRuntimePid: () => 4321,
                tryWmi: () => { wmiInvocations++; return new AutopilotMonitor.Agent.V2.Program.WmiLaunchAttempt(0u, 9999); });

            Assert.Equal(AutopilotMonitor.Agent.V2.Program.RuntimeLaunchMethod.Schtasks, result.Method);
            Assert.Equal(4321, result.Pid);
            Assert.Equal(0, result.SchtasksExitCode);
            Assert.Equal(0, wmiInvocations);
            Assert.Contains("full SYSTEM token", result.Diagnostic);
            Assert.Contains("PID=4321", result.Diagnostic);
        }

        [Fact]
        public void Schtasks_queued_but_no_process_appears_falls_back_to_wmi()
        {
            var result = AutopilotMonitor.Agent.V2.Program.DecideTaskFirstLaunchOutcome(
                hazard: Stripped,
                trySchtasks: () => 0,
                verifyRuntimePid: () => 0,
                tryWmi: () => new AutopilotMonitor.Agent.V2.Program.WmiLaunchAttempt(0u, 777));

            Assert.Equal(AutopilotMonitor.Agent.V2.Program.RuntimeLaunchMethod.Wmi, result.Method);
            Assert.Equal(777, result.Pid);
            Assert.Contains("no runtime process appeared", result.Diagnostic);
        }

        [Fact]
        public void Schtasks_failure_skips_verification_and_falls_back_to_wmi()
        {
            var verifyInvocations = 0;

            var result = AutopilotMonitor.Agent.V2.Program.DecideTaskFirstLaunchOutcome(
                hazard: Stripped,
                trySchtasks: () => 1,
                verifyRuntimePid: () => { verifyInvocations++; return 0; },
                tryWmi: () => new AutopilotMonitor.Agent.V2.Program.WmiLaunchAttempt(0u, 555));

            Assert.Equal(AutopilotMonitor.Agent.V2.Program.RuntimeLaunchMethod.Wmi, result.Method);
            Assert.Equal(0, verifyInvocations);
            Assert.Equal(1, result.SchtasksExitCode);
        }

        [Fact]
        public void Wmi_fallback_diagnostic_warns_that_the_runtime_stays_degraded()
        {
            // Support line: a restricted-token WMI launch means timezone auto-set / firmware
            // reads will fail for this runtime instance — the log must say so explicitly.
            var result = AutopilotMonitor.Agent.V2.Program.DecideTaskFirstLaunchOutcome(
                hazard: Stripped,
                trySchtasks: () => 1,
                verifyRuntimePid: () => 0,
                tryWmi: () => new AutopilotMonitor.Agent.V2.Program.WmiLaunchAttempt(0u, 555));

            Assert.Contains("RESTRICTED TOKEN", result.Diagnostic);
            Assert.Contains("timezone", result.Diagnostic, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Both_paths_fail_returns_deferred_with_both_codes_captured()
        {
            var result = AutopilotMonitor.Agent.V2.Program.DecideTaskFirstLaunchOutcome(
                hazard: Stripped,
                trySchtasks: () => 1,
                verifyRuntimePid: () => 0,
                tryWmi: () => new AutopilotMonitor.Agent.V2.Program.WmiLaunchAttempt(2u, 0));

            Assert.Equal(AutopilotMonitor.Agent.V2.Program.RuntimeLaunchMethod.Deferred, result.Method);
            Assert.Equal(0, result.Pid);
            Assert.Equal(2u, result.WmiReturnValue);
            Assert.Equal(1, result.SchtasksExitCode);
            Assert.Contains("BootTrigger", result.Diagnostic);
        }

        [Fact]
        public void Wmi_returnvalue_zero_but_pid_zero_does_not_count_as_success()
        {
            var result = AutopilotMonitor.Agent.V2.Program.DecideTaskFirstLaunchOutcome(
                hazard: Stripped,
                trySchtasks: () => 1,
                verifyRuntimePid: () => 0,
                tryWmi: () => new AutopilotMonitor.Agent.V2.Program.WmiLaunchAttempt(0u, 0));

            Assert.Equal(AutopilotMonitor.Agent.V2.Program.RuntimeLaunchMethod.Deferred, result.Method);
        }

        [Fact]
        public void Null_delegates_are_rejected()
        {
            Func<int> zero = () => 0;
            Func<AutopilotMonitor.Agent.V2.Program.WmiLaunchAttempt> wmi =
                () => new AutopilotMonitor.Agent.V2.Program.WmiLaunchAttempt(0u, 1);

            Assert.Throws<ArgumentNullException>(
                () => AutopilotMonitor.Agent.V2.Program.DecideTaskFirstLaunchOutcome(Stripped, null!, zero, wmi));
            Assert.Throws<ArgumentNullException>(
                () => AutopilotMonitor.Agent.V2.Program.DecideTaskFirstLaunchOutcome(Stripped, zero, null!, wmi));
            Assert.Throws<ArgumentNullException>(
                () => AutopilotMonitor.Agent.V2.Program.DecideTaskFirstLaunchOutcome(Stripped, zero, zero, null!));
        }
    }
}
