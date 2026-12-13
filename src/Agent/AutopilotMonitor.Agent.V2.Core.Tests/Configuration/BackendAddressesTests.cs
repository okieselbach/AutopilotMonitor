using AutopilotMonitor.Agent.V2.Core.Configuration;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Configuration
{
    /// <summary>
    /// <see cref="BackendAddresses"/>: which addresses a run has. The hosts are written out here
    /// on purpose: they are built into every released agent and named in customer firewalls, so a
    /// change of a constant has to show up as a failing test.
    /// </summary>
    public sealed class BackendAddressesTests
    {
        private const string DeviceAddress = "https://agent.autopilotmonitor.com";
        private const string PreviousAddress = "https://autopilotmonitor-api-eu.azurewebsites.net";
        private const string ReportAddress = "https://api.autopilotmonitor.com";

        [Fact]
        public void A_device_with_a_certificate_uses_the_device_address_and_falls_back_to_the_previous_one()
        {
            var addresses = BackendAddresses.Resolve(overrideUrl: null, useBootstrapTokenAuth: false);

            Assert.Equal(DeviceAddress, addresses.BaseUrl);
            Assert.Equal(PreviousAddress, addresses.FallbackBaseUrl);
        }

        [Fact]
        public void A_device_with_a_bootstrap_token_uses_the_address_without_certificates_and_falls_back_to_the_previous_one()
        {
            var addresses = BackendAddresses.Resolve(overrideUrl: null, useBootstrapTokenAuth: true);

            Assert.Equal(ReportAddress, addresses.BaseUrl);
            Assert.Equal(PreviousAddress, addresses.FallbackBaseUrl);
        }

        [Fact]
        public void A_bootstrap_token_never_goes_to_the_device_address()
        {
            var addresses = BackendAddresses.Resolve(overrideUrl: null, useBootstrapTokenAuth: true);

            Assert.DoesNotContain(
                DeviceAddress,
                new[] { addresses.BaseUrl, addresses.FallbackBaseUrl, addresses.DistressBaseUrl });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_address_from_the_command_line_is_the_only_address(bool useBootstrapTokenAuth)
        {
            var addresses = BackendAddresses.Resolve("https://lab.example", useBootstrapTokenAuth);

            Assert.Equal("https://lab.example", addresses.BaseUrl);
            Assert.Null(addresses.FallbackBaseUrl);
            Assert.Null(addresses.DistressBaseUrl);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_report_without_a_certificate_is_tried_at_the_address_for_such_requests_first(bool useBootstrapTokenAuth)
        {
            var addresses = BackendAddresses.Resolve(overrideUrl: null, useBootstrapTokenAuth);

            Assert.Equal(ReportAddress, addresses.DistressBaseUrl);
        }
    }
}
