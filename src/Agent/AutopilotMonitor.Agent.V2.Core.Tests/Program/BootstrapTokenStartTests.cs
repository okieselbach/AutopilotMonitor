using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using AutopilotMonitor.Agent.V2.Core.Configuration;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Security;
using AutopilotMonitor.Agent.V2.Core.Tests.Harness;
using AutopilotMonitor.Agent.V2.Core.Tests.Transport;
using AutopilotMonitor.Agent.V2.Runtime;
using Newtonsoft.Json;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Program
{
    /// <summary>
    /// <see cref="BootstrapTokenStart"/>: what a process that holds a bootstrap token decides at
    /// its start, and how the token comes off the disk
    /// (<c>Program.RemovePersistedBootstrapToken</c>). The certificate store and the backend
    /// are the delegates of <see cref="BootstrapTokenStart.Decide"/>; no test here reads the
    /// store of the machine or sends a request.
    /// </summary>
    public sealed class BootstrapTokenStartTests : IDisposable
    {
        private const string Token = "token-1";
        private const string LabAddress = "https://lab.example";

        private readonly TempDirectory _tmp = new TempDirectory();
        private readonly X509Certificate2 _certificate = ServerCertificateObserverTests.SelfSigned("CN=Example Device");
        private readonly AgentLogger _logger;

        private int _certificateLookups;
        private int _waits;
        private int _questions;
        private int _removals;
        private X509Certificate2? _asked;

        public BootstrapTokenStartTests()
        {
            _logger = new AgentLogger(Path.Combine(_tmp.Path, "logs"), AgentLogLevel.Info);
        }

        public void Dispose()
        {
            _certificate.Dispose();
            _tmp.Dispose();
        }

        private static AgentConfiguration TokenRun(string? apiUrlOverride = null)
        {
            var config = new AgentConfiguration { TenantId = "tenant-t", SessionId = "session-s" };
            config.AuthenticateWith(Token, apiUrlOverride);
            return config;
        }

        private BootstrapTokenStartResult Decide(
            AgentConfiguration config,
            X509Certificate2? inStore,
            CertificateHandoffVerdict verdict = CertificateHandoffVerdict.Accepted,
            bool startedWithArguments = false,
            bool waitsForCertificateBeforeObserving = false,
            X509Certificate2? arrivesWhileWaiting = null,
            bool tokenComesOff = true,
            string? apiUrlOverride = null) =>
            BootstrapTokenStart.Decide(
                config,
                apiUrlOverride,
                BackendAddresses.Resolve(apiUrlOverride, useBootstrapTokenAuth: false),
                startedWithArguments,
                waitsForCertificateBeforeObserving,
                findCertificate: () =>
                {
                    _certificateLookups++;
                    return inStore!;
                },
                waitForCertificate: () =>
                {
                    _waits++;
                    return arrivesWhileWaiting!;
                },
                askBackend: certificate =>
                {
                    _questions++;
                    _asked = certificate;
                    return verdict;
                },
                removeToken: () =>
                {
                    _removals++;
                    return tokenComesOff;
                },
                logger: _logger);

        private static void AssertRunsWithTheToken(AgentConfiguration config)
        {
            var untouched = TokenRun();
            Assert.True(config.UseBootstrapTokenAuth);
            Assert.False(config.UseClientCertAuth);
            Assert.Equal(Token, config.BootstrapToken);
            Assert.Equal(untouched.ApiBaseUrl, config.ApiBaseUrl);
            Assert.Equal(untouched.ApiFallbackBaseUrl, config.ApiFallbackBaseUrl);
            Assert.Equal(untouched.DistressBaseUrl, config.DistressBaseUrl);
        }

        private static void AssertRunsWithTheCertificate(AgentConfiguration config, string? apiUrlOverride = null)
        {
            var addresses = BackendAddresses.Resolve(apiUrlOverride, useBootstrapTokenAuth: false);
            Assert.False(config.UseBootstrapTokenAuth);
            Assert.True(config.UseClientCertAuth);
            Assert.Null(config.BootstrapToken);
            Assert.Equal(addresses.BaseUrl, config.ApiBaseUrl);
            Assert.Equal(addresses.FallbackBaseUrl, config.ApiFallbackBaseUrl);
            Assert.Equal(addresses.DistressBaseUrl, config.DistressBaseUrl);
        }

        // ================================================================== Decide

        [Fact]
        public void Without_a_certificate_the_run_keeps_the_token_and_a_watcher_waits_for_the_certificate()
        {
            var config = TokenRun();

            var result = Decide(config, inStore: null);

            Assert.False(result.ShouldExit);
            Assert.True(result.WatchForCertificate);
            Assert.False(result.AskedAtStart);
            Assert.Equal(BackendAddresses.Resolve(null, useBootstrapTokenAuth: false).BaseUrl, result.CertificateAddresses.BaseUrl);
            Assert.Equal(BackendAddresses.Resolve(null, useBootstrapTokenAuth: false).FallbackBaseUrl, result.CertificateAddresses.FallbackBaseUrl);
            AssertRunsWithTheToken(config);
            Assert.Equal(1, _certificateLookups);
            Assert.Equal(0, _waits);
            Assert.Equal(0, _questions);
            Assert.Equal(0, _removals);
            Assert.Contains(
                "[INFO] Bootstrap token: no MDM certificate yet. This run authenticates with the token.",
                _tmp.ReadLogs());
        }

        [Fact]
        public void A_certificate_the_backend_accepts_takes_the_token_off_the_disk_and_the_run_uses_the_certificate()
        {
            var config = TokenRun();

            var result = Decide(config, inStore: _certificate, verdict: CertificateHandoffVerdict.Accepted);

            Assert.False(result.ShouldExit);
            Assert.False(result.WatchForCertificate);
            Assert.Same(_certificate, _asked);
            Assert.Equal(1, _questions);
            Assert.Equal(1, _removals);
            Assert.Equal(0, _waits);
            AssertRunsWithTheCertificate(config);
            Assert.Contains("[INFO] Bootstrap token: this run authenticates with the MDM certificate.", _tmp.ReadLogs());
        }

        [Fact]
        public void An_accepted_certificate_keeps_an_address_from_the_command_line()
        {
            var config = TokenRun(LabAddress);

            Decide(config, inStore: _certificate, verdict: CertificateHandoffVerdict.Accepted, apiUrlOverride: LabAddress);

            AssertRunsWithTheCertificate(config, LabAddress);
            Assert.Equal(LabAddress, config.ApiBaseUrl);
            Assert.Null(config.ApiFallbackBaseUrl);
        }

        [Fact]
        public void A_token_that_stays_on_the_disk_does_not_keep_the_run_from_the_certificate()
        {
            var config = TokenRun();

            var result = Decide(config, inStore: _certificate, verdict: CertificateHandoffVerdict.Accepted, tokenComesOff: false);

            Assert.False(result.WatchForCertificate);
            AssertRunsWithTheCertificate(config);
            Assert.Contains(
                "[WARN] Bootstrap token: the token is still on the disk. The next start takes it off.",
                _tmp.ReadLogs());
        }

        [Fact]
        public void A_token_that_came_off_the_disk_is_no_warning()
        {
            Decide(TokenRun(), inStore: _certificate, verdict: CertificateHandoffVerdict.Accepted);

            Assert.DoesNotContain("[WARN]", _tmp.ReadLogs());
        }

        [Fact]
        public void A_certificate_the_backend_refuses_leaves_the_run_with_the_token_and_nothing_asks_again()
        {
            var config = TokenRun();

            var result = Decide(config, inStore: _certificate, verdict: CertificateHandoffVerdict.Refused);

            Assert.False(result.ShouldExit);
            Assert.False(result.WatchForCertificate);
            Assert.Equal(1, _questions);
            Assert.Equal(0, _removals);
            AssertRunsWithTheToken(config);
            Assert.Contains("[INFO] Bootstrap token: this run authenticates with the token.", _tmp.ReadLogs());
        }

        [Fact]
        public void Without_a_verdict_the_run_keeps_the_token_and_a_watcher_asks_again()
        {
            var config = TokenRun();

            var result = Decide(config, inStore: _certificate, verdict: CertificateHandoffVerdict.NoVerdict);

            Assert.False(result.ShouldExit);
            Assert.True(result.WatchForCertificate);
            Assert.True(result.AskedAtStart);
            Assert.Equal(0, _removals);
            AssertRunsWithTheToken(config);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_run_started_with_arguments_gets_no_watcher(bool certificateInStore)
        {
            var config = TokenRun();

            var result = Decide(
                config,
                inStore: certificateInStore ? _certificate : null,
                verdict: CertificateHandoffVerdict.NoVerdict,
                startedWithArguments: true);

            Assert.False(result.ShouldExit);
            Assert.False(result.WatchForCertificate);
            AssertRunsWithTheToken(config);
            Assert.Contains(
                "[INFO] Bootstrap token: this run was started with arguments and keeps the token until it ends.",
                _tmp.ReadLogs());
        }

        [Fact]
        public void A_run_started_with_arguments_still_moves_to_a_certificate_the_backend_accepts()
        {
            var config = TokenRun();

            Decide(config, inStore: _certificate, verdict: CertificateHandoffVerdict.Accepted, startedWithArguments: true);

            AssertRunsWithTheCertificate(config);
            Assert.Equal(1, _removals);
        }

        // ------------------------------------------------------------ the cautious variant

        [Fact]
        public void The_release_observes_with_the_token_from_the_start()
        {
            Assert.False(BootstrapTokenStart.WaitsForCertificateBeforeObserving);
        }

        [Fact]
        public void The_cautious_variant_waits_for_the_certificate_and_asks_with_it()
        {
            var config = TokenRun();

            var result = Decide(
                config,
                inStore: null,
                verdict: CertificateHandoffVerdict.Accepted,
                waitsForCertificateBeforeObserving: true,
                arrivesWhileWaiting: _certificate);

            Assert.False(result.ShouldExit);
            Assert.Equal(1, _waits);
            Assert.Same(_certificate, _asked);
            AssertRunsWithTheCertificate(config);
            Assert.Contains(
                "[INFO] Bootstrap token: no MDM certificate yet. Waiting for it before the session starts.",
                _tmp.ReadLogs());
        }

        [Fact]
        public void The_cautious_variant_exits_with_3_when_no_certificate_arrives()
        {
            var config = TokenRun();

            var result = Decide(config, inStore: null, waitsForCertificateBeforeObserving: true, arrivesWhileWaiting: null);

            Assert.True(result.ShouldExit);
            Assert.Equal(3, result.ExitCode);
            Assert.False(result.WatchForCertificate);
            Assert.Equal(1, _waits);
            Assert.Equal(0, _questions);
            AssertRunsWithTheToken(config);
            Assert.Contains(
                "[ERROR] Bootstrap token: timed out waiting for the MDM certificate. Exiting.",
                _tmp.ReadLogs());
        }

        [Fact]
        public void The_cautious_variant_does_not_wait_for_a_certificate_that_is_there()
        {
            Decide(TokenRun(), inStore: _certificate, waitsForCertificateBeforeObserving: true);

            Assert.Equal(0, _waits);
            Assert.Equal(1, _questions);
        }

        // ================================================================== Run

        [Fact]
        public void A_process_without_a_token_passes_the_start_untouched()
        {
            // The certificate mode and --await-enrollment: no lookup, no question, no file.
            var config = new AgentConfiguration { TenantId = "tenant-t", SessionId = "session-s", AwaitEnrollment = true };
            config.AuthenticateWith(bootstrapToken: null, apiUrlOverride: LabAddress);

            var result = BootstrapTokenStart.Run(config, Array.Empty<string>(), _tmp.Path, "2.0.0", _logger);

            Assert.Same(BootstrapTokenStartResult.WithoutWatcher, result);
            Assert.False(result.ShouldExit);
            Assert.False(result.WatchForCertificate);
            AssertRunsWithTheCertificate(config, LabAddress);
            Assert.DoesNotContain("Bootstrap token:", _tmp.ReadLogs());
            Assert.False(File.Exists(BootstrapConfigPath));
        }

        // ================================================================== RemovePersistedBootstrapToken

        private string BootstrapConfigPath =>
            Path.Combine(_tmp.Path, AutopilotMonitor.Agent.V2.Program.BootstrapConfigFileName);

        private void WriteBootstrapConfig(BootstrapConfigFile content) =>
            File.WriteAllText(BootstrapConfigPath, JsonConvert.SerializeObject(content));   // as --install writes it

        private bool RemoveToken() =>
            AutopilotMonitor.Agent.V2.Program.RemovePersistedBootstrapToken(_tmp.Path, _logger);

        [Theory]
        [InlineData("tenant-t", 300)]
        [InlineData("tenant-t", null)]
        [InlineData(null, 0)]
        public void The_token_leaves_the_file_and_the_rest_stays(string? tenantId, int? tenantIdWaitSeconds)
        {
            WriteBootstrapConfig(new BootstrapConfigFile
            {
                BootstrapToken = Token,
                TenantId = tenantId,
                TenantIdWaitSeconds = tenantIdWaitSeconds,
            });

            Assert.True(RemoveToken());

            Assert.DoesNotContain(Token, File.ReadAllText(BootstrapConfigPath));
            var left = AutopilotMonitor.Agent.V2.Program.TryReadBootstrapConfig(_tmp.Path, _logger);
            Assert.NotNull(left);
            Assert.Null(left!.BootstrapToken);
            Assert.Equal(tenantId, left.TenantId);
            Assert.Equal(tenantIdWaitSeconds, left.TenantIdWaitSeconds);
        }

        [Fact]
        public void A_file_with_nothing_but_the_token_is_deleted()
        {
            WriteBootstrapConfig(new BootstrapConfigFile { BootstrapToken = Token });

            Assert.True(RemoveToken());

            Assert.False(File.Exists(BootstrapConfigPath));
        }

        [Fact]
        public void A_file_that_cannot_be_read_as_a_config_is_deleted()
        {
            File.WriteAllText(BootstrapConfigPath, "{\"BootstrapToken\":\"" + Token);

            Assert.True(RemoveToken());

            Assert.False(File.Exists(BootstrapConfigPath));
        }

        [Fact]
        public void Without_a_file_no_token_is_on_the_disk()
        {
            Assert.True(RemoveToken());

            Assert.False(File.Exists(BootstrapConfigPath));
        }

        [Fact]
        public void A_file_without_a_token_stays_as_it_is()
        {
            WriteBootstrapConfig(new BootstrapConfigFile { TenantId = "tenant-t", TenantIdWaitSeconds = 300 });
            var before = File.ReadAllText(BootstrapConfigPath);
            var writtenAt = File.GetLastWriteTimeUtc(BootstrapConfigPath);

            Assert.True(RemoveToken());

            Assert.Equal(before, File.ReadAllText(BootstrapConfigPath));
            Assert.Equal(writtenAt, File.GetLastWriteTimeUtc(BootstrapConfigPath));
        }

        [Fact]
        public void A_file_that_is_held_open_keeps_its_token_and_the_caller_hears_it()
        {
            WriteBootstrapConfig(new BootstrapConfigFile { BootstrapToken = Token, TenantId = "tenant-t" });

            using (new FileStream(BootstrapConfigPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.False(RemoveToken());
            }

            Assert.Contains(Token, File.ReadAllText(BootstrapConfigPath));
            Assert.Contains(
                "[WARN] Bootstrap token: could not take the token out of bootstrap-config.json (",
                _tmp.ReadLogs());
        }
    }
}
