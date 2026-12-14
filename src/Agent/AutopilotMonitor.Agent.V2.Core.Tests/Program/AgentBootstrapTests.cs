using System;
using System.IO;
using System.Linq;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Security;
using AutopilotMonitor.Agent.V2.Core.Tests.Harness;
using AutopilotMonitor.Agent.V2.Runtime;
using Newtonsoft.Json;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Program
{
    /// <summary>
    /// Tests for <see cref="AgentBootstrap.Run"/>: the Phase 1+2 extract from
    /// <c>Program.RunAgent</c>. Covers the V1-parity exit-code mapping
    /// (0 = guard handled, 2 = no TenantId, 3 = await timeout) and the Continue-payload shape.
    /// </summary>
    public sealed class AgentBootstrapTests
    {
        private const string EnrollmentCompleteMarkerFileName = "enrollment-complete.marker";
        private const string StateSubdirectory = "State";

        // Run builds the backend addresses of a real run, and the emergency break reports to
        // them. Every test passes its arguments through RunArgs: the address argument leaves the
        // run a single address, a host that does not resolve, so no report reaches a backend.
        private const string UnresolvableAddress = "https://example.invalid";

        private static string[] RunArgs(params string[] args)
            => args.Concat(new[] { "--api-url", UnresolvableAddress }).ToArray();

        private static AgentLogger NewLogger(string path)
            => new AgentLogger(Path.Combine(path, "logs"), AgentLogLevel.Info);

        private static string EnsureStateDir(string root)
        {
            var stateDir = Path.Combine(root, StateSubdirectory);
            Directory.CreateDirectory(stateDir);
            return stateDir;
        }

        [Fact]
        public void RunArgs_leave_a_run_no_address_but_the_unresolvable_one()
        {
            var cfg = AutopilotMonitor.Agent.V2.Program.BuildAgentConfiguration(
                args: RunArgs("--no-cleanup"),
                tenantId: null,
                sessionId: null,
                bootstrapConfig: null,
                awaitConfig: null);

            Assert.Equal(UnresolvableAddress, cfg.ApiBaseUrl);
            Assert.Null(cfg.ApiFallbackBaseUrl);
            Assert.Null(cfg.DistressBaseUrl);
        }

        [Fact]
        public void Run_returns_exit_zero_when_enrollment_complete_marker_present()
        {
            using var tmp = new TempDirectory();
            var stateDir = EnsureStateDir(tmp.Path);
            File.WriteAllText(Path.Combine(stateDir, EnrollmentCompleteMarkerFileName), "previous session completed");

            var logger = NewLogger(tmp.Path);
            // --no-cleanup disables SelfDestructOnComplete so the marker-handler short-circuits
            // without invoking the real CleanupService (no Scheduled-Task / file side effects).
            var args = RunArgs("--no-cleanup");

            var result = AgentBootstrap.Run(args, logger, tmp.Path, Path.Combine(tmp.Path, "logs"), stateDir, consoleMode: false);

            Assert.True(result.ShouldExit);
            Assert.Equal(0, result.ExitCode);
        }

        [Fact]
        public void Run_returns_exit_zero_when_session_age_exceeds_emergency_break_max()
        {
            using var tmp = new TempDirectory();
            var stateDir = EnsureStateDir(tmp.Path);

            // Seed a session whose creation timestamp is far older than the default
            // AbsoluteMaxSessionHours.
            var persistence = new SessionIdPersistence(tmp.Path);
            persistence.GetOrCreate();
            persistence.SaveSessionCreatedAt(DateTime.UtcNow.AddDays(-30));

            var logger = NewLogger(tmp.Path);
            var args = RunArgs("--no-cleanup");

            var result = AgentBootstrap.Run(args, logger, tmp.Path, Path.Combine(tmp.Path, "logs"), stateDir, consoleMode: false);

            Assert.True(result.ShouldExit);
            Assert.Equal(0, result.ExitCode);
        }

        [Fact]
        public void Run_returns_continue_when_bootstrap_config_provides_tenant()
        {
            using var tmp = new TempDirectory();
            var stateDir = EnsureStateDir(tmp.Path);

            // Persist a bootstrap-config.json so the TenantId resolution falls back to it
            // when the registry has no enrollment for this test machine.
            var bootstrapConfig = new
            {
                tenantId = "00000000-0000-0000-0000-000000000123",
                bootstrapToken = "dummy-token-for-test"
            };
            File.WriteAllText(
                Path.Combine(tmp.Path, "bootstrap-config.json"),
                JsonConvert.SerializeObject(bootstrapConfig));

            var logger = NewLogger(tmp.Path);
            var args = RunArgs("--no-cleanup", "--bootstrap-token", "dummy-token-for-test");

            var result = AgentBootstrap.Run(args, logger, tmp.Path, Path.Combine(tmp.Path, "logs"), stateDir, consoleMode: false);

            Assert.False(result.ShouldExit);
            Assert.NotNull(result.AgentConfig);
            Assert.NotNull(result.SessionPersistence);
            Assert.NotNull(result.PreviousExit);
            Assert.NotNull(result.CleanupServiceFactory);
            // TenantId may come from registry on a real enrollment-host, or from bootstrap-config
            // on a fresh test box. Either is valid; we only require it to be non-empty.
            Assert.False(string.IsNullOrEmpty(result.AgentConfig.TenantId));
            // SessionId is provisioned by GetOrCreate inside Bootstrap.
            Assert.False(string.IsNullOrEmpty(result.AgentConfig.SessionId));
        }

        [Fact]
        public void Run_handles_first_run_previousExit_classification()
        {
            using var tmp = new TempDirectory();
            var stateDir = EnsureStateDir(tmp.Path);

            // No prior markers, no clean-exit, no crash log → DetectPreviousExit returns first_run.
            var bootstrapConfig = new { tenantId = "00000000-0000-0000-0000-000000000123" };
            File.WriteAllText(
                Path.Combine(tmp.Path, "bootstrap-config.json"),
                JsonConvert.SerializeObject(bootstrapConfig));

            var logger = NewLogger(tmp.Path);
            var args = RunArgs("--no-cleanup", "--bootstrap-token", "dummy");

            var result = AgentBootstrap.Run(args, logger, tmp.Path, Path.Combine(tmp.Path, "logs"), stateDir, consoleMode: false);

            Assert.False(result.ShouldExit);
            Assert.Equal("first_run", result.PreviousExit.ExitType);
            Assert.False(result.IsWhiteGloveResume);
        }
    }
}
