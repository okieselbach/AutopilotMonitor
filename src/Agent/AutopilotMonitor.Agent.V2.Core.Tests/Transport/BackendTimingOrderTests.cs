#nullable enable
using System;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Transport;
using AutopilotMonitor.Shared.Security;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Transport
{
    /// <summary>
    /// The waits around a config fetch are nested. The backend may spend its whole device-check
    /// budget before it answers, the agent's probe of an address waits for that answer, and the
    /// client's own timeout bounds the probe. A probe limit below the budget turns a slow
    /// device check into an address that does not answer, and the run falls back for nothing.
    /// </summary>
    public sealed class BackendTimingOrderTests
    {
        [Fact]
        public void The_probe_of_an_address_outlasts_the_device_check_budget_of_the_backend()
        {
            var budget = TimeSpan.FromSeconds(DeviceValidationTiming.ChainBudgetSeconds);

            Assert.True(
                BackendApiClient.DefaultEndpointProbeTimeout > budget,
                $"The probe limit ({BackendApiClient.DefaultEndpointProbeTimeout.TotalSeconds:0} s) has to be longer than " +
                $"the backend's device-check budget ({budget.TotalSeconds:0} s).");
        }

        [Fact]
        public void The_probe_of_an_address_ends_before_the_timeout_of_the_client()
        {
            var probeEnd = BackendApiClient.DefaultEndpointProbeTimeout + BackendApiClient.DefaultEndpointProbeAbortGrace;

            Assert.True(
                probeEnd < BackendApiClient.RequestTimeout,
                $"The probe limit with its abort grace ({probeEnd.TotalSeconds:0} s) has to end before the client's " +
                $"timeout ({BackendApiClient.RequestTimeout.TotalSeconds:0} s), or the client ends the call first.");
        }

        [Fact]
        public void The_wait_for_the_first_config_covers_both_addresses()
        {
            Assert.True(
                BackendApiClient.LongestFirstConfigFetch >= BackendApiClient.DefaultEndpointProbeTimeout + BackendApiClient.RequestTimeout,
                "A caller that bounds its wait for the first config has to leave room for the probe of the " +
                "preferred address and one call at the fallback address.");
        }
    }
}
