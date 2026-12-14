using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using AutopilotMonitor.Agent.V2.Core.Configuration;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Orchestration;
using AutopilotMonitor.Agent.V2.Core.Tests.Harness;
using AutopilotMonitor.Agent.V2.Core.Tests.Orchestration;
using AutopilotMonitor.Agent.V2.Core.Tests.Transport;
using AutopilotMonitor.Agent.V2.Core.Transport;
using AutopilotMonitor.Agent.V2.Runtime;
using AutopilotMonitor.DecisionCore.Engine;
using AutopilotMonitor.DecisionCore.Signals;
using AutopilotMonitor.Shared.Models;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Program
{
    /// <summary>
    /// <see cref="LifecycleEmitters.ReportEndpointFallback"/>: the <c>endpoint_fallback</c> event
    /// of a process that left its preferred backend address, whether the fallback is already
    /// recorded when the reporting starts or the run moves later. That it is reported once is
    /// the selector's promise (<see cref="BackendEndpointSelector.NotifyFallback"/>).
    /// And the address every start names in <c>agent_started</c>
    /// (<see cref="LifecycleEmitters.EmitAgentStarted"/>), fallback or not, next to the account
    /// and Windows session the process runs in.
    /// </summary>
    public sealed class LifecycleEmittersEndpointFallbackTests : IDisposable
    {
        private const string Device = "https://device.example";
        private const string Legacy = "https://legacy.example";
        private const string CertificatePage = "http 403 without the backend's echo, page \"Web App - Unavailable\"";

        private static readonly DateTime Start = new DateTime(2026, 12, 13, 5, 0, 0, DateTimeKind.Utc);

        private readonly TempDirectory _tmp = new TempDirectory();
        private readonly AgentLogger _logger;
        private readonly VirtualClock _clock = new VirtualClock(Start);
        private readonly FakeSignalIngressSink _sink = new FakeSignalIngressSink();
        private readonly InformationalEventPost _post;
        private readonly BackendEndpointSelector _endpoints;
        private readonly AgentConfiguration _agentConfig = new AgentConfiguration
        {
            SessionId = "S1",
            TenantId = "00000000-0000-0000-0000-000000000001",
        };

        public LifecycleEmittersEndpointFallbackTests()
        {
            _logger = new AgentLogger(Path.Combine(_tmp.Path, "logs"), AgentLogLevel.Info);
            _post = new InformationalEventPost(_sink, SystemClock.Instance, _logger);
            _endpoints = new BackendEndpointSelector(Device, Legacy, _clock);
        }

        public void Dispose() => _tmp.Dispose();

        private void StartReporting() =>
            LifecycleEmitters.ReportEndpointFallback(_post, _agentConfig, _endpoints, _logger);

        /// <summary>The one event that was emitted: its payload and its data.</summary>
        private (IReadOnlyDictionary<string, string> Payload, Dictionary<string, object> Data) SingleEvent()
        {
            var posted = Assert.Single(_sink.Posted);
            Assert.Equal(DecisionSignalKind.InformationalEvent, posted.Kind);
            var payload = posted.Payload!;
            Assert.Equal("endpoint_fallback", payload[SignalPayloadKeys.EventType]);
            Assert.Equal("Agent", payload[SignalPayloadKeys.Source]);
            Assert.Equal("true", payload[SignalPayloadKeys.ImmediateUpload]);
            return (payload, Assert.IsType<Dictionary<string, object>>(posted.TypedPayload));
        }

        // ------------------------------------------------------------ nothing to report

        [Fact]
        public void A_run_on_the_preferred_address_reports_nothing()
        {
            _endpoints.SettleOnPreferred();

            StartReporting();

            Assert.Empty(_sink.Posted);
        }

        // ------------------------------------------------------------ a fallback that is already recorded

        [Fact]
        public void A_fallback_at_start_is_reported_with_reason_time_and_both_addresses()
        {
            Assert.True(_endpoints.SettleOnFallback(EndpointFallbackReason.Dns, "No such host is known"));
            _clock.Advance(TimeSpan.FromSeconds(30));   // the registration lies between the fallback and the report

            StartReporting();

            var (payload, data) = SingleEvent();
            Assert.Equal("Warning", payload[SignalPayloadKeys.Severity]);
            Assert.Equal(
                "Backend address device.example could not be used at agent start (dns); this run reports to legacy.example.",
                payload[SignalPayloadKeys.Message]);
            Assert.Equal("dns", data["reason"]);
            Assert.Equal("startup", data["phase"]);
            Assert.Equal("device.example", data["preferredEndpoint"]);
            Assert.Equal("legacy.example", data["fallbackEndpoint"]);
            Assert.Equal("2026-12-13T05:00:00.0000000Z", data["switchedAtUtc"]);
            Assert.Equal("No such host is known", data["detail"]);
        }

        [Fact]
        public void A_fallback_without_a_detail_carries_none()
        {
            Assert.True(_endpoints.SettleOnFallback(EndpointFallbackReason.Timeout, null));

            StartReporting();

            var (_, data) = SingleEvent();
            Assert.Equal("timeout", data["reason"]);
            Assert.False(data.ContainsKey("detail"));
            // No certificate was seen at the preferred address: no issuer either.
            Assert.False(data.ContainsKey("serverCertIssuer"));
        }

        [Fact]
        public void A_fallback_names_the_issuer_the_preferred_address_presented()
        {
            var observer = new ServerCertificateObserver();
            using (var certificate = ServerCertificateObserverTests.SelfSigned("CN=Example Inspection CA"))
                observer.Validate("device.example", certificate, null, SslPolicyErrors.RemoteCertificateChainErrors);
            var endpoints = new BackendEndpointSelector(Device, Legacy, _clock, observer);
            Assert.True(endpoints.SettleOnFallback(EndpointFallbackReason.ServerCertificate, "TLS trust failure"));

            LifecycleEmitters.ReportEndpointFallback(_post, _agentConfig, endpoints, _logger);

            var (_, data) = SingleEvent();
            Assert.Equal("device.example", data["preferredEndpoint"]);
            Assert.Equal("CN=Example Inspection CA", data["serverCertIssuer"]);
        }

        [Fact]
        public void A_start_without_any_answer_is_information_and_blames_no_address()
        {
            _endpoints.RememberFailedStartRound("timeout", "dns");
            Assert.True(_endpoints.SettleUnreachable());

            StartReporting();

            var (payload, data) = SingleEvent();
            Assert.Equal("Info", payload[SignalPayloadKeys.Severity]);
            Assert.Equal(
                "No backend address answered at agent start; this run reports to legacy.example.",
                payload[SignalPayloadKeys.Message]);
            Assert.Equal("unreachable", data["reason"]);
            Assert.Equal("startup", data["phase"]);
            Assert.Equal("preferred: timeout; fallback: dns", data["detail"]);
        }

        [Fact]
        public void A_move_before_the_reporting_started_is_reported_with_its_own_time()
        {
            // The registration itself moved the run: no listener existed yet.
            _endpoints.SettleOnPreferred();
            Assert.True(_endpoints.SwitchToFallbackMidRun(EndpointFallbackReason.Connect, "connection refused"));
            _clock.Advance(TimeSpan.FromSeconds(5));

            StartReporting();

            var (payload, data) = SingleEvent();
            Assert.Equal("Warning", payload[SignalPayloadKeys.Severity]);
            Assert.Equal("connect", data["reason"]);
            Assert.Equal("mid_run", data["phase"]);
            Assert.Equal("2026-12-13T05:00:00.0000000Z", data["switchedAtUtc"]);
        }

        // ------------------------------------------------------------ a move while the agent runs

        [Fact]
        public void A_move_while_the_agent_runs_is_reported_when_it_happens()
        {
            _endpoints.SettleOnPreferred();
            StartReporting();
            Assert.Empty(_sink.Posted);

            _clock.Advance(TimeSpan.FromMinutes(12));
            Assert.True(_endpoints.SwitchToFallbackMidRun(EndpointFallbackReason.ClientCertificateNotReceived, CertificatePage));

            var (payload, data) = SingleEvent();
            Assert.Equal("Warning", payload[SignalPayloadKeys.Severity]);
            Assert.Equal(
                "Backend address device.example stopped answering (client_certificate_not_received); " +
                "the rest of this run reports to legacy.example.",
                payload[SignalPayloadKeys.Message]);
            Assert.Equal("client_certificate_not_received", data["reason"]);
            Assert.Equal("mid_run", data["phase"]);
            Assert.Equal("2026-12-13T05:12:00.0000000Z", data["switchedAtUtc"]);
            Assert.Equal(CertificatePage, data["detail"]);
        }

        // ------------------------------------------------------------ the address in the start event

        private Dictionary<string, object> StartEventData(BackendEndpointSelector? endpoints)
        {
            LifecycleEmitters.EmitAgentStarted(
                _post, _agentConfig, previousExit: null, "2.0.1", remoteConfigService: null, _logger, endpoints: endpoints);

            var posted = Assert.Single(_sink.Posted);
            Assert.Equal("agent_started", posted.Payload![SignalPayloadKeys.EventType]);
            return Assert.IsType<Dictionary<string, object>>(posted.TypedPayload);
        }

        [Fact]
        public void The_start_event_names_the_preferred_address_of_a_run_that_stays_there()
        {
            _endpoints.SettleOnPreferred();

            Assert.Equal("device.example", StartEventData(_endpoints)["backendEndpoint"]);
        }

        [Fact]
        public void The_start_event_names_the_fallback_address_after_a_fallback_at_start()
        {
            Assert.True(_endpoints.SettleOnFallback(EndpointFallbackReason.Dns, null));

            Assert.Equal("legacy.example", StartEventData(_endpoints)["backendEndpoint"]);
        }

        [Fact]
        public void The_start_event_names_the_address_the_config_named()
        {
            _endpoints.UseTarget("https://moved.example/");

            Assert.Equal("moved.example", StartEventData(_endpoints)["backendEndpoint"]);
        }

        [Fact]
        public void An_address_that_does_not_parse_costs_the_key_and_not_the_start_event()
        {
            var data = StartEventData(new BackendEndpointSelector("not an address"));

            Assert.False(data.ContainsKey("backendEndpoint"));
        }

        [Fact]
        public void A_start_event_without_a_selector_carries_no_address()
        {
            Assert.False(StartEventData(null).ContainsKey("backendEndpoint"));
        }

        // ------------------------------------------------------------ the account and session in the start event

        [Fact]
        public void The_start_event_names_the_account_and_the_windows_session_of_the_process()
        {
            var data = StartEventData(null);

            bool isSystem;
            using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
                isSystem = identity.IsSystem;
            int sessionId;
            using (var self = System.Diagnostics.Process.GetCurrentProcess())
                sessionId = self.SessionId;

            Assert.Equal(isSystem, Assert.IsType<bool>(data["runsAsSystem"]));
            Assert.Equal(sessionId, Assert.IsType<int>(data["windowsSessionId"]));
        }

        // ------------------------------------------------------------ a report that cannot be posted

        [Fact]
        public void A_report_that_cannot_be_posted_is_logged_and_breaks_neither_the_start_nor_the_move()
        {
            _sink.ThrowOnPost = new InvalidOperationException("ingress closed");

            // At start: the caller is the start of the agent.
            Assert.True(_endpoints.SettleOnFallback(EndpointFallbackReason.Dns, null));
            StartReporting();

            // While running: the caller is the call that moved the run.
            var running = new BackendEndpointSelector(Device, Legacy, _clock);
            running.SettleOnPreferred();
            LifecycleEmitters.ReportEndpointFallback(_post, _agentConfig, running, _logger);
            Assert.True(running.SwitchToFallbackMidRun(EndpointFallbackReason.Connect, null));

            Assert.Empty(_sink.Posted);
            var log = _tmp.ReadLogs();
            Assert.Equal(2, CountOf(log, "[WARN] endpoint_fallback emission failed: ingress closed"));
        }

        private static int CountOf(string text, string part)
        {
            var count = 0;
            for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal))
                count++;
            return count;
        }
    }
}
