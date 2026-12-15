using System;
using System.Collections.Generic;
using System.Linq;
using AutopilotMonitor.Functions.Functions.Metrics;
using AutopilotMonitor.Shared.Models;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Windows 365 Cloud PCs on the geographic page: their location is the Azure region they run in,
/// so <see cref="GetGeographicMetricsFunction.ComputeGeographicMetrics"/> lists them apart from the
/// physical devices of the same city and keeps them out of the benchmark, and the drilldown can
/// ask for one side only.
/// </summary>
public class GeographicMetricsCloudPcTests
{
    private static SessionSummary S(string city, int durationMinutes, bool isCloudPc) => new()
    {
        TenantId = "00000000-0000-0000-0000-000000000fe0",
        SessionId = Guid.NewGuid().ToString(),
        Status = SessionStatus.Succeeded,
        StartedAt = DateTime.UtcNow.AddHours(-2),
        DurationSeconds = durationMinutes * 60,
        GeoCountry = "DE",
        GeoRegion = "Hesse",
        GeoCity = city,
        GeoLoc = "50.1155,8.6842",
        IsCloudPc = isCloudPc,
    };

    private static List<SessionSummary> FrankfurtWithCloudPcs() => new()
    {
        S("Frankfurt am Main", 40, isCloudPc: false),
        S("Frankfurt am Main", 50, isCloudPc: false),
        S("Frankfurt am Main", 60, isCloudPc: false),
        S("Frankfurt am Main", 20, isCloudPc: true),
        S("Frankfurt am Main", 20, isCloudPc: true),
        S("Frankfurt am Main", 20, isCloudPc: true),
        S("Frankfurt am Main", 20, isCloudPc: true),
    };

    [Fact]
    public void Cloud_pcs_of_the_same_city_get_their_own_row_and_stay_out_of_the_physical_one()
    {
        var result = GetGeographicMetricsFunction.ComputeGeographicMetrics(
            FrankfurtWithCloudPcs(), new List<AppInstallSummary>(), "city");

        var physical = Assert.Single(result.Locations);
        var cloud = Assert.Single(result.CloudPcLocations);
        Assert.Equal(3, physical.SessionCount);
        Assert.Equal(4, cloud.SessionCount);
        Assert.Equal(physical.LocationKey, cloud.LocationKey);
        Assert.Equal(7, result.LocationsWithData);
        Assert.Equal(4, result.CloudPcSessionsWithData);
    }

    [Fact]
    public void The_benchmark_is_computed_over_physical_devices_only_and_cloud_rows_compare_against_it()
    {
        var result = GetGeographicMetricsFunction.ComputeGeographicMetrics(
            FrankfurtWithCloudPcs(), new List<AppInstallSummary>(), "city");

        // Physical: (40 + 50 + 60) / 3 = 50 min. With the Cloud PCs mixed in it would be 32.9.
        Assert.Equal(50d, result.GlobalAverages.AvgDurationMinutes);
        var cloud = Assert.Single(result.CloudPcLocations);
        Assert.Equal(20d, cloud.AvgDurationMinutes);
        Assert.Equal(-60d, cloud.DurationVsGlobalPct);
    }

    [Fact]
    public void Cloud_pc_rows_never_count_as_outliers()
    {
        // Five physical sites around 50 min and one Cloud PC region at 5 min: far outside the
        // physical spread, yet not an outlier of a benchmark it is not part of.
        var sessions = new List<SessionSummary>();
        foreach (var (city, minutes) in new[] { ("Hamburg", 48), ("Berlin", 50), ("Munich", 52), ("Cologne", 49), ("Stuttgart", 51) })
            sessions.AddRange(Enumerable.Range(0, 3).Select(_ => S(city, minutes, isCloudPc: false)));
        sessions.AddRange(Enumerable.Range(0, 3).Select(_ => S("Frankfurt am Main", 5, isCloudPc: true)));

        var result = GetGeographicMetricsFunction.ComputeGeographicMetrics(sessions, new List<AppInstallSummary>(), "city");

        var cloud = Assert.Single(result.CloudPcLocations);
        Assert.False(cloud.IsOutlier);
        Assert.Null(cloud.OutlierDirection);
        Assert.Equal(5, result.Locations.Count);
    }

    [Fact]
    public void A_tenant_without_cloud_pcs_gets_an_empty_cloud_list()
    {
        var sessions = FrankfurtWithCloudPcs().Where(s => !s.IsCloudPc).ToList();

        var result = GetGeographicMetricsFunction.ComputeGeographicMetrics(sessions, new List<AppInstallSummary>(), "city");

        Assert.Empty(result.CloudPcLocations);
        Assert.Equal(0, result.CloudPcSessionsWithData);
        Assert.Single(result.Locations);
    }

    [Theory]
    [InlineData("1", 4)]
    [InlineData("true", 4)]
    [InlineData("0", 3)]
    [InlineData("False", 3)]
    [InlineData(null, 7)]
    [InlineData("", 7)]
    [InlineData("both", 7)]
    public void The_drilldown_keeps_one_side_when_asked(string? cloudPc, int expected)
    {
        var filtered = GetGeographicLocationSessionsFunction.FilterCloudPc(FrankfurtWithCloudPcs(), cloudPc);

        Assert.Equal(expected, filtered.Count);
    }

    [Fact]
    public void A_lean_drilldown_row_says_whether_it_is_a_cloud_pc()
    {
        var rows = GetGeographicLocationSessionsFunction.BuildRows(FrankfurtWithCloudPcs(), new List<AppInstallSummary>())
            .Select(GetGeographicLocationSessionsFunction.ToLeanRow)
            .ToList();

        Assert.Equal(4, rows.Count(r => r.IsCloudPc));
        Assert.Equal(3, rows.Count(r => !r.IsCloudPc));
    }
}
