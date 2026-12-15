using System;
using System.ComponentModel;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Transport;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Monitoring.Transport
{
    /// <summary>
    /// Failure texts of the time zone setter. TrySetTimezone itself runs tzutil and would change
    /// the time zone of the machine running the tests, so only the pure parts are covered here.
    /// </summary>
    public class TimezoneServiceTests
    {
        [Fact]
        public void A_refused_tzutil_start_names_the_cause()
        {
            var text = TimezoneService.DescribeFailure(new Win32Exception(5, "Access is denied"));

            Assert.Equal(
                "Windows refused to start tzutil.exe (Access is denied), for example by an attack surface reduction rule; the agent tries again at its next start",
                text);
        }

        [Fact]
        public void Other_failures_keep_their_text()
        {
            Assert.Equal("The system cannot find the file specified",
                TimezoneService.DescribeFailure(new Win32Exception(2, "The system cannot find the file specified")));
            Assert.Equal("No process is associated with this object.",
                TimezoneService.DescribeFailure(new InvalidOperationException("No process is associated with this object.")));
        }
    }
}
