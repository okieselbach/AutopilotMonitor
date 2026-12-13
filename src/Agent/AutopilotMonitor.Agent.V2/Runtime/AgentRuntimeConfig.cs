using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using AutopilotMonitor.Agent.V2.Core.Configuration;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Runtime;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Transport;
using AutopilotMonitor.Agent.V2.Core.Security;
using AutopilotMonitor.Agent.V2.Core.Transport;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Agent.V2.Runtime
{
    /// <summary>
    /// Phase 4 of <see cref="Program"/>'s <c>RunAgent</c>: fetch the tenant's
    /// <see cref="AgentConfigResponse"/>, merge it into the runtime
    /// <see cref="AgentConfiguration"/> via <see cref="RemoteConfigMerger"/>, refresh tracker
    /// ceilings + log level, propagate the backend-expected SHA, run the post-config binary-
    /// integrity check, and best-effort delete the persisted bootstrap-config (H-2 mitigation
    /// once the MDM cert proves it can authenticate).
    /// <para>
    /// No early-exit paths — Phase 4 always returns a populated bundle. Failures inside the
    /// integrity check or bootstrap-config-cleanup are surfaced as fire-and-forget distress
    /// reports / log entries; the agent must keep starting on a stale config rather than
    /// abort, matching V1 behaviour.
    /// </para>
    /// </summary>
    internal static class AgentRuntimeConfig
    {
        /// <summary>
        /// Ends the choice between two addresses after the first config fetch. With two addresses
        /// the fetch chose one; when neither answered in any round the run stays with the fallback
        /// address, because every later call needs one address and that is the one every earlier
        /// agent used.
        /// </summary>
        internal static void SettleBackendAddress(BackendEndpointSelector endpoints, AgentLogger logger)
        {
            if (endpoints.SettleUnreachable())
            {
                logger.Warning(
                    $"No backend address answered at start ({endpoints.Fallback?.Detail ?? "no detail"}). " +
                    $"Staying with {endpoints.Current} for this run.");
            }
            else
            {
                logger.Info($"Backend address for this run: {endpoints.Current}");
            }
        }

        public static RuntimeConfigBundle Resolve(
            AgentConfiguration agentConfig,
            BackendAuthBundle auth,
            string agentVersion,
            bool consoleMode,
            AgentLogger logger)
        {
            if (agentConfig == null) throw new ArgumentNullException(nameof(agentConfig));
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (logger == null) throw new ArgumentNullException(nameof(logger));

            var remoteConfigService = new RemoteConfigService(
                auth.BackendApiClient, agentConfig.TenantId, logger,
                auth.EmergencyReporter, auth.AuthFailureTracker);
            // retryOnTransientErrors:true is essential for the initial fetch — a Function App
            // cold-start (typically 30-60 s after a deploy) will time out a single-shot call and
            // silently strand the agent on built-in defaults for the entire session. Auth
            // failures still bail immediately (they won't change with a retry).
            var remoteConfig = remoteConfigService
                .FetchConfigAsync(retryOnTransientErrors: true)
                .GetAwaiter().GetResult();

            SettleBackendAddress(auth.Endpoints, logger);

            // Endpoint migration (config-channel re-home): detected BEFORE merge / binary-
            // integrity / bootstrap-cleanup, so none of those side effects run against the config
            // of a backend the run then leaves — a backend that hands its devices on may
            // advertise stale agent hashes, and a spurious IntegrityCheckFailed + force-update
            // against them would be actively harmful. RunAgent checks the kill signal on this
            // config and then calls ResolveAtMigrationTarget.
            var migrationTarget = EndpointMigration.ResolveTarget(
                remoteConfig, remoteConfigService.LastFetchOutcome, auth.Endpoints.Current, logger);
            if (migrationTarget != null)
            {
                return new RuntimeConfigBundle(
                    remoteConfigService, remoteConfig, mergeResult: null,
                    pendingMigrationTarget: migrationTarget);
            }

            var configMergeResult = ApplyFetchedConfig(agentConfig, remoteConfig, auth, agentVersion, consoleMode, logger);

            return new RuntimeConfigBundle(remoteConfigService, remoteConfig, configMergeResult, pendingMigrationTarget: null);
        }

        /// <summary>
        /// Second half of <see cref="Resolve"/> when the config named another backend address
        /// (<see cref="RuntimeConfigBundle.PendingMigrationTarget"/>). That address is tried
        /// once. The run moves only when the backend answers there with a config, and then that
        /// config is the one applied; a run that stays applies the config it already has. Single
        /// hop: a target named by the config of the new address is not followed.
        /// </summary>
        public static RuntimeConfigBundle ResolveAtMigrationTarget(
            AgentConfiguration agentConfig,
            BackendAuthBundle auth,
            RuntimeConfigBundle pending,
            string agentVersion,
            bool consoleMode,
            AgentLogger logger)
        {
            var service = pending.RemoteConfigService;
            var config = service.TryMoveToAsync(pending.PendingMigrationTarget).GetAwaiter().GetResult()
                         ?? pending.RemoteConfig;

            var mergeResult = ApplyFetchedConfig(agentConfig, config, auth, agentVersion, consoleMode, logger);
            return new RuntimeConfigBundle(service, config, mergeResult);
        }

        /// <summary>
        /// Phase 6.5 — config self-heal. When the Phase 4 fetch ran before the network link was
        /// up (agent relaunched at boot, Wi-Fi still associating — kiosk-tenant audit 2026-08-24:
        /// ~50% of sessions ran on ConfigVersion=0 exactly this way), a successful session
        /// registration has just proven the backend reachable. Retry the fetch once and apply
        /// the live tenant config instead of stranding the whole session on cache/defaults.
        /// <para>
        /// Deliberately NOT re-run here: the kill-signal check (post-registration kills arrive
        /// via the telemetry-channel control signals on every upload response) and endpoint
        /// migration (registration already succeeded against the current base URL; a migration
        /// signal is honoured at the next agent start). Never throws — recovery is strictly
        /// best-effort on top of an already-degraded-but-working fallback.
        /// </para>
        /// </summary>
        public static void TryRecoverAfterRegistration(
            AgentConfiguration agentConfig,
            BackendAuthBundle auth,
            RuntimeConfigBundle bundle,
            string agentVersion,
            bool consoleMode,
            AgentLogger logger)
        {
            try
            {
                var service = bundle?.RemoteConfigService;
                if (service == null) return;

                var recovered = service.TryRecoverConfigAsync().GetAwaiter().GetResult();
                if (recovered == null) return;

                var mergeResult = ApplyFetchedConfig(agentConfig, recovered, auth, agentVersion, consoleMode, logger);
                bundle.ApplyRecovered(recovered, mergeResult);
            }
            catch (Exception ex)
            {
                logger.Warning($"Post-registration config recovery failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Applies a live-fetched config to the runtime: merge, tracker ceilings, log level,
        /// integrity SHA + check, bootstrap-config cleanup. Shared by the Phase 4 startup path,
        /// the post-registration recovery path and the live <c>rotate_config</c> ServerAction
        /// (<see cref="ServerControlPlane.BuildDispatcher"/>) so all three apply identical semantics.
        /// </summary>
        internal static RemoteConfigMergeResult ApplyFetchedConfig(
            AgentConfiguration agentConfig,
            AgentConfigResponse remoteConfig,
            BackendAuthBundle auth,
            string agentVersion,
            bool consoleMode,
            AgentLogger logger)
        {
            // Project remote tenant-controlled knobs onto the runtime AgentConfiguration so that
            // downstream consumers (CleanupService, SummaryDialogLauncher, StartupEnvironmentProbes,
            // DiagnosticsPackageService, EnrollmentTerminationHandler, the logger, the watchdog)
            // actually respect the tenant admin settings. V1 parity — remote wins
            // unconditionally for every knob that has a 1:1 mapping. CLI flags seed the initial
            // AgentConfiguration in BuildAgentConfiguration and then yield to tenant policy.
            var configMergeResult = RemoteConfigMerger.Merge(agentConfig, remoteConfig, logger);

            // Refresh tracker ceilings with the tenant-specific values we just merged in.
            auth.AuthFailureTracker.UpdateLimits(agentConfig.MaxAuthFailures, agentConfig.AuthFailureTimeoutMinutes);

            logger.SetLogLevel(agentConfig.LogLevel);

            // Propagate the backend-expected SHA so the runtime hash-mismatch trigger has the
            // up-to-date integrity hash. Also refresh AllowAgentDowngrade.
            if (!string.IsNullOrEmpty(remoteConfig.LatestAgentSha256))
                SelfUpdater.BackendExpectedSha256 = remoteConfig.LatestAgentSha256;

            VerifyBinaryIntegrity(remoteConfig, auth.EmergencyReporter, agentVersion, consoleMode, logger);

            TryCleanupBootstrapConfig(agentConfig, agentVersion, logger);

            return configMergeResult;
        }

        /// <summary>
        /// Post-config binary-integrity check: verify the running EXE's SHA-256 against the
        /// value advertised by the backend. V1 parity — on mismatch we (a) emit an
        /// IntegrityCheckFailed emergency report and (b) fire the runtime self-update trigger
        /// so the agent auto-heals (SelfUpdater.CheckAndApplyUpdateAsync force-update path).
        /// The trigger is single-shot per process (Interlocked guard inside the verifier).
        /// </summary>
        private static void VerifyBinaryIntegrity(
            AgentConfigResponse remoteConfig,
            EmergencyReporter emergencyReporter,
            string agentVersion,
            bool consoleMode,
            AgentLogger logger)
        {
            var agentDirForTrigger = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? string.Empty;
            Func<string, bool, Task> runtimeSelfUpdateTrigger = (zipHash, downgrade) =>
            {
                if (!string.IsNullOrEmpty(zipHash))
                    SelfUpdater.BackendExpectedSha256 = zipHash;

                return SelfUpdater.CheckAndApplyUpdateAsync(
                    currentVersion: agentVersion,
                    agentDir: agentDirForTrigger,
                    consoleMode: consoleMode,
                    forceUpdate: true,
                    triggerReason: "runtime_hash_mismatch",
                    downloadTimeoutMsOverride: 60000,
                    allowDowngrade: downgrade);
            };

            var integrityResult = BinaryIntegrityVerifier.Check(
                expectedSha256: remoteConfig.LatestAgentExeSha256,
                logger: logger,
                runtimeSelfUpdateTrigger: runtimeSelfUpdateTrigger,
                zipHash: remoteConfig.LatestAgentSha256,
                allowDowngrade: remoteConfig.AllowAgentDowngrade);
            if (integrityResult.IsMismatch)
            {
                _ = emergencyReporter.TrySendAsync(
                    AgentErrorType.IntegrityCheckFailed,
                    $"Running exe SHA-256 differs from backend-advertised hash. actual={integrityResult.ActualSha256}, expected={integrityResult.ExpectedSha256}");
            }
        }

        /// <summary>
        /// H-2 mitigation: delete the persisted bootstrap-config.json once the MDM cert
        /// proves it can authenticate. Non-blocking — any failure leaves the file for retry.
        /// </summary>
        private static void TryCleanupBootstrapConfig(
            AgentConfiguration agentConfig,
            string agentVersion,
            AgentLogger logger)
        {
            try
            {
                BootstrapConfigCleanup
                    .TryDeleteIfCertReadyAsync(agentConfig, logger, agentVersion)
                    .GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                logger.Debug($"BootstrapConfigCleanup outer exception: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Phase 4 outcome — the live <see cref="RemoteConfigService"/> (used later by the
    /// <c>rotate_config</c> ServerAction callback), the fetched <see cref="AgentConfigResponse"/>
    /// and the <see cref="RemoteConfigMergeResult"/> diff snapshot (used by the
    /// <c>EmitUnrestrictedModeAuditIfChanged</c> lifecycle hook).
    /// <para>
    /// When <see cref="PendingMigrationTarget"/> is non-null the bundle is a partial result:
    /// the fetch found a live endpoint-migration signal and Resolve returned before merge /
    /// integrity / bootstrap-cleanup (<see cref="MergeResult"/> is null). RunAgent must
    /// pass it to <see cref="AgentRuntimeConfig.ResolveAtMigrationTarget"/>.
    /// </para>
    /// </summary>
    internal sealed class RuntimeConfigBundle
    {
        public RemoteConfigService RemoteConfigService { get; }
        public AgentConfigResponse RemoteConfig { get; private set; }
        public RemoteConfigMergeResult MergeResult { get; private set; }
        public string PendingMigrationTarget { get; }

        /// <summary>
        /// Swaps in the config recovered by <see cref="AgentRuntimeConfig.TryRecoverAfterRegistration"/>
        /// so Phase 7+8 (orchestrator, collectors, gather rules, IME patterns, the
        /// unrestricted-mode audit) run on the live tenant config instead of the fallback.
        /// </summary>
        public void ApplyRecovered(AgentConfigResponse recoveredConfig, RemoteConfigMergeResult mergeResult)
        {
            RemoteConfig = recoveredConfig;
            MergeResult = mergeResult;
        }

        public RuntimeConfigBundle(
            RemoteConfigService remoteConfigService,
            AgentConfigResponse remoteConfig,
            RemoteConfigMergeResult mergeResult,
            string pendingMigrationTarget = null)
        {
            RemoteConfigService = remoteConfigService;
            RemoteConfig = remoteConfig;
            MergeResult = mergeResult;
            PendingMigrationTarget = pendingMigrationTarget;
        }
    }
}
