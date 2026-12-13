#nullable enable
using System;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Agent.V2.Core.Logging;

namespace AutopilotMonitor.Agent.V2.Core.Security
{
    /// <summary>
    /// Runs beside a process that authenticates with a bootstrap token. Waits for the MDM
    /// certificate and asks the backend whether it accepts the device with it. On a yes the
    /// token comes off the disk and the agent restarts: the new process starts in certificate
    /// mode and takes the session over. A process never changes the way it authenticates.
    /// </summary>
    public sealed class CertificateHandoffWatcher
    {
        /// <summary>The reason on the <c>agent_shutting_down</c> event of the restart.</summary>
        public const string RestartReason = "certificate_handoff_restart";

        /// <summary>How long the watcher waits before it asks a backend again that gave no verdict.</summary>
        internal static readonly TimeSpan RetryPause = TimeSpan.FromSeconds(60);

        private readonly Func<CancellationToken, Task<X509Certificate2?>> _waitForCertificate;
        private readonly Func<X509Certificate2, Task<CertificateHandoffVerdict>> _askBackend;
        private readonly Func<bool> _removeToken;
        private readonly Action _restart;
        private readonly AgentLogger? _logger;
        private readonly Func<TimeSpan, CancellationToken, Task> _pause;

        /// <param name="waitForCertificate">
        /// Completes with the MDM certificate, or with null when the run ended first.
        /// </param>
        /// <param name="removeToken">Takes the token off the disk; false when it is still there.</param>
        /// <param name="restart">
        /// Restarts the agent. Called only after <paramref name="removeToken"/> reported the token
        /// gone: the new process then holds no token and never gets here, so a restart cannot
        /// repeat.
        /// </param>
        /// <param name="pause">Test seam for the wait between two questions.</param>
        public CertificateHandoffWatcher(
            Func<CancellationToken, Task<X509Certificate2?>> waitForCertificate,
            Func<X509Certificate2, Task<CertificateHandoffVerdict>> askBackend,
            Func<bool> removeToken,
            Action restart,
            AgentLogger? logger,
            Func<TimeSpan, CancellationToken, Task>? pause = null)
        {
            _waitForCertificate = waitForCertificate ?? throw new ArgumentNullException(nameof(waitForCertificate));
            _askBackend = askBackend ?? throw new ArgumentNullException(nameof(askBackend));
            _removeToken = removeToken ?? throw new ArgumentNullException(nameof(removeToken));
            _restart = restart ?? throw new ArgumentNullException(nameof(restart));
            _logger = logger;
            _pause = pause ?? Task.Delay;
        }

        /// <summary>Runs until the handoff is decided or the run ends. Never throws.</summary>
        /// <param name="askedAtStart">
        /// The start of this process asked the backend already and got no verdict: the first
        /// question here waits <see cref="RetryPause"/>.
        /// </param>
        /// <param name="runEnded">Signalled when the run ends; the watcher then changes nothing any more.</param>
        public async Task RunAsync(bool askedAtStart, CancellationToken runEnded)
        {
            try
            {
                var certificate = await _waitForCertificate(runEnded).ConfigureAwait(false);
                if (certificate == null) return;

                if (askedAtStart)
                    await _pause(RetryPause, runEnded).ConfigureAwait(false);

                while (!runEnded.IsCancellationRequested)
                {
                    var verdict = await _askBackend(certificate).ConfigureAwait(false);
                    if (runEnded.IsCancellationRequested) return;

                    if (verdict == CertificateHandoffVerdict.Refused)
                    {
                        _logger?.Info("Certificate handoff: this run keeps the bootstrap token.");
                        return;
                    }

                    if (verdict == CertificateHandoffVerdict.Accepted)
                    {
                        if (!_removeToken())
                        {
                            _logger?.Warning(
                                "Certificate handoff: the bootstrap token is still on the disk. This run keeps it; the next start asks again.");
                            return;
                        }

                        _logger?.Info("Certificate handoff: bootstrap token removed. Restarting the agent to go on with the certificate.");
                        _restart();
                        return;
                    }

                    await _pause(RetryPause, runEnded).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // The run ended while the watcher waited.
            }
            catch (Exception ex)
            {
                _logger?.Warning(
                    $"Certificate handoff: stopped ({ex.GetType().Name}: {ex.Message}). This run goes on with the bootstrap token.");
            }
        }
    }
}
