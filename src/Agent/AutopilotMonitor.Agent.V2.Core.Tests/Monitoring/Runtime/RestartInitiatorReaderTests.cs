using System.Diagnostics.Eventing.Reader;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Runtime;
using Xunit;
using LogEntry = AutopilotMonitor.Agent.V2.Core.Monitoring.Runtime.RestartInitiatorReader.LogEntry;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Monitoring.Runtime
{
    /// <summary>
    /// The entries follow the order and the texts of a real System log (Windows 11), newest first;
    /// only the device name is made up.
    /// </summary>
    public sealed class RestartInitiatorReaderTests
    {
        private static readonly LogEntry Boot = new LogEntry(RestartInitiatorReader.EventId_Boot);

        private static LogEntry Shutdown(string? process, string? reasonCode = "0x80020003") =>
            new LogEntry(RestartInitiatorReader.EventId_ShutdownInitiated, process, reasonCode);

        [Fact]
        public void Takes_the_process_logged_before_the_last_boot()
        {
            var initiator = RestartInitiatorReader.FindForLastBoot(new[]
            {
                Boot,
                Shutdown(@"C:\WINDOWS\servicing\TrustedInstaller.exe (DEVICE-1)", "0x80020003"),
                Boot,
                Shutdown(@"C:\WINDOWS\uus\AMD64\MoUsoCoreWorker.exe (DEVICE-1)", "0x80020010"),
            });

            Assert.Equal("TrustedInstaller.exe", initiator.Process);
            Assert.Equal("0x80020003", initiator.ReasonCode);
        }

        [Fact]
        public void A_crash_does_not_inherit_the_initiator_of_an_earlier_restart()
        {
            var initiator = RestartInitiatorReader.FindForLastBoot(new[]
            {
                Boot,
                Boot,
                Shutdown(@"C:\WINDOWS\servicing\TrustedInstaller.exe (DEVICE-1)"),
            });

            Assert.Equal("none", initiator.Process);
            Assert.Null(initiator.ReasonCode);
        }

        [Fact]
        public void A_shutdown_announced_after_the_last_boot_is_not_its_cause()
        {
            var initiator = RestartInitiatorReader.FindForLastBoot(new[]
            {
                Shutdown(@"C:\WINDOWS\system32\shutdown.exe (DEVICE-1)", "0x800000ff"),
                Boot,
                Shutdown(@"C:\Windows\System32\CloudExperienceHostBroker.exe (DEVICE-1)", "0x20004"),
                Boot,
            });

            Assert.Equal("CloudExperienceHostBroker.exe", initiator.Process);
            Assert.Equal("0x20004", initiator.ReasonCode);
        }

        [Fact]
        public void A_log_that_ends_before_the_earlier_boot_proves_no_absence()
        {
            Assert.Equal("unknown", RestartInitiatorReader.FindForLastBoot(new[] { Boot }).Process);
            Assert.Equal("unknown", RestartInitiatorReader.FindForLastBoot(new LogEntry[0]).Process);
        }

        [Fact]
        public void An_entry_without_a_process_is_unknown_and_not_none()
        {
            var initiator = RestartInitiatorReader.FindForLastBoot(new[] { Boot, Shutdown(null), Boot });

            Assert.Equal("unknown", initiator.Process);
            Assert.Null(initiator.ReasonCode);
        }

        [Theory]
        [InlineData(@"C:\WINDOWS\system32\winlogon.exe (DEVICE-1)", "winlogon.exe")]
        [InlineData(@"C:\Program Files (x86)\Vendor\setup.exe (DEVICE-1)", "setup.exe")]
        [InlineData(@"C:\Program Files (x86)\Vendor\setup.exe", "setup.exe")]
        [InlineData("winlogon.exe", "winlogon.exe")]
        [InlineData("", null)]
        [InlineData(null, null)]
        public void Process_is_the_file_name_without_path_and_device(string? logged, string? expected)
        {
            Assert.Equal(expected, RestartInitiatorReader.ProcessFileName(logged!));
        }

        [Fact]
        public void Query_is_accepted_by_the_event_log_service()
        {
            // ReadForLastBoot never throws, so a malformed query would only surface as "unknown".
            using (var reader = new EventLogReader(new EventLogQuery(
                "System", PathType.LogName, RestartInitiatorReader.XPath) { ReverseDirection = true }))
            {
                using (reader.ReadEvent()) { }
            }
        }
    }
}
