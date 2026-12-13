using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using AutopilotMonitor.Agent.V2.Core.Configuration;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Transport;
using AutopilotMonitor.Agent.V2.Core.Tests.Harness;
using AutopilotMonitor.Agent.V2.Core.Tests.Orchestration;
using AutopilotMonitor.Agent.V2.Core.Tests.Transport;
using AutopilotMonitor.Agent.V2.Core.Transport;
using AutopilotMonitor.Agent.V2.Runtime;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Program
{
    /// <summary>
    /// Tests for <see cref="BackendClientFactory"/>: Phase 3 (auth-clients bundle) and
    /// Phase 5 (telemetry-clients result) extracts from <c>Program.RunAgent</c>.
    /// </summary>
    public sealed class BackendClientFactoryTests
    {
        private static AgentLogger NewLogger(string path)
            => new AgentLogger(Path.Combine(path, "logs"), AgentLogLevel.Info);

        private static AgentConfiguration MinimalBootstrapTokenConfig()
            => new AgentConfiguration
            {
                ApiBaseUrl = "https://example.invalid",
                TenantId = "00000000-0000-0000-0000-000000000123",
                SessionId = "11111111-1111-1111-1111-111111111111",
                BootstrapToken = "test-token",
                UseBootstrapTokenAuth = true,
                UseClientCertAuth = false,
                MaxAuthFailures = 3,
                AuthFailureTimeoutMinutes = 30,
            };

        // ============================================================ BuildAuthClients

        [Fact]
        public void BuildAuthClients_returns_bundle_with_all_clients_populated()
        {
            using var tmp = new TempDirectory();
            var logger = NewLogger(tmp.Path);
            var config = MinimalBootstrapTokenConfig();

            var bundle = BackendClientFactory.BuildAuthClients(config, agentVersion: "1.2.3.4", logger: logger);

            Assert.NotNull(bundle);
            Assert.NotNull(bundle.BackendApiClient);
            Assert.NotNull(bundle.NetworkMetrics);
            Assert.NotNull(bundle.DistressReporter);
            Assert.NotNull(bundle.EmergencyReporter);
            Assert.NotNull(bundle.AuthFailureTracker);
            // HardwareInfo.GetHardwareInfo always returns string fields (possibly empty on
            // non-WMI environments) — the bundle must surface whatever it produced.
            Assert.NotNull(bundle.Manufacturer);
            Assert.NotNull(bundle.Model);
            Assert.NotNull(bundle.SerialNumber);
        }

        [Fact]
        public void BuildAuthClients_does_not_attempt_cert_lookup_when_bootstrap_auth_used()
        {
            using var tmp = new TempDirectory();
            var logger = NewLogger(tmp.Path);
            var config = MinimalBootstrapTokenConfig();

            var bundle = BackendClientFactory.BuildAuthClients(config, agentVersion: "1.2.3.4", logger: logger);

            // With UseClientCertAuth=false, the factory skips the cert-store search entirely
            // → HasClientCertificate is false and no AuthCertificateMissing distress is
            // dispatched. Asserts the bundle is consistent with that path.
            Assert.False(bundle.HasClientCertificate);
        }

        [Fact]
        public void BuildAuthClients_carries_the_server_certificate_observer_for_both_stacks()
        {
            using var tmp = new TempDirectory();
            var bundle = BackendClientFactory.BuildAuthClients(MinimalBootstrapTokenConfig(), agentVersion: "1.2.3.4", logger: NewLogger(tmp.Path));

            Assert.NotNull(bundle.ServerCertificates);
        }

        [Fact]
        public void BuildAuthClients_with_two_addresses_leaves_the_choice_to_the_first_config_fetch()
        {
            using var tmp = new TempDirectory();
            var config = MinimalBootstrapTokenConfig();
            config.ApiBaseUrl = "https://device.invalid";
            config.ApiFallbackBaseUrl = "https://previous.invalid";

            var bundle = BackendClientFactory.BuildAuthClients(config, agentVersion: "1.2.3.4", logger: NewLogger(tmp.Path));

            Assert.True(bundle.Endpoints.AwaitsStartDecision);
            Assert.Equal("https://device.invalid", bundle.Endpoints.Current);
            Assert.Equal("https://previous.invalid", bundle.Endpoints.FallbackBaseUrl);
        }

        [Fact]
        public void BuildAuthClients_with_a_single_address_has_nothing_to_choose()
        {
            using var tmp = new TempDirectory();

            var bundle = BackendClientFactory.BuildAuthClients(MinimalBootstrapTokenConfig(), agentVersion: "1.2.3.4", logger: NewLogger(tmp.Path));

            Assert.False(bundle.Endpoints.AwaitsStartDecision);
            Assert.Equal("https://example.invalid", bundle.Endpoints.Current);
            Assert.Null(bundle.Endpoints.FallbackBaseUrl);
            Assert.Equal(new[] { "https://example.invalid/api/agent/distress" }, bundle.DistressReporter.DistressUrls);
        }

        [Fact]
        public void BuildAuthClients_with_two_addresses_sends_distress_reports_to_the_address_that_takes_them_without_a_certificate()
        {
            using var tmp = new TempDirectory();
            var config = MinimalBootstrapTokenConfig();
            config.ApiBaseUrl = "https://device.invalid";
            config.ApiFallbackBaseUrl = "https://previous.invalid";

            var bundle = BackendClientFactory.BuildAuthClients(config, agentVersion: "1.2.3.4", logger: NewLogger(tmp.Path));

            Assert.Equal(new[] { "https://previous.invalid/api/agent/distress" }, bundle.DistressReporter.DistressUrls);
        }

        [Theory]
        [InlineData(null, "https://example.invalid")]
        [InlineData("https://previous.invalid", "https://previous.invalid")]
        public void BuildAuthClients_tries_the_address_for_reports_before_the_address_of_the_run_that_takes_them(
            string? fallbackBaseUrl, string addressOfTheRun)
        {
            using var tmp = new TempDirectory();
            var config = MinimalBootstrapTokenConfig();
            config.ApiFallbackBaseUrl = fallbackBaseUrl;
            config.DistressBaseUrl = "https://reports.invalid";

            var bundle = BackendClientFactory.BuildAuthClients(config, agentVersion: "1.2.3.4", logger: NewLogger(tmp.Path));

            Assert.Equal(
                new[] { "https://reports.invalid/api/agent/distress", addressOfTheRun + "/api/agent/distress" },
                bundle.DistressReporter.DistressUrls);
        }

        [Fact]
        public void BuildAuthClients_warns_when_the_run_moves_to_the_fallback_address()
        {
            using var tmp = new TempDirectory();
            var config = MinimalBootstrapTokenConfig();
            config.ApiBaseUrl = "https://device.invalid";
            config.ApiFallbackBaseUrl = "https://previous.invalid";
            var bundle = BackendClientFactory.BuildAuthClients(config, agentVersion: "1.2.3.4", logger: NewLogger(tmp.Path));
            bundle.Endpoints.SettleOnPreferred();

            bundle.Endpoints.SwitchToFallbackMidRun("connect", "status=ConnectFailure");

            Assert.Contains(
                "[WARN] Backend address https://device.invalid stopped answering (connect: status=ConnectFailure). " +
                "Using https://previous.invalid for the rest of this run.",
                tmp.ReadLogs());
        }

        [Fact]
        public void BuildAuthClients_gives_the_address_choice_the_certificates_its_handlers_see()
        {
            using var tmp = new TempDirectory();
            using var certificate = ServerCertificateObserverTests.SelfSigned("CN=Example Inspection CA");
            var config = MinimalBootstrapTokenConfig();
            config.ApiBaseUrl = "https://device.invalid";
            config.ApiFallbackBaseUrl = "https://previous.invalid";
            var bundle = BackendClientFactory.BuildAuthClients(config, agentVersion: "1.2.3.4", logger: NewLogger(tmp.Path));
            bundle.ServerCertificates.Validate("device.invalid", certificate, null, SslPolicyErrors.None);
            bundle.Endpoints.SettleOnPreferred();

            bundle.Endpoints.SwitchToFallbackMidRun("client_certificate_not_received", "http 403");

            Assert.Equal(certificate.Issuer, bundle.Endpoints.Fallback!.ServerCertIssuer);
        }

        [Fact]
        public void BuildBackendApiHttpClient_installs_the_observing_callback_on_the_inner_handler()
        {
            var observer = new ServerCertificateObserver();
            using var cert = ServerCertificateObserverTests.SelfSigned("CN=Example Inspection CA");

            using var client = BackendClientFactory.BuildBackendApiHttpClient(new NetworkMetrics(), clientCertificate: null, agentVersion: "1.2.3.4", observer);
            var inner = InnerHandler(client);
            var callback = inner.ServerCertificateCustomValidationCallback;

            Assert.NotNull(callback);
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://backend.example/");
            Assert.False(callback!(request, cert, null!, SslPolicyErrors.RemoteCertificateNameMismatch));
            Assert.True(callback(request, cert, null!, SslPolicyErrors.None));
            Assert.Equal(cert.Issuer, observer.IssuerFor("backend.example"));
        }

        [Fact]
        public void BuildBackendApiHttpClient_without_observer_keeps_the_default_validation()
        {
            using var client = BackendClientFactory.BuildBackendApiHttpClient(new NetworkMetrics(), clientCertificate: null, agentVersion: "1.2.3.4");

            Assert.Null(InnerHandler(client).ServerCertificateCustomValidationCallback);
        }

        // Pipeline: NetworkMetricsRecordingHandler → HttpClientHandler.
        private static HttpClientHandler InnerHandler(HttpClient client) =>
            (HttpClientHandler)((DelegatingHandler)MtlsHttpClientFactoryTests.GetPipelineHead(client)).InnerHandler;

        // ======================================================= BuildTelemetryClients

        // The bundle of a token run: building one in certificate mode reads the certificate
        // store of the machine and sends a report when it finds none.
        private static BackendAuthBundle TokenRunBundle(AgentLogger logger) =>
            BackendClientFactory.BuildAuthClients(MinimalBootstrapTokenConfig(), agentVersion: "1.2.3.4", logger: logger);

        private static AgentConfiguration CertificateRunConfig()
        {
            var config = MinimalBootstrapTokenConfig();
            config.AuthenticateWith(bootstrapToken: null, apiUrlOverride: "https://example.invalid");
            return config;
        }

        [Fact]
        public void BuildTelemetryClients_of_a_token_run_needs_no_certificate_and_asks_no_store()
        {
            using var tmp = new TempDirectory();
            var logger = NewLogger(tmp.Path);
            using var certificate = ServerCertificateObserverTests.SelfSigned("CN=Example Device");
            var store = new MtlsHttpClientFactoryTests.FakeCertificateResolver(certificate);

            var result = BackendClientFactory.BuildTelemetryClients(
                MinimalBootstrapTokenConfig(), TokenRunBundle(logger), agentVersion: "1.2.3.4", logger: logger, certificateResolver: store);

            Assert.False(result.ShouldExit);
            using var client = result.MtlsHttpClient;
            Assert.NotNull(result.Uploader);
            Assert.Empty(InnerHandler(client).ClientCertificates);
            Assert.Equal(0, store.CallCount);
        }

        [Fact]
        public void BuildTelemetryClients_of_a_token_run_watches_the_server_certificates_like_the_api_client()
        {
            using var tmp = new TempDirectory();
            var logger = NewLogger(tmp.Path);
            var bundle = TokenRunBundle(logger);
            using var seen = ServerCertificateObserverTests.SelfSigned("CN=Example Inspection CA");

            var result = BackendClientFactory.BuildTelemetryClients(
                MinimalBootstrapTokenConfig(), bundle, agentVersion: "1.2.3.4", logger: logger);

            using var client = result.MtlsHttpClient;
            var callback = InnerHandler(client).ServerCertificateCustomValidationCallback;
            Assert.NotNull(callback);
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://backend.example/");
            Assert.True(callback!(request, seen, null!, SslPolicyErrors.None));
            Assert.Equal(seen.Issuer, bundle.ServerCertificates.IssuerFor("backend.example"));
        }

        [Fact]
        public void BuildTelemetryClients_of_a_certificate_run_without_a_certificate_exits_with_4()
        {
            using var tmp = new TempDirectory();
            var logger = NewLogger(tmp.Path);
            var store = new MtlsHttpClientFactoryTests.FakeCertificateResolver(null);

            var result = BackendClientFactory.BuildTelemetryClients(
                CertificateRunConfig(), TokenRunBundle(logger), agentVersion: "1.2.3.4", logger: logger, certificateResolver: store);

            Assert.True(result.ShouldExit);
            Assert.Equal(4, result.ExitCode);
            Assert.Equal(1, store.CallCount);
        }

        [Fact]
        public void BuildTelemetryClients_of_a_certificate_run_sends_with_the_certificate_of_the_store()
        {
            using var tmp = new TempDirectory();
            var logger = NewLogger(tmp.Path);
            using var certificate = ServerCertificateObserverTests.SelfSigned("CN=Example Device");
            var store = new MtlsHttpClientFactoryTests.FakeCertificateResolver(certificate);

            var result = BackendClientFactory.BuildTelemetryClients(
                CertificateRunConfig(), TokenRunBundle(logger), agentVersion: "1.2.3.4", logger: logger, certificateResolver: store);

            Assert.False(result.ShouldExit);
            using var client = result.MtlsHttpClient;
            Assert.NotNull(result.Uploader);
            var sent = Assert.Single(InnerHandler(client).ClientCertificates.Cast<X509Certificate>());
            Assert.Same(certificate, sent);
        }

        // =========================================================== TelemetryClientResult

        [Fact]
        public void TelemetryClientResult_Exit_carries_exit_code_and_no_clients()
        {
            var result = TelemetryClientResult.Exit(4);

            Assert.True(result.ShouldExit);
            Assert.Equal(4, result.ExitCode);
            Assert.Null(result.MtlsHttpClient);
            Assert.Null(result.Uploader);
        }

        [Fact]
        public void TelemetryClientResult_Continue_carries_clients_and_zero_exit_code()
        {
            using var tmp = new TempDirectory();
            using var fakeHttpClient = new System.Net.Http.HttpClient();

            // BackendTelemetryUploader is hard to construct purely (needs auth tracker etc.) —
            // pass null, the Continue() factory does not validate. The Result-type contract
            // is what we exercise here.
            var result = TelemetryClientResult.Continue(fakeHttpClient, uploader: null);

            Assert.False(result.ShouldExit);
            Assert.Equal(0, result.ExitCode);
            Assert.Same(fakeHttpClient, result.MtlsHttpClient);
            Assert.Null(result.Uploader);
        }
    }
}
