namespace AutopilotMonitor.Shared.Security
{
    /// <summary>
    /// The time the backend may spend on the Graph-backed device check of one request, shared
    /// with the agent. The agent waits for the answer of that request, and the backend's
    /// "come back later" at the end of the budget is an answer that proves the address: every
    /// wait of the agent for such a request has to be longer than this budget, or a slow device
    /// check looks like an address that does not answer.
    /// </summary>
    public static class DeviceValidationTiming
    {
        /// <summary>Budget of the whole validator chain of one request, in seconds.</summary>
        public const int ChainBudgetSeconds = 20;
    }
}
