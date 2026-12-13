using AutopilotMonitor.Shared;

namespace AutopilotMonitor.Agent.V2.Core.Configuration
{
    /// <summary>
    /// The backend addresses of a run: the one to use and the one to fall back to. Every mode of
    /// the agent takes them from here, so they cannot drift apart.
    /// </summary>
    public sealed class BackendAddresses
    {
        private BackendAddresses(string baseUrl, string fallbackBaseUrl)
        {
            BaseUrl = baseUrl;
            FallbackBaseUrl = fallbackBaseUrl;
        }

        public string BaseUrl { get; }

        /// <summary>Null when the run has a single address.</summary>
        public string FallbackBaseUrl { get; }

        /// <param name="overrideUrl">
        /// An address given on the command line; null when there is none. The run then uses
        /// exactly that address.
        /// </param>
        /// <param name="useBootstrapTokenAuth">The device proves itself with a bootstrap token.</param>
        public static BackendAddresses Resolve(string overrideUrl, bool useBootstrapTokenAuth)
        {
            if (overrideUrl != null)
                return new BackendAddresses(overrideUrl, null);

            // A bootstrap token never goes to the device address: that address takes requests
            // with a client certificate only, and a token there would be a second key to it.
            if (useBootstrapTokenAuth)
                return new BackendAddresses(Constants.ApiBaseUrl, null);

            return new BackendAddresses(Constants.DeviceApiBaseUrl, Constants.ApiBaseUrl);
        }
    }
}
