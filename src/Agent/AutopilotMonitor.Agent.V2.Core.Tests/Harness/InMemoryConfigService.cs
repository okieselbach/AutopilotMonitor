#nullable enable
using System;
using System.Threading.Tasks;
using AutopilotMonitor.Agent.V2.Core.Configuration;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Transport;
using AutopilotMonitor.Agent.V2.Core.Security;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Harness
{
    /// <summary>The real fetch through the client, without the waits and the cache file of a device.</summary>
    internal sealed class InMemoryConfigService : RemoteConfigService
    {
        public InMemoryConfigService(
            BackendApiClient client,
            string tenantId,
            AgentLogger logger,
            EmergencyReporter? emergencyReporter = null,
            AuthFailureTracker? tracker = null)
            : base(client, tenantId, logger, emergencyReporter, tracker)
        {
        }

        /// <summary>What the service cached last; null before the first config.</summary>
        public AgentConfigResponse? Cached { get; private set; }

        protected override Task DelayBetweenAttemptsAsync(TimeSpan delay) => Task.CompletedTask;
        protected override Task WaitForNetworkLinkAsync() => Task.CompletedTask;
        protected override void CacheConfig(AgentConfigResponse config) { Cached = config; }
        protected override AgentConfigResponse LoadCachedConfig() => Cached!;
    }
}
