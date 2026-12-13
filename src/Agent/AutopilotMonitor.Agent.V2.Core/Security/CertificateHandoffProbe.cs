#nullable enable
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Transport;

namespace AutopilotMonitor.Agent.V2.Core.Security
{
    /// <summary>
    /// What the backend said about a device that offers its MDM certificate in place of its
    /// bootstrap token.
    /// </summary>
    public enum CertificateHandoffVerdict
    {
        /// <summary>The backend sent the config: the device can do without the token.</summary>
        Accepted = 0,

        /// <summary>The backend refused the device with its certificate: the token stays.</summary>
        Refused = 1,

        /// <summary>No word of the backend for now; a later question may bring one.</summary>
        NoVerdict = 2,
    }

    /// <summary>
    /// Asks the backend whether it accepts this device with its MDM certificate, before the
    /// device gives up its bootstrap token. The question is the config fetch of a start in
    /// certificate mode, at the addresses of that mode: what the backend accepts here it accepts
    /// from the start that follows.
    /// </summary>
    public sealed class CertificateHandoffProbe
    {
        private const string NoVerdictRepeatKey = "certificate-handoff-no-verdict";

        private readonly Func<X509Certificate2, HttpClient> _httpClientFactory;
        private readonly string _baseUrl;
        private readonly string? _fallbackBaseUrl;
        private readonly string _tenantId;
        private readonly string? _manufacturer;
        private readonly string? _model;
        private readonly string? _serialNumber;
        private readonly string? _agentVersion;
        private readonly AgentLogger? _logger;

        /// <param name="httpClientFactory">
        /// Builds the client of one question, with the certificate attached. The probe disposes it.
        /// </param>
        /// <param name="baseUrl">The address of a run in certificate mode.</param>
        /// <param name="fallbackBaseUrl">The address such a run falls back to; null when it has a single address.</param>
        public CertificateHandoffProbe(
            Func<X509Certificate2, HttpClient> httpClientFactory,
            string baseUrl,
            string? fallbackBaseUrl,
            string tenantId,
            string? manufacturer,
            string? model,
            string? serialNumber,
            string? agentVersion,
            AgentLogger? logger)
        {
            _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
            _baseUrl = baseUrl ?? throw new ArgumentNullException(nameof(baseUrl));
            _fallbackBaseUrl = fallbackBaseUrl;
            _tenantId = tenantId;
            _manufacturer = manufacturer;
            _model = model;
            _serialNumber = serialNumber;
            _agentVersion = agentVersion;
            _logger = logger;
        }

        /// <summary>Asks once: the device address first, then the fallback address. Never throws.</summary>
        public async Task<CertificateHandoffVerdict> AskAsync(X509Certificate2 certificate)
        {
            var findings = new List<string>();
            try
            {
                using (var client = new BackendApiClient(
                    _httpClientFactory(certificate),
                    _baseUrl,
                    _manufacturer,
                    _model,
                    _serialNumber,
                    useBootstrapTokenAuth: false,
                    bootstrapToken: null,
                    agentVersion: _agentVersion,
                    logger: _logger))
                {
                    foreach (var address in new[] { _baseUrl, _fallbackBaseUrl })
                    {
                        if (address == null) continue;

                        var probe = await client.ProbeAuthenticationAsync(_tenantId, address).ConfigureAwait(false);
                        switch (probe.Outcome)
                        {
                            case AuthenticationProbeOutcome.Accepted:
                                _logger?.Info($"Certificate handoff: the backend accepts this device's MDM certificate at {address}.");
                                return CertificateHandoffVerdict.Accepted;

                            case AuthenticationProbeOutcome.Refused:
                                _logger?.Info($"Certificate handoff: the backend refuses this device's MDM certificate at {address} ({probe.Detail}).");
                                return CertificateHandoffVerdict.Refused;

                            case AuthenticationProbeOutcome.Busy:
                                // The other address is the same backend and has no other answer.
                                findings.Add($"{address}: {probe.Detail}");
                                return NoVerdict(findings);

                            default:
                                findings.Add($"{address}: {probe.Detail}");
                                break;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                findings.Add($"{ex.GetType().Name}: {ex.Message}");
            }

            return NoVerdict(findings);
        }

        private CertificateHandoffVerdict NoVerdict(List<string> findings)
        {
            _logger?.Info(
                $"Certificate handoff: no verdict of the backend on this device's MDM certificate ({string.Join("; ", findings)}).",
                NoVerdictRepeatKey);
            return CertificateHandoffVerdict.NoVerdict;
        }
    }
}
