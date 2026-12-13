using AutopilotMonitor.Agent.V2.Core.Configuration;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Program
{
    /// <summary>
    /// The backend addresses <see cref="AutopilotMonitor.Agent.V2.Program.BuildAgentConfiguration"/>
    /// gives a run, from the command line and the bootstrap config file. The hosts are written
    /// out as in <c>BackendAddressesTests</c>.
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
        public void A_bootstrap_token_on_the_command_line_keeps_the_run_at_the_previous_address()
        {
            var cfg = Build(bootstrapConfig: null, "--bootstrap-token", "token-1");

            Assert.True(cfg.UseBootstrapTokenAuth);
            Assert.Equal(PreviousAddress, cfg.ApiBaseUrl);
            Assert.Null(cfg.ApiFallbackBaseUrl);
            Assert.Equal(ReportAddress, cfg.DistressBaseUrl);
        }

        [Fact]
        public void A_bootstrap_token_from_the_config_file_keeps_the_run_at_the_previous_address()
        {
            var cfg = Build(new BootstrapConfigFile { BootstrapToken = "token-1" });

            Assert.True(cfg.UseBootstrapTokenAuth);
            Assert.Equal(PreviousAddress, cfg.ApiBaseUrl);
            Assert.Null(cfg.ApiFallbackBaseUrl);
        }
    }
}
