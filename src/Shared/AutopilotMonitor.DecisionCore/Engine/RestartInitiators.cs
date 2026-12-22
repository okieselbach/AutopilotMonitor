namespace AutopilotMonitor.DecisionCore.Engine
{
    /// <summary>
    /// The values of <see cref="SignalPayloadKeys.RestartInitiator"/> that are not a process name.
    /// </summary>
    public static class RestartInitiators
    {
        /// <summary>
        /// Windows logged no initiator between the last two boots — a finding (power loss, crash),
        /// unlike <see cref="Unknown"/>.
        /// </summary>
        public const string NoneLogged = "none";

        /// <summary>The System log could not answer; nothing is known about the restart.</summary>
        public const string Unknown = "unknown";

        internal static string Describe(string initiator)
        {
            switch (initiator)
            {
                case NoneLogged: return "Device restarted, no initiator logged";
                case Unknown: return "Device restarted, initiator unknown";
                default: return $"Device restarted, initiated by {initiator}";
            }
        }
    }
}
