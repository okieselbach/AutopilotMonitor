#nullable enable
using AutopilotMonitor.Agent.V2.Core.Monitoring.Transport;
using Newtonsoft.Json.Linq;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Monitoring.Transport
{
    /// <summary>
    /// Response parsers of the geo providers. Addresses come from the RFC 5737 documentation
    /// ranges and AS numbers from the RFC 5398 documentation range — never real ones.
    /// </summary>
    public class GeoLocationServiceTests
    {
        [Fact]
        public void ParseDoGeo_maps_country_and_egress_ip_and_ignores_the_do_service_fields()
        {
            var json = JObject.Parse(@"{
                ""ExternalIpAddress"": ""203.0.113.7"",
                ""CountryCode"": ""DE"",
                ""KeyValue_EndpointFullUri"": ""https://kv601.prod.do.dsp.mp.microsoft.com/all"",
                ""Version"": ""26A6D4D6994E8DA5"",
                ""CacheId"": ""7"",
                ""ContentCert"": false,
                ""DownloadModeFailSafe"": """"
            }");

            var result = GeoLocationService.ParseDoGeo(json);

            Assert.NotNull(result);
            Assert.Equal("DE", result.Country);
            Assert.Equal("203.0.113.7", result.Ip);
            Assert.Equal("do-geo", result.Source);
            Assert.Null(result.Region);
            Assert.Null(result.City);
            Assert.Null(result.Loc);
            Assert.Null(result.Timezone);
            Assert.Null(result.Asn);
            Assert.Null(result.AsOrg);
        }

        [Theory]
        [InlineData(@"{ ""ExternalIpAddress"": ""203.0.113.7"" }")]
        [InlineData(@"{ ""ExternalIpAddress"": ""203.0.113.7"", ""CountryCode"": """" }")]
        public void ParseDoGeo_without_country_is_a_failure(string body)
        {
            Assert.Null(GeoLocationService.ParseDoGeo(JObject.Parse(body)));
        }

        [Fact]
        public void ParseIpInfo_maps_all_fields()
        {
            var json = JObject.Parse(@"{
                ""ip"": ""198.51.100.4"", ""city"": ""Stuttgart"", ""region"": ""Baden-Wurttemberg"",
                ""country"": ""DE"", ""loc"": ""48.7823,9.1770"", ""timezone"": ""Europe/Berlin"",
                ""org"": ""AS64496 Example Networks GmbH""
            }");

            var result = GeoLocationService.ParseIpInfo(json);

            Assert.Equal("DE", result.Country);
            Assert.Equal("Baden-Wurttemberg", result.Region);
            Assert.Equal("Stuttgart", result.City);
            Assert.Equal("48.7823,9.1770", result.Loc);
            Assert.Equal("Europe/Berlin", result.Timezone);
            Assert.Equal("198.51.100.4", result.Ip);
            Assert.Equal("AS64496", result.Asn);
            Assert.Equal("Example Networks GmbH", result.AsOrg);
            Assert.Equal("ipinfo", result.Source);
        }

        [Fact]
        public void ParseIpInfo_without_org_has_no_network()
        {
            var result = GeoLocationService.ParseIpInfo(JObject.Parse(@"{ ""country"": ""DE"", ""timezone"": ""Europe/Berlin"" }"));

            Assert.Null(result.Asn);
            Assert.Null(result.AsOrg);
            Assert.Equal("", result.DescribeNetwork());
        }

        [Theory]
        [InlineData("AS64496 Example Networks GmbH", "AS64496", "Example Networks GmbH")]
        [InlineData("as64496 Example Networks GmbH", "AS64496", "Example Networks GmbH")]
        [InlineData("  AS64496   Example  ", "AS64496", "Example")]
        [InlineData("AS64496", "AS64496", null)]
        [InlineData("Example Networks GmbH", null, "Example Networks GmbH")]
        [InlineData("AS Example Networks", null, "AS Example Networks")]
        [InlineData("ASN64496 Example", null, "ASN64496 Example")]
        [InlineData("64496 Example", null, "64496 Example")]
        [InlineData("   ", null, null)]
        [InlineData(null, null, null)]
        public void SplitIpInfoOrg_takes_a_leading_AS_number_and_keeps_the_rest_as_the_operator(string? org, string? asn, string? asOrg)
        {
            var (actualAsn, actualAsOrg) = GeoLocationService.SplitIpInfoOrg(org!);

            Assert.Equal(asn, actualAsn);
            Assert.Equal(asOrg, actualAsOrg);
        }

        [Fact]
        public void ParseIfConfigCo_maps_the_network_and_normalizes_the_AS_number()
        {
            var full = GeoLocationService.ParseIfConfigCo(JObject.Parse(@"{
                ""country_iso"": ""DE"", ""asn"": ""as64497"", ""asn_org"": ""EXAMPLE-NET-AS""
            }"));
            var none = GeoLocationService.ParseIfConfigCo(JObject.Parse(@"{ ""country_iso"": ""DE"" }"));
            var numeric = GeoLocationService.ParseIfConfigCo(JObject.Parse(@"{ ""country_iso"": ""DE"", ""asn"": 64497, ""asn_org"": "" "" }"));

            Assert.Equal("AS64497", full.Asn);
            Assert.Equal("EXAMPLE-NET-AS", full.AsOrg);
            Assert.Null(none.Asn);
            Assert.Null(none.AsOrg);
            Assert.Null(numeric.Asn);
            Assert.Null(numeric.AsOrg);
        }

        [Fact]
        public void ToDictionary_carries_the_network_but_never_the_egress_ip()
        {
            var data = new GeoLocationResult
            {
                Country = "DE", Asn = "AS64496", AsOrg = "Example Networks GmbH", Ip = "198.51.100.4", Source = "ipinfo",
            }.ToDictionary();

            Assert.Equal("AS64496", data["asn"]);
            Assert.Equal("Example Networks GmbH", data["asOrg"]);
            Assert.DoesNotContain("ip", data.Keys);
        }

        [Fact]
        public void ParseIfConfigCo_joins_coordinates_and_leaves_loc_empty_without_them()
        {
            var withCoords = GeoLocationService.ParseIfConfigCo(JObject.Parse(@"{
                ""ip"": ""198.51.100.4"", ""country_iso"": ""DE"", ""region_name"": ""Bavaria"",
                ""city"": ""Munich"", ""latitude"": 48.13, ""longitude"": 11.58, ""time_zone"": ""Europe/Berlin""
            }"));
            var withoutCoords = GeoLocationService.ParseIfConfigCo(JObject.Parse(@"{ ""country_iso"": ""DE"" }"));

            Assert.Equal("48.13,11.58", withCoords.Loc);
            Assert.Equal("DE", withCoords.Country);
            Assert.Equal("Bavaria", withCoords.Region);
            Assert.Equal("ifconfig.co", withCoords.Source);
            Assert.Equal("", withoutCoords.Loc);
        }

        [Fact]
        public void Describe_skips_the_parts_a_provider_did_not_return()
        {
            Assert.Equal("Stuttgart, BW, DE", new GeoLocationResult { City = "Stuttgart", Region = "BW", Country = "DE" }.Describe());
            Assert.Equal("DE", new GeoLocationResult { Country = "DE", Region = "" }.Describe());
            Assert.Equal("AS64496 Example", new GeoLocationResult { Asn = "AS64496", AsOrg = "Example" }.DescribeNetwork());
            Assert.Equal("AS64496", new GeoLocationResult { Asn = "AS64496" }.DescribeNetwork());
            Assert.Equal("Example", new GeoLocationResult { AsOrg = "Example" }.DescribeNetwork());
        }
    }
}
