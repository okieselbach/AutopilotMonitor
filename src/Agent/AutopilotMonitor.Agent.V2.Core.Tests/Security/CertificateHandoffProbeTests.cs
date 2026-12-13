using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Security;
using AutopilotMonitor.Agent.V2.Core.Tests.Harness;
using AutopilotMonitor.Agent.V2.Core.Tests.Transport;
using Xunit;
using static AutopilotMonitor.Agent.V2.Core.Tests.Harness.HostAnswers;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Security
{
    /// <summary>
    /// <see cref="CertificateHandoffProbe"/>: one question at the addresses of a run in
    /// certificate mode, the device address first. A word of the backend ends the question
    /// where it was given; only an address that says nothing moves it to the next one.
    /// </summary>
    public sealed class CertificateHandoffProbeTests : IDisposable
    {
        private const string Device = "https://device.example";
        private const string Previous = "https://previous.example";
        private const string TenantId = "11111111-1111-1111-1111-111111111111";
        private const string ConfigJson = "{\"ConfigVersion\":7}";
        private const string Rejected = "{\"success\":false,\"message\":\"Device validation failed\"}";
        private const string ComeBackLater = "{\"success\":false}";

        private readonly TempDirectory _tmp = new TempDirectory();
        private readonly HostRoutingHandler _handler = new HostRoutingHandler();
        private readonly X509Certificate2 _certificate = ServerCertificateObserverTests.SelfSigned("CN=Example Device");
        private readonly List<X509Certificate2> _certificatesGiven = new List<X509Certificate2>();
        private readonly List<HttpRequestMessage> _requests = new List<HttpRequestMessage>();
        private readonly AgentLogger _logger;

        public CertificateHandoffProbeTests()
        {
            _logger = new AgentLogger(_tmp.Path, AgentLogLevel.Info);
        }

        public void Dispose()
        {
            _handler.Dispose();
            _certificate.Dispose();
            _tmp.Dispose();
        }

        private CertificateHandoffProbe Probe(string? fallbackBaseUrl = Previous) =>
            new CertificateHandoffProbe(
                certificate =>
                {
                    _certificatesGiven.Add(certificate);
                    return new HttpClient(_handler, disposeHandler: false);
                },
                Device,
                fallbackBaseUrl,
                TenantId,
                manufacturer: "Contoso",
                model: "TestBox",
                serialNumber: "SN123",
                agentVersion: "2.0.0",
                logger: _logger);

        private HostAnswer Recording(HostAnswer answer) =>
            (request, abort) =>
            {
                lock (_requests) _requests.Add(request);
                return answer(request, abort);
            };

        private static string? Header(HttpRequestMessage request, string name) =>
            request.Headers.TryGetValues(name, out var values) ? values.Single() : null;

        /// <summary>What an address gives that is no word of the backend.</summary>
        private static HostAnswer Silence(string kind)
        {
            switch (kind)
            {
                case "connection_refused": return Fails(InterceptionFixtures.ConnectionRefused());
                case "certificate_required": return NotFromBackend(HttpStatusCode.Forbidden, InterceptionFixtures.CertificateRequiredPage);
                case "refusal_without_echo": return NotFromBackend(HttpStatusCode.Forbidden, Rejected, "application/json");
                default: throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
            }
        }

        [Fact]
        public async Task A_config_at_the_device_address_is_a_yes()
        {
            _handler.At(Device, FromBackend(HttpStatusCode.OK, ConfigJson));
            _handler.At(Previous, FromBackend(HttpStatusCode.Forbidden, Rejected));   // not asked

            var verdict = await Probe().AskAsync(_certificate);

            Assert.Equal(CertificateHandoffVerdict.Accepted, verdict);
            Assert.Single(_handler.CallsTo(Device));
            Assert.Empty(_handler.CallsTo(Previous));
            Assert.Contains(
                "[INFO] Certificate handoff: the backend accepts this device's MDM certificate at https://device.example.",
                _tmp.ReadLogs());
        }

        [Fact]
        public async Task The_question_is_asked_with_the_certificate_and_without_a_token()
        {
            _handler.At(Device, Recording(FromBackend(HttpStatusCode.OK, ConfigJson)));

            await Probe().AskAsync(_certificate);

            Assert.Same(_certificate, Assert.Single(_certificatesGiven));
            var request = Assert.Single(_requests);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://device.example/api/agent/config?tenantId=" + TenantId, request.RequestUri!.AbsoluteUri);
            Assert.Equal("Contoso", Header(request, "X-Device-Manufacturer"));
            Assert.Equal("TestBox", Header(request, "X-Device-Model"));
            Assert.Equal("SN123", Header(request, "X-Device-SerialNumber"));
            Assert.Equal("2.0.0", Header(request, "X-Agent-Version"));
            Assert.Null(Header(request, "X-Bootstrap-Token"));
        }

        [Theory]
        [InlineData(HttpStatusCode.Unauthorized)]
        [InlineData(HttpStatusCode.Forbidden)]
        public async Task A_refusal_at_the_device_address_is_a_no_and_the_previous_address_is_not_asked(HttpStatusCode status)
        {
            _handler.At(Device, FromBackend(status, Rejected));
            _handler.At(Previous, FromBackend(HttpStatusCode.OK, ConfigJson));   // would say yes

            var verdict = await Probe().AskAsync(_certificate);

            Assert.Equal(CertificateHandoffVerdict.Refused, verdict);
            Assert.Empty(_handler.CallsTo(Previous));
            Assert.Contains(
                $"[INFO] Certificate handoff: the backend refuses this device's MDM certificate at https://device.example (http {(int)status} from the backend).",
                _tmp.ReadLogs());
        }

        [Theory]
        [InlineData((HttpStatusCode)429)]
        [InlineData(HttpStatusCode.ServiceUnavailable)]
        public async Task A_backend_that_says_come_back_later_gives_no_verdict_and_the_previous_address_is_not_asked(HttpStatusCode status)
        {
            _handler.At(Device, FromBackend(status, ComeBackLater));
            _handler.At(Previous, FromBackend(HttpStatusCode.OK, ConfigJson));   // would say yes

            var verdict = await Probe().AskAsync(_certificate);

            Assert.Equal(CertificateHandoffVerdict.NoVerdict, verdict);
            Assert.Empty(_handler.CallsTo(Previous));
            Assert.Contains(
                $"[INFO] Certificate handoff: no verdict of the backend on this device's MDM certificate (https://device.example: http {(int)status} from the backend).",
                _tmp.ReadLogs());
        }

        [Theory]
        [InlineData("connection_refused")]
        [InlineData("certificate_required")]
        [InlineData("refusal_without_echo")]
        public async Task A_device_address_that_says_nothing_moves_the_question_to_the_previous_address(string kind)
        {
            _handler.At(Device, Silence(kind));
            _handler.At(Previous, FromBackend(HttpStatusCode.OK, ConfigJson));

            var verdict = await Probe().AskAsync(_certificate);

            Assert.Equal(CertificateHandoffVerdict.Accepted, verdict);
            Assert.Single(_handler.CallsTo(Device));
            Assert.Single(_handler.CallsTo(Previous));
            Assert.Contains(
                "[INFO] Certificate handoff: the backend accepts this device's MDM certificate at https://previous.example.",
                _tmp.ReadLogs());
        }

        [Theory]
        [InlineData(HttpStatusCode.Forbidden, CertificateHandoffVerdict.Refused)]
        [InlineData(HttpStatusCode.ServiceUnavailable, CertificateHandoffVerdict.NoVerdict)]
        public async Task The_previous_address_has_the_word_when_the_device_address_says_nothing(
            HttpStatusCode status, CertificateHandoffVerdict expected)
        {
            _handler.At(Device, Silence("connection_refused"));
            _handler.At(Previous, FromBackend(status, Rejected));

            var verdict = await Probe().AskAsync(_certificate);

            Assert.Equal(expected, verdict);
            Assert.Single(_handler.CallsTo(Previous));
        }

        [Fact]
        public async Task Two_addresses_that_say_nothing_give_no_verdict_and_each_is_asked_once()
        {
            _handler.At(Device, Silence("connection_refused"));
            _handler.At(Previous, Silence("certificate_required"));

            var verdict = await Probe().AskAsync(_certificate);

            Assert.Equal(CertificateHandoffVerdict.NoVerdict, verdict);
            Assert.Single(_handler.CallsTo(Device));
            Assert.Single(_handler.CallsTo(Previous));
            var logs = _tmp.ReadLogs();
            Assert.Contains("[INFO] Certificate handoff: no verdict of the backend on this device's MDM certificate (https://device.example: ", logs);
            Assert.Contains("; https://previous.example: ", logs);
        }

        [Fact]
        public async Task A_run_with_a_single_address_asks_only_there()
        {
            _handler.At(Device, Silence("connection_refused"));

            var verdict = await Probe(fallbackBaseUrl: null).AskAsync(_certificate);

            Assert.Equal(CertificateHandoffVerdict.NoVerdict, verdict);
            Assert.Single(_handler.Calls);
        }

        [Fact]
        public async Task A_client_that_cannot_be_built_gives_no_verdict()
        {
            var probe = new CertificateHandoffProbe(
                _ => throw new InvalidOperationException("no client today"),
                Device,
                Previous,
                TenantId,
                manufacturer: "Contoso",
                model: "TestBox",
                serialNumber: "SN123",
                agentVersion: "2.0.0",
                logger: _logger);

            var verdict = await probe.AskAsync(_certificate);

            Assert.Equal(CertificateHandoffVerdict.NoVerdict, verdict);
            Assert.Empty(_handler.Calls);
            Assert.Contains(
                "[INFO] Certificate handoff: no verdict of the backend on this device's MDM certificate (InvalidOperationException: no client today).",
                _tmp.ReadLogs());
        }

        [Fact]
        public async Task The_same_missing_verdict_is_written_to_the_log_once()
        {
            _handler.At(Device, FromBackend(HttpStatusCode.ServiceUnavailable, ComeBackLater));
            var probe = Probe();

            await probe.AskAsync(_certificate);
            await probe.AskAsync(_certificate);

            Assert.Equal(2, _handler.CallsTo(Device).Count);
            var logs = _tmp.ReadLogs();
            var line = "Certificate handoff: no verdict of the backend";
            Assert.Equal(logs.IndexOf(line, StringComparison.Ordinal), logs.LastIndexOf(line, StringComparison.Ordinal));
            Assert.Contains(line, logs);
        }
    }
}
