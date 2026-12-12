using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Tests.GraphResolution;
using AutopilotMonitor.Shared;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The Telemetry Ingest card: <see cref="HealthCheckService.CheckTelemetryIngestAsync"/> probes
/// the device API, which since the backend runs as two apps is not the app that answers the
/// portal. Driven through a stubbed HTTP handler.
/// </summary>
public class HealthCheckServiceTelemetryIngestTests
{
    private const string HealthBody =
        "{\"status\":\"healthy\",\"service\":\"Autopilot Monitor API\",\"timestamp\":\"2026-12-12T13:46:16Z\","
        + "\"version\":\"1.5.1369\",\"commitHash\":\"f855546\",\"buildUtc\":\"2026-12-12T13:42:18Z\"}";

    [Fact]
    public async Task Check_ProbesTheHealthRouteOfTheAddressDevicesUse()
    {
        var handler = new StubHttpMessageHandler().When("/api/health", HttpStatusCode.OK, HealthBody);
        var svc = HealthProbeFixture.BuildService(new StubHttpClientFactory(handler));

        await svc.CheckTelemetryIngestAsync();

        // The agent's default address, not the app that runs this code.
        Assert.Equal(new[] { $"{Constants.ApiBaseUrl}/api/health" }, handler.Requests);
    }

    [Fact]
    public async Task Check_HealthyAnswer_ReportsHealthyAndTheBuildTheDeviceApiReported()
    {
        var probe = await Probe(HttpStatusCode.OK, HealthBody);

        Assert.Equal("Telemetry Ingest", probe.Check.Name);
        Assert.Equal("healthy", probe.Check.Status);
        Assert.Contains("reachable", probe.Check.Message);
        Assert.Null(probe.Check.Details);
        Assert.Equal("1.5.1369", probe.Build!.Version);
        Assert.Equal("f855546", probe.Build.CommitHash);
        Assert.Equal(new DateTime(2026, 12, 12, 13, 42, 18, DateTimeKind.Utc), probe.Build.BuildUtc.ToUniversalTime());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"status\":\"healthy\"}")]
    public async Task Check_HealthyAnswerWithoutAUsableBody_StaysHealthyWithoutABuild(string body)
    {
        var probe = await Probe(HttpStatusCode.OK, body);

        Assert.Equal("healthy", probe.Check.Status);
        Assert.Null(probe.Build);
    }

    [Fact]
    public async Task Check_WithEndpointUrl_NamesTheProbedAddress_AlsoWhenUnhealthy()
    {
        var healthy = await Probe(HttpStatusCode.OK, HealthBody, includeEndpointUrl: true);
        var unhealthy = await Probe(HttpStatusCode.ServiceUnavailable, "", includeEndpointUrl: true);

        Assert.Equal(Constants.ApiBaseUrl, healthy.Check.Details!["API endpoint"]);
        Assert.Equal(Constants.ApiBaseUrl, unhealthy.Check.Details!["API endpoint"]);
    }

    [Fact]
    public async Task Check_NonSuccessStatus_ReportsUnhealthyWithoutLeakingTheAddress()
    {
        var probe = await Probe(HttpStatusCode.ServiceUnavailable, "");

        Assert.Equal("unhealthy", probe.Check.Status);
        Assert.Contains("503", probe.Check.Message);
        Assert.DoesNotContain("http", probe.Check.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(probe.Build);
    }

    [Fact]
    public async Task Check_RateLimitedProbe_CountsAsReachable()
    {
        // The anonymous health route answers 429 per client address: the host is up.
        var probe = await Probe(HttpStatusCode.TooManyRequests, "");

        Assert.Equal("healthy", probe.Check.Status);
        Assert.Contains("reachable", probe.Check.Message);
        Assert.Null(probe.Build);
    }

    [Fact]
    public async Task Check_NoAnswerInsideTheBudget_IsAWarningThatNamesTheBudget()
    {
        var svc = HealthProbeFixture.BuildService(
            new ThrowingHttpClientFactory(new TaskCanceledException("timeout")));

        var probe = await svc.CheckTelemetryIngestAsync();

        // One slow sample cannot tell a cold start that ran long from an outage.
        Assert.Equal("warning", probe.Check.Status);
        Assert.Contains($"{HealthCheckService.TelemetryIngestProbeTimeoutSeconds}s", probe.Check.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Check_FailedProbe_IsUnhealthyAndKeepsTheExceptionTextOut(bool connectionFailure)
    {
        const string secret = "no such host device.example.test";
        Exception ex = connectionFailure ? new HttpRequestException(secret) : new InvalidOperationException(secret);
        var svc = HealthProbeFixture.BuildService(new ThrowingHttpClientFactory(ex));

        var probe = await svc.CheckTelemetryIngestAsync();

        Assert.Equal("unhealthy", probe.Check.Status);
        Assert.DoesNotContain("device.example.test", probe.Check.Message);
        Assert.DoesNotContain("http", probe.Check.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(12, false)]
    [InlineData(1500, false)]
    [InlineData(1501, true)]
    [InlineData(4200, true)]
    public void IngestReachableMessage_marksOnlyAnswersAboveTheWarmThresholdAsColdStart(long elapsedMs, bool expectColdStart)
    {
        var message = HealthCheckService.IngestReachableMessage(elapsedMs);

        Assert.Contains("reachable", message);
        Assert.Contains($"{elapsedMs}ms", message);
        Assert.Equal(expectColdStart, message.Contains("cold start"));
    }

    private static Task<TelemetryIngestProbe> Probe(HttpStatusCode status, string body, bool includeEndpointUrl = false)
    {
        var handler = new StubHttpMessageHandler().When("/api/health", status, body);
        return HealthProbeFixture.BuildService(new StubHttpClientFactory(handler))
            .CheckTelemetryIngestAsync(includeEndpointUrl);
    }
}
