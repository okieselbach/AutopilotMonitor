using AutopilotMonitor.Agent.V2.Core.Configuration;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Program
{
    /// <summary>
    /// The backend addresses <see cref="AutopilotMonitor.Agent.V2.Program.BuildAgentConfiguration"/>
    /// gives a run, from the command line, the bootstrap config file and the await-enrollment
    /// file. The hosts are written out as in <c>BackendAddressesTests</c>.
    /// </summary>
    public sealed class BuildAgentConfigurationAddressTests
    {
        private const string DeviceAddress = "https://agent.autopilotmonitor.com";
        private const string PreviousAddress = "https://autopilotmonitor-api-eu.azurewebsites.net";
        private const string ReportAddress = "https://api.autopilotmonitor.com";

        private static AgentConfiguration Build(BootstrapConfigFile? bootstrapConfig, params string[] args) =>
            AutopilotMonitor.Agent.V2.Program.BuildAgentConfiguration(
                args: args,
                tenantId: "tenant-t",
                sessionId: "session-s",
                bootstrapConfig: bootstrapConfig,
                awaitConfig: null);

        [Fact]
        public void Without_arguments_the_run_has_the_device_address_and_the_previous_one_as_fallback()
        {
            var cfg = Build(bootstrapConfig: null);

            Assert.Equal(DeviceAddress, cfg.ApiBaseUrl);
            Assert.Equal(PreviousAddress, cfg.ApiFallbackBaseUrl);
            Assert.Equal(ReportAddress, cfg.DistressBaseUrl);
        }

        [Theory]
        [InlineData("--api-url")]
        [InlineData("--backend-api")]
        public void An_address_argument_is_the_only_address_of_the_run(string argument)
        {
            var cfg = Build(bootstrapConfig: null, argument, "https://lab.example");

            Assert.Equal("https://lab.example", cfg.ApiBaseUrl);
            Assert.Null(cfg.ApiFallbackBaseUrl);
            Assert.Null(cfg.DistressBaseUrl);
        }

        [Fact]
        public void A_bootstrap_token_on_the_command_line_sends_the_run_to_the_address_without_certificates()
        {
            var cfg = Build(bootstrapConfig: null, "--bootstrap-token", "token-1");

            Assert.True(cfg.UseBootstrapTokenAuth);
            Assert.False(cfg.UseClientCertAuth);
            Assert.Equal(ReportAddress, cfg.ApiBaseUrl);
            Assert.Equal(PreviousAddress, cfg.ApiFallbackBaseUrl);
            Assert.Equal(ReportAddress, cfg.DistressBaseUrl);
        }

        [Fact]
        public void A_bootstrap_token_from_the_config_file_sends_the_run_to_the_address_without_certificates()
        {
            var cfg = Build(new BootstrapConfigFile { BootstrapToken = "token-1" });

            Assert.True(cfg.UseBootstrapTokenAuth);
            Assert.False(cfg.UseClientCertAuth);
            Assert.Equal(ReportAddress, cfg.ApiBaseUrl);
            Assert.Equal(PreviousAddress, cfg.ApiFallbackBaseUrl);
        }

        private static void AssertCertificateRunAtTheDeviceAddress(AgentConfiguration cfg)
        {
            Assert.False(cfg.UseBootstrapTokenAuth);
            Assert.True(cfg.UseClientCertAuth);
            Assert.Null(cfg.BootstrapToken);
            Assert.Equal(DeviceAddress, cfg.ApiBaseUrl);
            Assert.Equal(PreviousAddress, cfg.ApiFallbackBaseUrl);
            Assert.Equal(ReportAddress, cfg.DistressBaseUrl);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void A_config_file_whose_token_was_taken_out_gives_a_certificate_run(string? leftInTheFile)
        {
            // What the process finds that starts after the certificate handoff.
            var cfg = Build(new BootstrapConfigFile { BootstrapToken = leftInTheFile, TenantId = "tenant-t", TenantIdWaitSeconds = 300 });

            AssertCertificateRunAtTheDeviceAddress(cfg);
            Assert.Equal(300, cfg.TenantIdWaitSeconds);
        }

        [Fact]
        public void Await_enrollment_on_the_command_line_gives_a_certificate_run_that_waits_first()
        {
            var cfg = Build(bootstrapConfig: null, "--await-enrollment");

            Assert.True(cfg.AwaitEnrollment);
            AssertCertificateRunAtTheDeviceAddress(cfg);
        }

        [Fact]
        public void Await_enrollment_from_its_file_gives_a_certificate_run_that_waits_first()
        {
            var cfg = AutopilotMonitor.Agent.V2.Program.BuildAgentConfiguration(
                args: System.Array.Empty<string>(),
                tenantId: "tenant-t",
                sessionId: "session-s",
                bootstrapConfig: null,
                awaitConfig: new AwaitEnrollmentConfigFile { TimeoutMinutes = 30 });

            Assert.True(cfg.AwaitEnrollment);
            Assert.Equal(30, cfg.AwaitEnrollmentTimeoutMinutes);
            AssertCertificateRunAtTheDeviceAddress(cfg);
        }

        [Fact]
        public void Without_await_enrollment_the_run_does_not_wait()
        {
            Assert.False(Build(bootstrapConfig: null).AwaitEnrollment);
        }
    }
}
