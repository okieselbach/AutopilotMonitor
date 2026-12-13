using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using AutopilotMonitor.Functions.Functions.Ingest;
using AutopilotMonitor.Functions.Functions.Sessions;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services
{
    /// <summary>
    /// Keeps the endpoint rows of a tenant (<see cref="TenantDeviceEndpointItem"/>): which backend
    /// address its devices use, and when a device last arrived at one because its preferred address
    /// did not work. Two sources feed a row: every session registration, and the
    /// <c>endpoint_fallback</c> event of an upload. The event is needed because a run that moves
    /// while it runs registers nothing afterwards, and the registration that itself moves a run names
    /// no reason. Nothing in here reaches the caller: a failure is logged, and the returned task
    /// never faults.
    /// </summary>
    public sealed class TenantDeviceEndpointRecorder
    {
        internal const int MaxAgentVersionLength = 32;
        internal const int MaxHostNameLength = 253;

        private static readonly Regex HostNamePattern = new Regex(@"^[a-z0-9]([a-z0-9.-]*[a-z0-9])?\z", RegexOptions.Compiled);

        private readonly IMetricsRepository _metricsRepo;
        private readonly ILogger<TenantDeviceEndpointRecorder> _logger;

        public TenantDeviceEndpointRecorder(IMetricsRepository metricsRepo, ILogger<TenantDeviceEndpointRecorder> logger)
        {
            _metricsRepo = metricsRepo;
            _logger = logger;
        }

        /// <summary>A session registration arrived at <paramref name="host"/>.</summary>
        /// <param name="fallbackReason">The reason of the registration, already reduced to a reason word or null.</param>
        public Task RecordRegistrationAsync(string tenantId, string? host, string? agentVersion, string? fallbackReason)
            => GuardedAsync(tenantId, host, () => WriteAsync(tenantId, host, agentVersion, FindingAbout(fallbackReason)));

        /// <summary>
        /// A telemetry upload arrived at <paramref name="host"/>. Nothing is written unless it carries an
        /// <c>endpoint_fallback</c> event with a finding about this address.
        /// </summary>
        public Task RecordUploadAsync(string tenantId, string? host, string? agentVersion, IReadOnlyList<EnrollmentEvent> events)
            => GuardedAsync(tenantId, host, () =>
            {
                var finding = FallbackReasonOf(events, host);
                return finding == null ? Task.CompletedTask : WriteAsync(tenantId, host, agentVersion, finding);
            });

        private async Task GuardedAsync(string tenantId, string? host, Func<Task> write)
        {
            try
            {
                await write().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Endpoint row of tenant {TenantId} for {Host} was not written", tenantId, host);
            }
        }

        private Task WriteAsync(string tenantId, string? host, string? agentVersion, string? finding)
        {
            // The host is the name the platform routed the request by. It becomes part of the row
            // key, so only a value shaped like a host name gets a row.
            if (!IsHostName(host))
                return Task.CompletedTask;

            var version = ReportDistressFunction.Sanitize(agentVersion, MaxAgentVersionLength);
            return _metricsRepo.RecordTenantDeviceEndpointAsync(
                tenantId, host, DateTime.UtcNow, string.IsNullOrEmpty(version) ? null : version, finding);
        }

        internal static bool IsHostName([NotNullWhen(true)] string? host)
            => !string.IsNullOrEmpty(host) && host.Length <= MaxHostNameLength && HostNamePattern.IsMatch(host);

        /// <summary>
        /// The reason when it says something about the preferred address, otherwise null. A run in which
        /// no address answered at start stays with the fallback address as every earlier agent did; it
        /// is no finding about the network between the device and the preferred address.
        /// </summary>
        internal static string? FindingAbout(string? fallbackReason)
            => string.IsNullOrEmpty(fallbackReason) || fallbackReason == EndpointFallbackReason.Unreachable ? null : fallbackReason;

        /// <summary>
        /// The finding of the last <c>endpoint_fallback</c> event of an upload that names
        /// <paramref name="host"/> as the address the device moved to. An event can wait in the spool
        /// and travel with a later run over another address; it then says nothing about that address.
        /// The address named by the device only confirms the host the server saw, it is never stored.
        /// </summary>
        internal static string? FallbackReasonOf(IReadOnlyList<EnrollmentEvent> events, string? host)
        {
            string? reason = null;
            foreach (var evt in events)
            {
                if (evt.EventType != Constants.EventTypes.EndpointFallback || evt.Data == null)
                    continue;
                if (!evt.Data.TryGetValue(Constants.EndpointFallbackDataKeys.FallbackEndpoint, out var movedTo)
                    || !string.Equals(movedTo?.ToString(), host, StringComparison.OrdinalIgnoreCase))
                    continue;

                evt.Data.TryGetValue(Constants.EndpointFallbackDataKeys.Reason, out var sent);
                var finding = FindingAbout(ReportDistressFunction.SanitizeToken(
                    sent?.ToString(), RegisterSessionFunction.MaxEndpointFallbackReasonLength, RegisterSessionFunction.EndpointFallbackReasonPattern));
                if (finding != null)
                    reason = finding;
            }
            return reason;
        }
    }
}
