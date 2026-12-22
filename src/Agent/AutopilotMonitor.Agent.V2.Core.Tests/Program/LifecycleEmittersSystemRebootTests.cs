using System;
using System.Collections.Generic;
using System.IO;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Runtime;
using AutopilotMonitor.Agent.V2.Core.Tests.Harness;
using AutopilotMonitor.Agent.V2.Core.Tests.Orchestration;
using AutopilotMonitor.Agent.V2.Runtime;
using AutopilotMonitor.DecisionCore.Signals;
using V2 = AutopilotMonitor.Agent.V2;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Program
{
    public sealed class LifecycleEmittersSystemRebootTests
    {
        [Fact]
        public void Signal_carries_the_restart_initiator_and_its_reason_code()
        {
            var payload = PostAndReadPayload(new RestartInitiator("MoUsoCoreWorker.exe", "0x80020010"));

            Assert.Equal("reboot_kill", payload["previousExitType"]);
            Assert.Equal("MoUsoCoreWorker.exe", payload["restartInitiator"]);
            Assert.Equal("0x80020010", payload["restartReasonCode"]);
        }

        [Fact]
        public void Signal_without_a_logged_initiator_says_so_and_has_no_reason_code()
        {
            var payload = PostAndReadPayload(new RestartInitiator("none"));

            Assert.Equal("none", payload["restartInitiator"]);
            Assert.False(payload.ContainsKey("restartReasonCode"));
        }

        private static IReadOnlyDictionary<string, string> PostAndReadPayload(RestartInitiator initiator)
        {
            using var tmp = new TempDirectory();
            var logger = new AgentLogger(Path.Combine(tmp.Path, "logs"), AgentLogLevel.Info);
            var sink = new FakeSignalIngressSink();

            LifecycleEmitters.PostSystemRebootObserved(
                sink,
                new V2.Program.PreviousExitSummary
                {
                    ExitType = "reboot_kill",
                    LastBootUtc = new DateTime(2026, 5, 1, 14, 0, 0, DateTimeKind.Utc),
                    RestartInitiator = initiator,
                },
                logger);

            var posted = Assert.Single(sink.Posted);
            Assert.Equal(DecisionSignalKind.SystemRebootObserved, posted.Kind);
            return posted.Payload!;
        }
    }
}
