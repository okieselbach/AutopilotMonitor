using AutopilotMonitor.Shared;

namespace AutopilotMonitor.Agent.V2.Core.Configuration
{
    /// <summary>
    /// The backend addresses of a run: the one to use, the one to fall back to, and the one for
    /// reports without a client certificate. Every mode of the agent takes them from here, so
    /// they cannot drift apart.
    /// </summary>
    public sealed class BackendAddresses
    {
        private BackendAddresses(string baseUrl, string fallbackBaseUrl, string distressBaseUrl)
        {
            BaseUrl = baseUrl;
            FallbackBaseUrl = fallbackBaseUrl;
            DistressBaseUrl = distressBaseUrl;
        }

        public string BaseUrl { get; }

        /// <summary>Null when the run has a single address.</summary>
        public string FallbackBaseUrl { get; }

        /// <summary>
        /// Where a report without a client certificate is tried first; the run's own address that
        /// takes such a request comes second. Null when the run uses exactly the address it was
        /// given.
        /// </summary>
        public string DistressBaseUrl { get; }

        /// <param name="overrideUrl">
        /// An address given on the command line; null when there is none. The run then uses
        /// exactly that address.
        /// </param>
        /// <param name="useBootstrapTokenAuth">The device proves itself with a bootstrap token.</param>
        public static BackendAddresses Resolve(string overrideUrl, bool useBootstrapTokenAuth)
        {
            if (overrideUrl != null)
                return new BackendAddresses(overrideUrl, null, null);

            // A bootstrap token never goes to the device address: that address takes requests
            // with a client certificate only, and a token there would be a second key to it.
            if (useBootstrapTokenAuth)
                return new BackendAddresses(Constants.PortalApiBaseUrl, Constants.ApiBaseUrl, Constants.PortalApiBaseUrl);

            return new BackendAddresses(Constants.DeviceApiBaseUrl, Constants.ApiBaseUrl, Constants.PortalApiBaseUrl);
        }
    }
}
