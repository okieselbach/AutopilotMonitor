namespace AutopilotMonitor.Agent.V2.Core.Monitoring.Transport
{
    /// <summary>What one config fetch said about the way a client authenticates.</summary>
    public enum AuthenticationProbeOutcome
    {
        /// <summary>The backend sent the config.</summary>
        Accepted = 0,

        /// <summary>The backend refused the client (401, 403). Its verdict is the same at every address.</summary>
        Refused = 1,

        /// <summary>The backend asked the client to come back later (429, 503): no verdict for now.</summary>
        Busy = 2,

        /// <summary>
        /// Nothing that answers the question: no answer of the backend at this address, or an
        /// error of the backend that nothing explains. Another address may answer.
        /// </summary>
        NoAnswer = 3,
    }

    /// <summary>Result of <see cref="BackendApiClient.ProbeAuthenticationAsync"/>.</summary>
    public sealed class AuthenticationProbe
    {
        internal static readonly AuthenticationProbe Accepted =
            new AuthenticationProbe(AuthenticationProbeOutcome.Accepted, null);

        private AuthenticationProbe(AuthenticationProbeOutcome outcome, string detail)
        {
            Outcome = outcome;
            Detail = detail;
        }

        public AuthenticationProbeOutcome Outcome { get; }

        /// <summary>What the call hit, in one line; null when accepted.</summary>
        public string Detail { get; }

        internal static AuthenticationProbe Refused(string detail) =>
            new AuthenticationProbe(AuthenticationProbeOutcome.Refused, detail);

        internal static AuthenticationProbe Busy(string detail) =>
            new AuthenticationProbe(AuthenticationProbeOutcome.Busy, detail);

        internal static AuthenticationProbe NoAnswer(string detail) =>
            new AuthenticationProbe(AuthenticationProbeOutcome.NoAnswer, detail);
    }
}
