using System;
using System.Security.Cryptography.X509Certificates;
using AutopilotMonitor.Agent.V2.Core.Configuration;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Transport;
using AutopilotMonitor.Agent.V2.Core.Security;

namespace AutopilotMonitor.Agent.V2.Runtime
{
    /// <summary>
    /// The start of a process that holds a bootstrap token, between <see cref="AgentBootstrap"/>
    /// and the backend clients: decides whether this process authenticates with the token or
    /// with the MDM certificate. A process keeps that for its whole life.
    /// <list type="bullet">
    ///   <item>The certificate is there and the backend accepts the device with it: the token
    ///     comes off the disk and the process runs in certificate mode.</item>
    ///   <item>The certificate is there and the backend refuses the device: the process runs
    ///     with the token.</item>
    ///   <item>No certificate yet, or no verdict of the backend: the process runs with the token
    ///     and a <see cref="CertificateHandoffWatcher"/> asks again while it runs.</item>
    /// </list>
    /// </summary>
    internal static class BootstrapTokenStart
    {
        /// <summary>
        /// False: a process without the MDM certificate observes and sends with the token from
        /// its start. True: it waits for the certificate first, as <c>--await-enrollment</c>
        /// does, and observes nothing before.
        /// </summary>
        internal static readonly bool WaitsForCertificateBeforeObserving = false;

        public static BootstrapTokenStartResult Run(
            AgentConfiguration agentConfig,
            string[] args,
            string dataDirectory,
            string agentVersion,
            AgentLogger logger)
        {
            if (agentConfig == null) throw new ArgumentNullException(nameof(agentConfig));
            if (logger == null) throw new ArgumentNullException(nameof(logger));

            if (!agentConfig.UseBootstrapTokenAuth)
                return BootstrapTokenStartResult.WithoutWatcher;

            var apiUrlOverride = Program.GetApiUrlOverride(args);
            var certificateAddresses = BackendAddresses.Resolve(apiUrlOverride, useBootstrapTokenAuth: false);

            return Decide(
                agentConfig,
                apiUrlOverride,
                certificateAddresses,
                startedWithArguments: args != null && args.Length > 0,
                waitsForCertificateBeforeObserving: WaitsForCertificateBeforeObserving,
                findCertificate: () => CertificateHelper.FindMdmCertificate(logger: logger, logNotFound: false),
                waitForCertificate: () => EnrollmentAwaiter
                    .WaitForMdmCertificateAsync(
                        timeoutMinutes: agentConfig.AwaitEnrollmentTimeoutMinutes, logger: logger, logLabel: "Bootstrap token")
                    .GetAwaiter().GetResult(),
                askBackend: certificate => AskBackend(certificate, certificateAddresses, agentConfig.TenantId, agentVersion, logger),
                removeToken: () => Program.RemovePersistedBootstrapToken(dataDirectory, logger),
                logger: logger);
        }

        /// <param name="certificateAddresses">The addresses of a run in certificate mode.</param>
        /// <param name="startedWithArguments">
        /// The process got command-line arguments. The restart of a handoff starts the agent
        /// without any, so such a process gets no watcher.
        /// </param>
        internal static BootstrapTokenStartResult Decide(
            AgentConfiguration agentConfig,
            string apiUrlOverride,
            BackendAddresses certificateAddresses,
            bool startedWithArguments,
            bool waitsForCertificateBeforeObserving,
            Func<X509Certificate2> findCertificate,
            Func<X509Certificate2> waitForCertificate,
            Func<X509Certificate2, CertificateHandoffVerdict> askBackend,
            Func<bool> removeToken,
            AgentLogger logger)
        {
            var certificate = findCertificate();
            if (certificate == null && waitsForCertificateBeforeObserving)
            {
                logger.Info("Bootstrap token: no MDM certificate yet. Waiting for it before the session starts.");
                certificate = waitForCertificate();
                if (certificate == null)
                {
                    logger.Error("Bootstrap token: timed out waiting for the MDM certificate. Exiting.");
                    return BootstrapTokenStartResult.Exit(3);   // as --await-enrollment
                }
            }

            if (certificate == null)
            {
                logger.Info("Bootstrap token: no MDM certificate yet. This run authenticates with the token.");
                return WatchUnlessStartedWithArguments(askedAtStart: false, certificateAddresses, startedWithArguments, logger);
            }

            switch (askBackend(certificate))
            {
                case CertificateHandoffVerdict.Accepted:
                    if (!removeToken())
                        logger.Warning("Bootstrap token: the token is still on the disk. The next start takes it off.");
                    agentConfig.AuthenticateWith(bootstrapToken: null, apiUrlOverride: apiUrlOverride);
                    logger.Info("Bootstrap token: this run authenticates with the MDM certificate.");
                    return BootstrapTokenStartResult.WithoutWatcher;

                case CertificateHandoffVerdict.Refused:
                    logger.Info("Bootstrap token: this run authenticates with the token.");
                    return BootstrapTokenStartResult.WithoutWatcher;

                default:
                    logger.Info("Bootstrap token: this run authenticates with the token.");
                    return WatchUnlessStartedWithArguments(askedAtStart: true, certificateAddresses, startedWithArguments, logger);
            }
        }

        private static BootstrapTokenStartResult WatchUnlessStartedWithArguments(
            bool askedAtStart,
            BackendAddresses certificateAddresses,
            bool startedWithArguments,
            AgentLogger logger)
        {
            if (startedWithArguments)
            {
                logger.Info("Bootstrap token: this run was started with arguments and keeps the token until it ends.");
                return BootstrapTokenStartResult.WithoutWatcher;
            }

            return BootstrapTokenStartResult.WithWatcher(askedAtStart, certificateAddresses);
        }

        private static CertificateHandoffVerdict AskBackend(
            X509Certificate2 certificate,
            BackendAddresses certificateAddresses,
            string tenantId,
            string agentVersion,
            AgentLogger logger)
        {
            var hardware = HardwareInfo.GetHardwareInfo(logger);
            var probe = new CertificateHandoffProbe(
                clientCertificate => BackendClientFactory.BuildBackendApiHttpClient(new NetworkMetrics(), clientCertificate, agentVersion),
                certificateAddresses.BaseUrl,
                certificateAddresses.FallbackBaseUrl,
                tenantId,
                hardware.Manufacturer,
                hardware.Model,
                hardware.SerialNumber,
                agentVersion,
                logger);
            return probe.AskAsync(certificate).GetAwaiter().GetResult();
        }
    }

    /// <summary>What <see cref="BootstrapTokenStart"/> decided for this process.</summary>
    internal sealed class BootstrapTokenStartResult
    {
        /// <summary>The run goes on as its configuration says, and nothing asks the backend again.</summary>
        public static readonly BootstrapTokenStartResult WithoutWatcher =
            new BootstrapTokenStartResult(shouldExit: false, exitCode: 0, watchForCertificate: false, askedAtStart: false, certificateAddresses: null);

        private BootstrapTokenStartResult(
            bool shouldExit,
            int exitCode,
            bool watchForCertificate,
            bool askedAtStart,
            BackendAddresses certificateAddresses)
        {
            ShouldExit = shouldExit;
            ExitCode = exitCode;
            WatchForCertificate = watchForCertificate;
            AskedAtStart = askedAtStart;
            CertificateAddresses = certificateAddresses;
        }

        public bool ShouldExit { get; }
        public int ExitCode { get; }

        /// <summary>
        /// The run authenticates with the token, and a <see cref="CertificateHandoffWatcher"/>
        /// runs beside it.
        /// </summary>
        public bool WatchForCertificate { get; }

        /// <summary>The start asked the backend already and got no verdict.</summary>
        public bool AskedAtStart { get; }

        /// <summary>
        /// The addresses of a run in certificate mode, where the watcher asks. Null without a
        /// watcher.
        /// </summary>
        public BackendAddresses CertificateAddresses { get; }

        public static BootstrapTokenStartResult Exit(int code) =>
            new BootstrapTokenStartResult(shouldExit: true, exitCode: code, watchForCertificate: false, askedAtStart: false, certificateAddresses: null);

        public static BootstrapTokenStartResult WithWatcher(bool askedAtStart, BackendAddresses certificateAddresses) =>
            new BootstrapTokenStartResult(shouldExit: false, exitCode: 0, watchForCertificate: true, askedAtStart: askedAtStart, certificateAddresses: certificateAddresses);
    }
}
