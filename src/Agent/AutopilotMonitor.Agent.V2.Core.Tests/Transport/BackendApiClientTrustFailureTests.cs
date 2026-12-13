#nullable enable
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Transport;
using AutopilotMonitor.Agent.V2.Core.Tests.Harness;
using AutopilotMonitor.Agent.V2.Core.Transport;
using AutopilotMonitor.Shared.Models;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Transport
{
    /// <summary>
    /// A send that fails because the device rejects the server certificate must say who issued that
    /// certificate. Until this was built the log, the final registration line and the failed-run
    /// record carried only "An error occurred while sending the request", and TLS inspection with an
    /// untrusted CA could not be told from any other network failure.
    /// </summary>
    public sealed class BackendApiClientTrustFailureTests
    {
        private const string Host = "backend.example";

        private static BackendApiClient BuildClient(
            HttpMessageHandler handler, ServerCertificateObserver? serverCertificates, AgentLogger? logger = null, string baseUrl = "https://backend.example") =>
            new BackendApiClient(
                new HttpClient(handler),
                baseUrl: baseUrl,
                manufacturer: "Contoso",
                model: "TestBox",
                serialNumber: "SN123",
                useBootstrapTokenAuth: false,
                bootstrapToken: null,
                agentVersion: "2.0.0",
                logger: logger,
                serverCertificates: serverCertificates);

        private static ServerCertificateObserver ObserverThatRejected(X509Certificate2 certificate, string host = Host)
        {
            var observer = new ServerCertificateObserver();
            observer.Validate(host, certificate, null, SslPolicyErrors.RemoteCertificateChainErrors);
            return observer;
        }

        [Fact]
        public async Task A_rejected_certificate_on_registration_is_thrown_with_its_issuer()
        {
            using var certificate = ServerCertificateObserverTests.SelfSigned("CN=Example Inspection CA");
            var failure = InterceptionFixtures.TrustFailure();
            using var client = BuildClient(new RecordingHttpMessageHandler().QueueThrow(failure), ObserverThatRejected(certificate));

            var ex = await Assert.ThrowsAsync<BackendServerCertificateException>(
                () => client.RegisterSessionAsync(new SessionRegistration()));

            Assert.Same(failure, ex.InnerException);
            Assert.Equal(certificate.Issuer, ex.Rejection.Issuer);
            Assert.StartsWith(
                "TLS trust failure: backend.example presented a server certificate issued by \"CN=Example Inspection CA\" (RemoteCertificateChainErrors). ",
                ex.Message);
            // Still the transport failure it wraps: whatever walks the chain finds the status.
            Assert.True(TransportErrorCodes.HasWebStatus(ex, WebExceptionStatus.TrustFailure));
        }

        [Fact]
        public async Task A_rejected_certificate_on_the_config_fetch_is_thrown_with_its_issuer()
        {
            using var certificate = ServerCertificateObserverTests.SelfSigned("CN=Example Inspection CA");
            using var client = BuildClient(
                new RecordingHttpMessageHandler().QueueThrow(InterceptionFixtures.TrustFailure()), ObserverThatRejected(certificate));

            var ex = await Assert.ThrowsAsync<BackendServerCertificateException>(() => client.GetAgentConfigAsync("tenant-1"));

            Assert.Contains("issued by \"CN=Example Inspection CA\"", ex.Message);
        }

        [Fact]
        public async Task A_trust_failure_without_a_seen_certificate_stays_as_it_was()
        {
            var failure = InterceptionFixtures.TrustFailure();
            using var client = BuildClient(new RecordingHttpMessageHandler().QueueThrow(failure), new ServerCertificateObserver());

            var thrown = await Assert.ThrowsAsync<HttpRequestException>(
                () => client.RegisterSessionAsync(new SessionRegistration()));

            Assert.Same(failure, thrown);
        }

        [Fact]
        public async Task A_certificate_rejected_at_another_address_does_not_explain_the_failure()
        {
            using var certificate = ServerCertificateObserverTests.SelfSigned("CN=Example Inspection CA");
            var failure = InterceptionFixtures.TrustFailure();
            using var client = BuildClient(
                new RecordingHttpMessageHandler().QueueThrow(failure), ObserverThatRejected(certificate, "device.example"));

            var thrown = await Assert.ThrowsAsync<HttpRequestException>(
                () => client.RegisterSessionAsync(new SessionRegistration()));

            Assert.Same(failure, thrown);
        }

        [Fact]
        public async Task The_rejection_is_looked_up_under_the_host_the_call_was_made_for()
        {
            using var certificate = ServerCertificateObserverTests.SelfSigned("CN=Example Inspection CA");
            var handler = new HostRoutingHandler();
            handler.At(
                "https://backend.example",
                HostAnswers.RedirectedTo("https://elsewhere.example/blocked", HostAnswers.Fails(InterceptionFixtures.TrustFailure())));
            using var client = BuildClient(handler, ObserverThatRejected(certificate));

            var ex = await Assert.ThrowsAsync<BackendServerCertificateException>(() => client.GetAgentConfigAsync("tenant-1"));

            Assert.StartsWith("TLS trust failure: backend.example presented a server certificate issued by", ex.Message);
        }

        [Fact]
        public async Task Without_an_observer_the_failure_stays_as_it_was()
        {
            var failure = InterceptionFixtures.TrustFailure();
            using var client = BuildClient(new RecordingHttpMessageHandler().QueueThrow(failure), serverCertificates: null);

            var thrown = await Assert.ThrowsAsync<HttpRequestException>(
                () => client.RegisterSessionAsync(new SessionRegistration()));

            Assert.Same(failure, thrown);
        }

        [Fact]
        public async Task An_earlier_rejection_does_not_explain_a_failure_of_another_kind()
        {
            using var certificate = ServerCertificateObserverTests.SelfSigned("CN=Example Inspection CA");
            var failure = InterceptionFixtures.NameResolutionFailure();
            using var client = BuildClient(new RecordingHttpMessageHandler().QueueThrow(failure), ObserverThatRejected(certificate));

            var thrown = await Assert.ThrowsAsync<HttpRequestException>(
                () => client.RegisterSessionAsync(new SessionRegistration()));

            Assert.Same(failure, thrown);
        }

        [Fact]
        public async Task The_logged_exception_chain_closes_with_the_finding()
        {
            using var tmp = new TempDirectory();
            using var certificate = ServerCertificateObserverTests.SelfSigned("CN=Example Inspection CA");
            using var client = BuildClient(
                new RecordingHttpMessageHandler().QueueThrow(InterceptionFixtures.TrustFailure()),
                ObserverThatRejected(certificate),
                new AgentLogger(tmp.Path, AgentLogLevel.Info));

            await Assert.ThrowsAsync<BackendServerCertificateException>(
                () => client.RegisterSessionAsync(new SessionRegistration()));

            var log = File.ReadAllText(Path.Combine(tmp.Path, "agent.log"));
            Assert.Contains("[ERROR] PostAsync POST https://backend.example/api/agent/register-session", log);
            Assert.Contains("WebException.Status = TrustFailure", log);
            Assert.Contains("  => TLS trust failure: backend.example presented a server certificate issued by \"CN=Example Inspection CA\"", log);
        }

        [Fact]
        public async Task Another_failure_is_logged_without_a_finding()
        {
            using var tmp = new TempDirectory();
            using var client = BuildClient(
                new RecordingHttpMessageHandler().QueueThrow(InterceptionFixtures.NameResolutionFailure()),
                new ServerCertificateObserver(),
                new AgentLogger(tmp.Path, AgentLogLevel.Info));

            await Assert.ThrowsAsync<HttpRequestException>(() => client.RegisterSessionAsync(new SessionRegistration()));

            var log = File.ReadAllText(Path.Combine(tmp.Path, "agent.log"));
            Assert.Contains("WebException.Status = NameResolutionFailure", log);
            Assert.DoesNotContain("TLS trust failure", log);
        }

        // ── against a real handshake ──
        //
        // A loopback TLS server presents a certificate Windows does not trust. Only a real
        // handshake proves what the framework hands the validation callback (the request with its
        // host, the chain status) and that the rejection surfaces as TrustFailure.

        /// <summary>One config fetch from <paramref name="server"/>: the failure, what the observer kept, and the agent log.</summary>
        private static async Task<(Exception? Failure, ServerCertificateObserver Observer, string Log)> FetchConfigFromAsync(LoopbackTlsServer server)
        {
            using var tmp = new TempDirectory();
            var observer = new ServerCertificateObserver();
            var handler = new HttpClientHandler { UseProxy = false };
            observer.Attach(handler);
            using var client = BuildClient(handler, observer, new AgentLogger(tmp.Path, AgentLogLevel.Info), baseUrl: server.BaseUrl);

            var failure = await Record.ExceptionAsync(() => client.GetAgentConfigAsync("tenant-1"));
            await server.EndedAsync();

            return (failure, observer, File.ReadAllText(Path.Combine(tmp.Path, "agent.log")));
        }

        [Fact]
        public async Task A_real_handshake_with_an_untrusted_issuer_names_host_and_issuer()
        {
            using var server = new LoopbackTlsServer("CN=Example Inspection CA", namesItsAddress: true);

            var (failure, observer, log) = await FetchConfigFromAsync(server);

            var ex = Assert.IsType<BackendServerCertificateException>(failure);
            Assert.True(TransportErrorCodes.HasWebStatus(ex, WebExceptionStatus.TrustFailure));
            Assert.Equal(server.Certificate.Issuer, ex.Rejection.Issuer);
            Assert.Equal(SslPolicyErrors.RemoteCertificateChainErrors, ex.Rejection.PolicyErrors);
            Assert.True(ex.Rejection.ChainStatus.HasFlag(X509ChainStatusFlags.UntrustedRoot));
            // The framework hands the callback the request, so the certificate is kept under its host.
            Assert.Equal(server.Certificate.Issuer, observer.IssuerFor(LoopbackTlsServer.Host));
            Assert.StartsWith(
                "TLS trust failure: 127.0.0.1 presented a server certificate issued by \"CN=Example Inspection CA\" (RemoteCertificateChainErrors; ",
                ex.Message);
            Assert.Contains("UntrustedRoot", ex.Message);
            Assert.EndsWith(
                "exclude 127.0.0.1 from TLS inspection; otherwise check the device clock and its root certificates.",
                ex.Message);
            Assert.Contains("  => TLS trust failure: 127.0.0.1 presented a server certificate issued by", log);
        }

        [Fact]
        public async Task A_real_handshake_with_a_certificate_for_another_name_points_at_the_route()
        {
            using var server = new LoopbackTlsServer("CN=Example Inspection CA", namesItsAddress: false);

            var (failure, _, _) = await FetchConfigFromAsync(server);

            var ex = Assert.IsType<BackendServerCertificateException>(failure);
            Assert.True(ex.Rejection.PolicyErrors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch));
            Assert.EndsWith(
                "The certificate does not name this host: DNS or the network path leads somewhere else.",
                ex.Message);
        }
    }
}
