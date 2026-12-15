using System;
using System.Linq;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Transport;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Monitoring.Transport
{
    /// <summary>
    /// The generated IANA → Windows time zone map (tools/timezones/generate.mjs). Inputs are zones
    /// the geo providers sent from devices; expected values are Windows' own zone ids. Neither is
    /// read from the map under test.
    /// </summary>
    public class WindowsZoneMapTests
    {
        // Zones the providers sent from devices that the hand-written table did not know.
        [Theory]
        [InlineData("Europe/Sarajevo", "Central European Standard Time")]
        [InlineData("Europe/Skopje", "Central European Standard Time")]
        [InlineData("America/Kentucky/Louisville", "Eastern Standard Time")]
        [InlineData("Asia/Manila", "Singapore Standard Time")]
        [InlineData("Africa/Accra", "Greenwich Standard Time")]
        [InlineData("America/Indiana/Indianapolis", "US Eastern Standard Time")]
        [InlineData("Africa/Lusaka", "South Africa Standard Time")]
        [InlineData("Africa/Kampala", "E. Africa Standard Time")]
        public void Zones_the_old_table_missed_now_map(string iana, string windows)
        {
            Assert.Equal(windows, WindowsZoneMap.IanaToWindows[iana]);
        }

        // Current IANA names whose CLDR row still carries the old name: they map through the
        // alias lists.
        [Theory]
        [InlineData("Asia/Kolkata", "India Standard Time")]
        [InlineData("Europe/Kyiv", "FLE Standard Time")]
        [InlineData("Asia/Ho_Chi_Minh", "SE Asia Standard Time")]
        [InlineData("Asia/Kathmandu", "Nepal Standard Time")]
        [InlineData("America/Argentina/Buenos_Aires", "Argentina Standard Time")]
        public void Current_names_map_through_the_aliases(string iana, string windows)
        {
            Assert.Equal(windows, WindowsZoneMap.IanaToWindows[iana]);
        }

        [Theory]
        [InlineData("Europe/Berlin", "W. Europe Standard Time")]
        [InlineData("Europe/London", "GMT Standard Time")]
        [InlineData("America/New_York", "Eastern Standard Time")]
        [InlineData("Etc/UTC", "UTC")]
        [InlineData("europe/berlin", "W. Europe Standard Time")]
        public void Common_zones_map_regardless_of_letter_case(string iana, string windows)
        {
            Assert.Equal(windows, WindowsZoneMap.IanaToWindows[iana]);
        }

        // Catches a parser slip that produces ids Windows does not have. A zone Microsoft adds in
        // a later update fails here only on a machine that lacks that update.
        [Fact]
        public void Every_windows_zone_of_the_map_exists_on_this_machine()
        {
            var missing = WindowsZoneMap.IanaToWindows.Values
                .Distinct()
                .Where(id =>
                {
                    try
                    {
                        TimeZoneInfo.FindSystemTimeZoneById(id);
                        return false;
                    }
                    catch (TimeZoneNotFoundException)
                    {
                        return true;
                    }
                })
                .ToList();

            Assert.Empty(missing);
        }
    }
}
