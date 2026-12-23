using System.Collections.Generic;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Telemetry.DeviceInfo;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Telemetry.DeviceInfo
{
    public sealed class DeviceInfoCollectorHardwareSpecTests
    {
        [Theory]
        [InlineData(26, "DDR4")]
        [InlineData(30, "LPDDR4")]
        [InlineData(34, "DDR5")]
        [InlineData(35, "LPDDR5")]
        [InlineData(2, "Type 2")] // virtual machines
        [InlineData(0, "Unknown")]
        public void Memory_type_is_named_by_its_smbios_number(int smbiosType, string expected)
        {
            Assert.Equal(expected, DeviceInfoCollector.MapMemoryType(smbiosType));
        }

        [Theory]
        [InlineData(57000L, 51300L, 90)]
        [InlineData(57000L, 57000L, 100)]
        [InlineData(57000L, 58140L, 100)] // a new battery above its design value
        [InlineData(0L, 51300L, null)]
        [InlineData(4294967295L, 51300L, null)]
        [InlineData(57000L, 4294967295L, null)]
        public void Battery_health_needs_both_capacities(long designed, long fullCharged, int? expected)
        {
            var data = new Dictionary<string, object>();

            DeviceInfoCollector.AddBatteryCapacity(data, Battery("BAT0", designed), Battery("BAT0", fullCharged));

            Assert.Equal(expected, data.TryGetValue("batteryHealthPercent", out var health) ? (int?)health : null);
            Assert.Equal(expected != null, data.ContainsKey("batteryDesignCapacityMWh"));
            Assert.Equal(expected != null, data.ContainsKey("batteryFullChargeCapacityMWh"));
        }

        [Fact]
        public void Capacities_of_two_batteries_are_never_mixed()
        {
            var data = new Dictionary<string, object>();

            DeviceInfoCollector.AddBatteryCapacity(data, Battery("BAT0", 24000), Battery("BAT1", 48000));

            Assert.Empty(data);
        }

        private static Dictionary<string, long> Battery(string name, long capacity) =>
            new Dictionary<string, long> { [name] = capacity };
    }
}
