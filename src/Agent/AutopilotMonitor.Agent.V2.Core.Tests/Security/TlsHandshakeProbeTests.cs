using System;
using System.Security.Authentication;
using System.Text;
using System.Threading.Tasks;
using AutopilotMonitor.Agent.V2.Core.Security;
using AutopilotMonitor.Agent.V2.Core.Tests.Harness;
using AutopilotMonitor.Agent.V2.Core.Tests.Transport;
using AutopilotMonitor.Agent.V2.Core.Transport;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Security
{
    /// <summary>
    /// The TLS probe's request and the reading of its answer: only an echo of the probe's own
    /// correlation id counts as the backend, the platform's "Client Certificate Required" page says
    /// the certificate did not arrive, and a device value can never split the request.
    /// </summary>
    public sealed class TlsHandshakeProbeTests
    {
        private const string SentId = "0123456789abcdef0123456789abcdef";

        private static TlsProbeTarget Target(string serial = "SN-1", string? baseUrl = "https://api.example.test") => new TlsProbeTarget
        {
            BaseUrl = baseUrl,
            TenantId = "00000000-0000-0000-0000-000000000001",
            Manufacturer = "Contoso",
            Model = "Book 1",
            SerialNumber = serial,
            AgentVersion = "2.0.1500",
        };

        private static byte[] Raw(string statusLine, string headers, string body) =>
            Encoding.UTF8.GetBytes(statusLine + "\r\n" + headers + "\r\n" + body);

        [Fact]
        public void Request_asks_for_the_agent_config_with_the_agent_headers()
        {
            var request = TlsHandshakeProbe.BuildRequest(Target(), "api.example.test", SentId);

            Assert.StartsWith(
                "GET /api/agent/config?tenantId=00000000-0000-0000-0000-000000000001 HTTP/1.1\r\nHost: api.example.test\r\n",
                request);
            Assert.Contains("\r\nX-Correlation-ID: " + SentId + "\r\n", request);
            Assert.Contains("\r\nX-Device-Manufacturer: Contoso\r\n", request);
            Assert.Contains("\r\nX-Device-Model: Book 1\r\n", request);
            Assert.Contains("\r\nX-Device-SerialNumber: SN-1\r\n", request);
            Assert.Contains("\r\nX-Agent-Version: 2.0.1500\r\n", request);
            Assert.EndsWith("\r\nConnection: close\r\n\r\n", request);
        }

        [Fact]
        public void Device_value_with_a_line_break_cannot_add_a_header()
        {
            var request = TlsHandshakeProbe.BuildRequest(Target("SN\r\nX-Injected: 1"), "api.example.test", SentId);

            Assert.DoesNotContain("\r\nX-Injected", request);
            Assert.Contains("\r\nX-Device-SerialNumber: SN??X-Injected: 1\r\n", request);
        }

        [Fact]
        public void Echoed_correlation_id_means_the_backend_answered()
        {
            var raw = Raw("HTTP/1.1 401 Unauthorized", "X-Correlation-ID: " + SentId + "\r\nContent-Type: application/json\r\n", "{}");

            Assert.Equal("b401", TlsHandshakeProbe.ClassifyAnswer(raw, SentId));
        }

        [Fact]
        public void Backend_success_is_read_as_backend()
        {
            var raw = Raw("HTTP/1.1 200 OK", "x-correlation-id: " + SentId + "\r\n", "{\"ok\":true}");

            Assert.Equal("b200", TlsHandshakeProbe.ClassifyAnswer(raw, SentId));
        }

        [Fact]
        public void Platform_certificate_required_page_means_the_certificate_did_not_arrive()
        {
            var raw = Raw("HTTP/1.1 403 Forbidden", "Content-Type: text/html\r\n", InterceptionFixtures.CertificateRequiredPage);

            Assert.Equal("cc403", TlsHandshakeProbe.ClassifyAnswer(raw, SentId));
        }

        [Fact]
        public void Certificate_required_page_with_an_echo_is_still_the_backend()
        {
            var raw = Raw("HTTP/1.1 403 Forbidden", "X-Correlation-ID: " + SentId + "\r\n", InterceptionFixtures.CertificateRequiredPage);

            Assert.Equal("b403", TlsHandshakeProbe.ClassifyAnswer(raw, SentId));
        }

        [Fact]
        public void Echo_of_another_id_is_someone_else()
        {
            var raw = Raw("HTTP/1.1 403 Forbidden", "X-Correlation-ID: ffffffffffffffffffffffffffffffff\r\n", "<html>Access denied</html>");

            Assert.Equal("x403", TlsHandshakeProbe.ClassifyAnswer(raw, SentId));
        }

        [Fact]
        public void Stopped_app_page_is_reported_as_stopped()
        {
            var raw = Raw("HTTP/1.1 403 Forbidden", "Content-Type: text/html\r\n", InterceptionFixtures.StoppedAppPage);

            Assert.Equal("st403", TlsHandshakeProbe.ClassifyAnswer(raw, SentId));
        }

        [Theory]
        [InlineData("")]
        [InlineData("garbage")]
        [InlineData("HTTP/1.1 abc\r\n\r\n")]
        public void No_parsable_answer_is_reported_as_no_response(string text)
        {
            Assert.Equal("io(noresponse)", TlsHandshakeProbe.ClassifyAnswer(Encoding.ASCII.GetBytes(text), SentId));
        }

        // ── issuer and host: facts for the reader of the report, whoever the issuer is ──

        [Theory]
        [InlineData("CN=Microsoft Azure RSA TLS Issuing CA 03, O=Microsoft Corporation, C=US", "Microsoft_Azure_RSA_TLS_Issuing_")]
        [InlineData("CN=Contoso Inspection CA (2026), O=Contoso Ltd", "Contoso_Inspection_CA__2026_")]
        public void Every_issuer_is_named_in_a_compact_token(string subject, string expected)
        {
            using var cert = ServerCertificateObserverTests.SelfSigned(subject);

            Assert.Equal(expected, TlsHandshakeProbe.IssuerName(cert));
        }

        [Fact]
        public void Without_a_server_certificate_there_is_no_issuer()
        {
            Assert.Null(TlsHandshakeProbe.IssuerName(null!));
        }

        [Fact]
        public void Long_issuer_is_capped()
        {
            using var cert = ServerCertificateObserverTests.SelfSigned("CN=" + new string('A', 80) + ", O=Fabrikam");

            Assert.Equal(new string('A', TlsHandshakeProbe.MaxIssuerLength), TlsHandshakeProbe.IssuerName(cert));
        }

        [Theory]
        [InlineData("agent.example-1.test", "agent.example-1.test")]
        [InlineData("Contoso Inspection CA (2026)", "Contoso_Inspection_CA__2026_")]
        [InlineData("a,b=c d", "a_b_c_d")]
        [InlineData("[::1]", "___1_")]
        public void A_name_never_breaks_the_token(string name, string expected)
        {
            Assert.Equal(expected, TlsHandshakeProbe.NameToken(name, 64));
        }

        [Fact]
        public void Long_host_is_capped()
        {
            Assert.Equal(
                ",h=" + new string('h', TlsHandshakeProbe.MaxHostLength),
                TlsHandshakeProbe.HostSuffix(new string('h', 80)));
        }

        [Theory]
        [InlineData("not a url")]
        [InlineData("")]
        [InlineData(null)]
        public void An_address_that_is_no_url_is_unreachable_and_names_no_host(string? baseUrl)
        {
            Assert.Equal("unreachable", TlsHandshakeProbe.Run(Target(baseUrl: baseUrl), null!, TimeSpan.FromSeconds(1)));
        }

        [Fact]
        public async Task A_rejected_server_certificate_is_reported_with_its_issuer_and_the_host()
        {
            using var server = new LoopbackTlsServer("CN=Example Inspection CA", namesItsAddress: true);

            var token = TlsHandshakeProbe.Run(Target(baseUrl: server.BaseUrl), null!, TimeSpan.FromSeconds(10));
            await server.EndedAsync();

            Assert.Equal("hs(srvcert),i=Example_Inspection_CA,h=127.0.0.1", token);
        }

        [Theory]
        [InlineData(SslProtocols.Tls12, "tls12")]
        [InlineData((SslProtocols)12288, "tls13")]
        [InlineData(SslProtocols.Tls11, "tls11")]
        [InlineData(SslProtocols.Tls, "tls10")]
        [InlineData(SslProtocols.None, "p0")]
        public void Protocol_token_names_the_negotiated_version(SslProtocols protocol, string expected)
        {
            Assert.Equal(expected, TlsHandshakeProbe.ProtocolToken(protocol));
        }
    }
}
