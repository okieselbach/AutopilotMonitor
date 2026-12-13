using System;
using System.IO;
using System.Net;
using System.Net.Http;
using AutopilotMonitor.Agent.V2.Core.Configuration;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Transport;
using AutopilotMonitor.Agent.V2.Core.Security;
using AutopilotMonitor.Agent.V2.Core.Tests.Harness;
using AutopilotMonitor.Agent.V2.Core.Transport;
using AutopilotMonitor.Agent.V2.Runtime;
using AutopilotMonitor.DecisionCore.Engine;
using AutopilotMonitor.Shared.Models;
using Xunit;
using static AutopilotMonitor.Agent.V2.Core.Tests.Harness.HostAnswers;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Program
{
    /// <summary>
    /// Tests for <see cref="AgentRuntimeConfig"/>: Phase 4 extract from <c>Program.RunAgent</c>.
    /// The Resolve path itself depends on live HTTP / WMI / cert-store side effects that
    /// are exercised by the existing scenario suite; here we cover the contract surface
    /// (RuntimeConfigBundle property mapping + argument validation) and the second half of an
    /// endpoint migration, which needs none of them.
    /// </summary>
    public sealed class AgentRuntimeConfigTests
    {
        private static AgentLogger NewLogger(string path)
            => new AgentLogger(Path.Combine(path, "logs"), AgentLogLevel.Info);

        private static AgentConfiguration MinimalConfig()
            => new AgentConfiguration
            {
                ApiBaseUrl = "https://example.invalid",
                TenantId = "00000000-0000-0000-0000-000000000123",
                SessionId = "11111111-1111-1111-1111-111111111111",
                BootstrapToken = "test-token",
                UseBootstrapTokenAuth = true,
                UseClientCertAuth = false,
                MaxAuthFailures = 3,
                AuthFailureTimeoutMinutes = 30,
            };

        [Fact]
        public void RuntimeConfigBundle_ctor_preserves_all_fields()
        {
            using var tmp = new TempDirectory();
            var logger = NewLogger(tmp.Path);
            var auth = BackendClientFactory.BuildAuthClients(MinimalConfig(), agentVersion: "1.0", logger: logger);

            // Build the supporting state without going through Resolve (which would fetch
            // from a real backend). We exercise the bundle-shape contract here.
            var rcs = new AutopilotMonitor.Agent.V2.Core.Configuration.RemoteConfigService(
                auth.BackendApiClient, "tenant-x", logger,
                auth.EmergencyReporter, auth.AuthFailureTracker);
            var rc = new AgentConfigResponse();
            var merge = new RemoteConfigMergeResult();

            var bundle = new RuntimeConfigBundle(rcs, rc, merge);

            Assert.Same(rcs, bundle.RemoteConfigService);
            Assert.Same(rc, bundle.RemoteConfig);
            Assert.Same(merge, bundle.MergeResult);
        }

        [Fact]
        public void Resolve_throws_on_null_agent_config()
        {
            using var tmp = new TempDirectory();
            var logger = NewLogger(tmp.Path);
            var auth = BackendClientFactory.BuildAuthClients(MinimalConfig(), agentVersion: "1.0", logger: logger);

            Assert.Throws<ArgumentNullException>(
                () => AgentRuntimeConfig.Resolve(null, auth, "1.0", consoleMode: false, logger: logger));
        }

        [Fact]
        public void Resolve_throws_on_null_auth_bundle()
        {
            using var tmp = new TempDirectory();
            var logger = NewLogger(tmp.Path);

            Assert.Throws<ArgumentNullException>(
                () => AgentRuntimeConfig.Resolve(MinimalConfig(), auth: null, agentVersion: "1.0", consoleMode: false, logger: logger));
        }

        [Fact]
        public void Resolve_throws_on_null_logger()
        {
            using var tmp = new TempDirectory();
            var logger = NewLogger(tmp.Path);
            var auth = BackendClientFactory.BuildAuthClients(MinimalConfig(), agentVersion: "1.0", logger: logger);

            Assert.Throws<ArgumentNullException>(
                () => AgentRuntimeConfig.Resolve(MinimalConfig(), auth, "1.0", consoleMode: false, logger: null));
        }

        // ============================================================ SettleBackendAddress

        [Fact]
        public void SettleBackendAddress_keeps_a_run_without_an_answer_at_the_fallback_address_and_warns()
        {
            using var tmp = new TempDirectory();
            var endpoints = new BackendEndpointSelector("https://device.invalid", "https://previous.invalid");
            endpoints.RememberFailedStartRound("timeout", "dns");

            AgentRuntimeConfig.SettleBackendAddress(endpoints, NewLogger(tmp.Path));

            Assert.False(endpoints.AwaitsStartDecision);
            Assert.Equal("https://previous.invalid", endpoints.Current);
            Assert.Equal("unreachable", endpoints.Fallback!.Reason);
            Assert.Contains(
                "[WARN] No backend address answered at start (preferred: timeout; fallback: dns). Staying with https://previous.invalid for this run.",
                tmp.ReadLogs());
        }

        [Theory]
        [InlineData(false, "https://device.invalid")]
        [InlineData(true, "https://previous.invalid")]
        public void SettleBackendAddress_names_the_address_the_fetch_chose_and_changes_nothing(bool fellBack, string expected)
        {
            using var tmp = new TempDirectory();
            var endpoints = new BackendEndpointSelector("https://device.invalid", "https://previous.invalid");
            if (fellBack) endpoints.SettleOnFallback("connect", null);
            else endpoints.SettleOnPreferred();

            AgentRuntimeConfig.SettleBackendAddress(endpoints, NewLogger(tmp.Path));

            Assert.Equal(expected, endpoints.Current);
            Assert.Equal(fellBack ? "connect" : null, endpoints.Fallback?.Reason);
            var log = tmp.ReadLogs();
            Assert.Contains($"[INFO] Backend address for this run: {expected}", log);
            Assert.DoesNotContain("[WARN]", log);
        }

        // ============================================================ ResolveAtMigrationTarget

        private const string Device = "https://device.example";
        private const string Legacy = "https://legacy.example";

        /// <summary>
        /// A run on <see cref="Device"/> whose first config named <see cref="Legacy"/>: what
        /// <c>Resolve</c> hands to <c>ResolveAtMigrationTarget</c>. The config in use carries a
        /// reboot delay of 11 seconds, which no default has, so the test sees which config was applied.
        /// </summary>
        private sealed class RunWithNamedAddress : IDisposable
        {
            private readonly BackendApiClient _client;

            public readonly HostRoutingHandler Handler = new HostRoutingHandler();
            public readonly BackendEndpointSelector Endpoints = new BackendEndpointSelector(Device, Legacy);
            public readonly AgentConfigResponse ConfigInUse = new AgentConfigResponse { ConfigVersion = 7, RebootDelaySeconds = 11 };
            public readonly AgentConfiguration AgentConfig = new AgentConfiguration
            {
                TenantId = "00000000-0000-0000-0000-000000000123",
                UseClientCertAuth = false,
            };
            public readonly AuthFailureTracker Tracker;
            public readonly BackendAuthBundle Auth;
            public readonly RuntimeConfigBundle Pending;

            public RunWithNamedAddress(AgentLogger logger)
            {
                Endpoints.SettleOnPreferred();
                _client = new BackendApiClient(
                    new HttpClient(Handler),
                    Endpoints,
                    manufacturer: "Contoso",
                    model: "TestBox",
                    serialNumber: "SN123",
                    useBootstrapTokenAuth: false,
                    bootstrapToken: null,
                    agentVersion: "2.0.0",
                    logger: logger);
                Tracker = new AuthFailureTracker(maxFailures: 5, timeoutMinutes: 0, SystemClock.Instance, logger);
                Auth = new BackendAuthBundle(
                    _client,
                    networkMetrics: null,
                    hasClientCertificate: false,
                    manufacturer: "Contoso",
                    model: "TestBox",
                    serialNumber: "SN123",
                    distressReporter: null,
                    emergencyReporter: null,
                    authFailureTracker: Tracker,
                    serverCertificates: null,
                    proxyObserver: null,
                    endpoints: Endpoints);
                Pending = new RuntimeConfigBundle(
                    new InMemoryConfigService(_client, AgentConfig.TenantId, logger),
                    ConfigInUse,
                    mergeResult: null,
                    pendingMigrationTarget: Legacy);
            }

            public void Dispose() => _client.Dispose();
        }

        [Fact]
        public void ResolveAtMigrationTarget_moves_the_run_and_applies_the_config_of_the_named_address()
        {
            using var tmp = new TempDirectory();
            var logger = NewLogger(tmp.Path);
            using var run = new RunWithNamedAddress(logger);
            run.Handler.At(Legacy, FromBackend(HttpStatusCode.OK, "{\"ConfigVersion\":9,\"RebootDelaySeconds\":42}"));

            var bundle = AgentRuntimeConfig.ResolveAtMigrationTarget(
                run.AgentConfig, run.Auth, run.Pending, "2.0.0", consoleMode: false, logger: logger);

            Assert.Equal(Legacy, run.Endpoints.Current);
            Assert.Equal(9, bundle.RemoteConfig.ConfigVersion);
            Assert.Equal(42, run.AgentConfig.RebootDelaySeconds);
            Assert.NotNull(bundle.MergeResult);
            Assert.Null(bundle.PendingMigrationTarget);
            Assert.Same(run.Pending.RemoteConfigService, bundle.RemoteConfigService);
            Assert.Empty(run.Handler.CallsTo(Device));
        }

        [Fact]
        public void ResolveAtMigrationTarget_keeps_the_run_and_applies_the_config_in_use_when_the_named_address_rejects_the_device()
        {
            using var tmp = new TempDirectory();
            var logger = NewLogger(tmp.Path);
            using var run = new RunWithNamedAddress(logger);
            run.Handler.At(Legacy, FromBackend(HttpStatusCode.Forbidden, "{\"success\":false}"));

            var bundle = AgentRuntimeConfig.ResolveAtMigrationTarget(
                run.AgentConfig, run.Auth, run.Pending, "2.0.0", consoleMode: false, logger: logger);

            Assert.Equal(Device, run.Endpoints.Current);
            Assert.Same(run.ConfigInUse, bundle.RemoteConfig);
            Assert.Equal(11, run.AgentConfig.RebootDelaySeconds);
            Assert.NotNull(bundle.MergeResult);
            Assert.Null(bundle.PendingMigrationTarget);
            Assert.Equal(0, run.Tracker.ConsecutiveFailures);
            Assert.Single(run.Handler.Calls);   // the named address, asked once
        }
    }
}
