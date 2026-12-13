namespace AutopilotMonitor.Shared.Models
{
    /// <summary>
    /// Why an agent reports to its fallback address instead of the preferred one. The agent names
    /// the reason with the session registration and in the session event of the switch. Readers
    /// treat the value as open: a newer agent may send one that is not listed here.
    /// </summary>
    public static class EndpointFallbackReason
    {
        /// <summary>The host name of the preferred address did not resolve.</summary>
        public const string Dns = "dns";

        /// <summary>No connection: refused, reset or closed before an answer.</summary>
        public const string Connect = "connect";

        /// <summary>No answer within the time limit.</summary>
        public const string Timeout = "timeout";

        /// <summary>The TLS handshake failed, the signature with the device key included.</summary>
        public const string Tls = "tls";

        /// <summary>The device did not trust the server certificate it was shown.</summary>
        public const string ServerCertificate = "server_certificate";

        /// <summary>The platform answered that no client certificate arrived.</summary>
        public const string ClientCertificateNotReceived = "client_certificate_not_received";

        /// <summary>Something on the network path answered instead of the backend.</summary>
        public const string ForeignResponse = "foreign_response";

        /// <summary>The platform answered with the page of a stopped app.</summary>
        public const string EndpointStopped = "endpoint_stopped";

        /// <summary>The backend answered with an error that is neither a verdict on the device nor "busy".</summary>
        public const string ServerError = "server_error";

        /// <summary>
        /// Neither address answered at start. The agent stays with the fallback address for the
        /// run, as every earlier agent did; nothing is known about the preferred one.
        /// </summary>
        public const string Unreachable = "unreachable";
    }
}
