using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Functions.Infrastructure;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Tests.Caching;
using AutopilotMonitor.Shared.DataAccess;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The Telemetry Ingest card: <see cref="HealthCheckService.CheckTelemetryIngestAsync"/> probes the
/// two addresses devices report to, neither of which is the app that answers the portal. Driven
/// through a scripted HTTP handler; only an answer that echoes the correlation id is the backend's.
/// </summary>
public class HealthCheckServiceTelemetryIngestTests
{
    // Literals on purpose: what the card asks and says is pinned here, not read from the code under test.
    private const string DeviceHost = "agent.autopilotmonitor.com";
    private const string LegacyHost = "autopilotmonitor-api-eu.azurewebsites.net";
    private const string DeviceRow = "Device endpoint";
    private const string LegacyRow = "Legacy device host";
    // The app behind the legacy device host also runs the backend's jobs: its build is not named after the row.
    private const string LegacyApp = "Background Jobs";
    private const string LegacyAppNote = "Runs the timers and queue triggers. Still serves the legacy device host until that is retired.";
    private const string NoAnswer = "did not answer within 10s";

    private const string HealthBody =
        "{\"status\":\"healthy\",\"service\":\"Autopilot Monitor API\",\"timestamp\":\"2026-12-12T13:46:16Z\","
        + "\"version\":\"1.5.1369\",\"commitHash\":\"f855546\",\"buildUtc\":\"2026-12-12T13:42:18Z\"}";

    private sealed class Rig
    {
        public ScriptedProbeHandler Http { get; } = new();
        public RecordingHttpClientFactory Factory { get; }
        public CapturingLogger<HealthCheckService> Logger { get; } = new();
        public HealthCheckService Service { get; }

        public Rig()
        {
            Factory = new RecordingHttpClientFactory(Http);
            Service = HealthProbeFixture.BuildService(Factory, logger: Logger);
        }

        /// <summary>Both addresses answer as the backend, with a health body.</summary>
        public Rig BothReachable()
        {
            Http.Backend(DeviceHost, HttpStatusCode.OK, HealthBody).Backend(LegacyHost, HttpStatusCode.OK, HealthBody);
            return this;
        }

        /// <summary>One address in one of the three states the card tells apart.</summary>
        public Rig Script(string host, string state)
        {
            _ = state switch
            {
                "ok" => Http.Backend(host, HttpStatusCode.OK, HealthBody),
                // What the budget of the probe turns into, without the wait.
                "slow" => Http.Fails(host, new TaskCanceledException("the budget ran out")),
                "down" => Http.Backend(host, HttpStatusCode.ServiceUnavailable),
                _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
            };
            return this;
        }
    }

    // ── what is asked ───────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Both_addresses_are_asked_at_their_health_route_through_the_client_with_the_certificate()
    {
        var rig = new Rig().BothReachable();

        await rig.Service.CheckTelemetryIngestAsync();

        Assert.Equal(
            new[] { $"https://{DeviceHost}/api/health", $"https://{LegacyHost}/api/health" },
            rig.Http.Requests.Select(r => r.Url).OrderBy(url => url, StringComparer.Ordinal));
        // The address for devices takes no request without a client certificate: the client of
        // this name is the one whose handler presents one.
        Assert.Equal(new[] { "device-api-availability", "device-api-availability" }, rig.Factory.Names);
        Assert.All(rig.Http.Requests, r => Assert.False(string.IsNullOrEmpty(r.CorrelationId)));
    }

    [Fact]
    public async Task Both_addresses_are_asked_at_once()
    {
        // One after the other would double the wait of the caller when both addresses are down.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rig = new Rig();
        rig.Http.Holds(DeviceHost, release.Task).Holds(LegacyHost, release.Task);

        var run = rig.Service.CheckTelemetryIngestAsync();
        // No answer is out yet: the second request is there only when nobody waited for the first.
        var bothInFlight = SpinWait.SpinUntil(() => rig.Http.Requests.Count == 2, TimeSpan.FromSeconds(5));
        release.SetResult();
        await run;

        Assert.True(bothInFlight);
    }

    // ── the card ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Two_reachable_addresses_are_healthy_with_one_row_each_and_no_host_name()
    {
        var probe = await new Rig().BothReachable().Service.CheckTelemetryIngestAsync();

        Assert.Equal("Telemetry Ingest", probe.Check.Name);
        Assert.Equal("Device endpoint availability", probe.Check.Description);
        Assert.Equal("healthy", probe.Check.Status);
        Assert.Equal("Device endpoints reachable", probe.Check.Message);
        Assert.Equal(new[] { DeviceRow, LegacyRow }, probe.Check.Details!.Keys);
        Assert.All(probe.Check.Details.Values, row => Assert.Matches(@"^reachable \(\d+ms\)$", Assert.IsType<string>(row)));
    }

    [Theory]
    [InlineData("ok", "ok", "healthy", "Device endpoints reachable")]
    // A device that cannot use its endpoint falls back to the legacy device host: nothing is lost.
    [InlineData("slow", "ok", "warning", DeviceRow + " " + NoAnswer)]
    [InlineData("down", "ok", "warning", DeviceRow + " returned 503")]
    // Behind the legacy device host there is nothing.
    [InlineData("ok", "slow", "warning", LegacyRow + " " + NoAnswer)]
    [InlineData("ok", "down", "unhealthy", LegacyRow + " returned 503")]
    // Two slow samples prove an outage no more than one does.
    [InlineData("slow", "slow", "warning", "Device endpoints " + NoAnswer)]
    [InlineData("down", "slow", "unhealthy", "Device endpoints not reachable")]
    [InlineData("slow", "down", "unhealthy", "Device endpoints not reachable")]
    [InlineData("down", "down", "unhealthy", "Device endpoints not reachable")]
    public async Task The_status_follows_both_addresses_and_the_message_names_the_one_that_fails(
        string device, string legacy, string expectedStatus, string expectedMessage)
    {
        var rig = new Rig().Script(DeviceHost, device).Script(LegacyHost, legacy);

        var probe = await rig.Service.CheckTelemetryIngestAsync();

        Assert.Equal(expectedStatus, probe.Check.Status);
        Assert.Equal(expectedMessage, probe.Check.Message);
    }

    [Theory]
    [InlineData("status of the backend", "returned 500")]
    [InlineData("refused by the platform", "returned 403")]
    [InlineData("a redirect", "returned 301")]
    [InlineData("a page of somebody else", "answered, but not from the backend")]
    [InlineData("the echo of another request", "answered, but not from the backend")]
    [InlineData("a rate limit that is not the backend's", "returned 429")]
    [InlineData("no connection", "unreachable (connection failed)")]
    [InlineData("an error of the probe", "probe failed")]
    public async Task A_failing_address_is_unhealthy_on_its_own_and_its_row_says_how(string answer, string expectedRow)
    {
        // At the legacy device host the card takes the status of the address as it is.
        var rig = new Rig().Script(DeviceHost, "ok");
        _ = answer switch
        {
            "status of the backend" => rig.Http.Backend(LegacyHost, HttpStatusCode.InternalServerError),
            "refused by the platform" => rig.Http.Platform(LegacyHost, HttpStatusCode.Forbidden),
            "a redirect" => rig.Http.Platform(LegacyHost, HttpStatusCode.MovedPermanently),
            "a page of somebody else" => rig.Http.Platform(LegacyHost, HttpStatusCode.OK),
            "the echo of another request" => rig.Http.ForeignEcho(LegacyHost, HttpStatusCode.OK),
            "a rate limit that is not the backend's" => rig.Http.Platform(LegacyHost, HttpStatusCode.TooManyRequests),
            "no connection" => rig.Http.Fails(LegacyHost, new HttpRequestException(HttpRequestError.NameResolutionError, "no such host")),
            "an error of the probe" => rig.Http.Fails(LegacyHost, new InvalidOperationException("went wrong")),
            _ => throw new ArgumentOutOfRangeException(nameof(answer), answer, null),
        };

        var probe = await rig.Service.CheckTelemetryIngestAsync();

        Assert.Equal("unhealthy", probe.Check.Status);
        Assert.Equal(expectedRow, probe.Check.Details![LegacyRow]);
        Assert.Equal($"{LegacyRow} {expectedRow}", probe.Check.Message);
        Assert.Matches(@"^reachable \(\d+ms\)$", Assert.IsType<string>(probe.Check.Details[DeviceRow]));
    }

    [Fact]
    public async Task The_rate_limit_refusal_of_the_backend_counts_as_reachable()
    {
        // The anonymous health route answers 429 per client address: the host is up.
        var rig = new Rig().Script(DeviceHost, "ok");
        rig.Http.Backend(LegacyHost, HttpStatusCode.TooManyRequests, HealthBody);

        var probe = await rig.Service.CheckTelemetryIngestAsync();

        Assert.Equal("healthy", probe.Check.Status);
        Assert.Matches(@"^reachable \(\d+ms\)$", Assert.IsType<string>(probe.Check.Details![LegacyRow]));
        // A refusal is no health body, whatever it carries.
        Assert.Equal(new[] { DeviceRow }, probe.Builds.Select(b => b.Endpoint));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rows_and_message_never_name_a_host_or_carry_the_text_of_an_exception(bool bothFail)
    {
        var rig = new Rig();
        rig.Http.Fails(DeviceHost, new HttpRequestException(HttpRequestError.SecureConnectionError, "handshake with device.example.test failed"));
        if (bothFail)
            rig.Http.Fails(LegacyHost, new InvalidOperationException("device.example.test went wrong"));
        else
            rig.Script(LegacyHost, "ok");

        var probe = await rig.Service.CheckTelemetryIngestAsync();

        var texts = probe.Check.Details!.Values.Select(v => Assert.IsType<string>(v)).Append(probe.Check.Message).ToList();
        Assert.All(texts, text =>
        {
            Assert.DoesNotContain("example.test", text);
            Assert.DoesNotContain("autopilotmonitor", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("http", text, StringComparison.OrdinalIgnoreCase);
        });
        Assert.Equal(new[] { DeviceRow, LegacyRow }, probe.Check.Details.Keys);
    }

    [Theory]
    [InlineData("ok", "ok")]
    [InlineData("down", "slow")]
    public async Task Global_admins_also_get_the_address_behind_each_row(string device, string legacy)
    {
        var rig = new Rig().Script(DeviceHost, device).Script(LegacyHost, legacy);

        var probe = await rig.Service.CheckTelemetryIngestAsync(includeEndpointUrls: true);

        Assert.Equal(
            new[] { DeviceRow, "Device endpoint URL", LegacyRow, "Legacy device host URL" },
            probe.Check.Details!.Keys);
        Assert.Equal($"https://{DeviceHost}", probe.Check.Details["Device endpoint URL"]);
        Assert.Equal($"https://{LegacyHost}", probe.Check.Details["Legacy device host URL"]);
    }

    [Theory]
    [InlineData(12, false)]
    [InlineData(1500, false)]
    [InlineData(1501, true)]
    [InlineData(4200, true)]
    public void A_reachable_row_marks_only_answers_above_the_warm_threshold_as_a_cold_start(long elapsedMs, bool expectColdStart)
    {
        var row = HealthCheckService.DeviceEndpointReachableRow(elapsedMs);

        Assert.StartsWith("reachable", row);
        Assert.Contains($"{elapsedMs}ms", row);
        Assert.Equal(expectColdStart, row.Contains("cold start"));
    }

    // ── the builds ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Each_address_that_sent_a_health_body_names_its_build_under_the_name_of_its_app()
    {
        const string otherBody = "{\"status\":\"healthy\",\"version\":\"1.5.1371\"}";
        var rig = new Rig();
        rig.Http.Backend(DeviceHost, HttpStatusCode.OK, otherBody).Backend(LegacyHost, HttpStatusCode.OK, HealthBody);

        var probe = await rig.Service.CheckTelemetryIngestAsync();

        Assert.Equal(new[] { DeviceRow, LegacyApp }, probe.Builds.Select(b => b.Endpoint));
        // The wire values a caller picks an entry by, whatever the rows and apps are called.
        Assert.Equal(new[] { "device", "legacy" }, probe.Builds.Select(b => b.Key));
        Assert.Equal(new[] { null, LegacyAppNote }, probe.Builds.Select(b => b.Note));
        var device = probe.Builds[0];
        Assert.Equal("1.5.1371", device.Version);
        // A body without the two fields leaves them out instead of sending an empty commit or the year 1.
        Assert.Null(device.CommitHash);
        Assert.Null(device.BuildUtc);
        var legacy = probe.Builds[1];
        Assert.Equal("1.5.1369", legacy.Version);
        Assert.Equal("f855546", legacy.CommitHash);
        Assert.Equal(new DateTime(2026, 12, 12, 13, 42, 18, DateTimeKind.Utc), legacy.BuildUtc!.Value.ToUniversalTime());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"status\":\"healthy\"}")]
    public async Task A_reachable_address_without_a_usable_body_stays_healthy_and_names_no_build(string? body)
    {
        var rig = new Rig().Script(LegacyHost, "ok");
        rig.Http.Backend(DeviceHost, HttpStatusCode.OK, body);

        var probe = await rig.Service.CheckTelemetryIngestAsync();

        Assert.Equal("healthy", probe.Check.Status);
        Assert.Equal(new[] { LegacyApp }, probe.Builds.Select(b => b.Endpoint));
    }

    [Fact]
    public async Task A_health_body_that_did_not_come_from_the_backend_names_no_build()
    {
        var rig = new Rig().Script(LegacyHost, "ok");
        rig.Http.Platform(DeviceHost, HttpStatusCode.OK, HealthBody);

        var probe = await rig.Service.CheckTelemetryIngestAsync();

        Assert.Equal("answered, but not from the backend", probe.Check.Details![DeviceRow]);
        Assert.Equal(new[] { LegacyApp }, probe.Builds.Select(b => b.Endpoint));
    }

    [Fact]
    public async Task No_address_with_a_build_gives_an_empty_list()
    {
        var probe = await new Rig().Script(DeviceHost, "down").Script(LegacyHost, "slow").Service.CheckTelemetryIngestAsync();

        Assert.Empty(probe.Builds);
    }

    // ── the route ───────────────────────────────────────────────────────────────────────────

    private static async Task<JsonElement> CallRouteAsync(Rig rig, bool globalAdmin)
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        var admins = new Mock<GlobalAdminService>(
            Mock.Of<IAdminRepository>(), new StubAdminIdentityBindingService(), cache, NullLogger<GlobalAdminService>.Instance) { CallBase = false };
        admins.Setup(a => a.IsGlobalAdminAsync(It.IsAny<AdminIdentity?>())).ReturnsAsync(globalAdmin);
        var function = new HealthCheckFunction(
            NullLogger<HealthCheckFunction>.Instance, rig.Service, cache,
            new BackendBuildInfo("0.0.0", "0000000", DateTime.UnixEpoch), admins.Object);
        var (req, context) = EndpointHarness.Request("11111111-1111-1111-1111-111111111111", path: "/api/health/ingest");

        var response = await function.GetIngestHealthCheck(req, context);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(response.Body);
        return doc.RootElement.Clone();
    }

    [Theory]
    [InlineData(false, new[] { DeviceRow, LegacyRow })]
    [InlineData(true, new[] { DeviceRow, "Device endpoint URL", LegacyRow, "Legacy device host URL" })]
    public async Task The_route_names_the_addresses_to_global_admins_only(bool globalAdmin, string[] expectedRows)
    {
        var body = await CallRouteAsync(new Rig().BothReachable(), globalAdmin);

        Assert.Equal(expectedRows, body.GetProperty("check").GetProperty("details").EnumerateObject().Select(row => row.Name));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_route_answers_with_the_card_and_the_build_of_each_address_for_every_caller(bool globalAdmin)
    {
        var body = await CallRouteAsync(new Rig().BothReachable(), globalAdmin);

        Assert.Equal(new[] { "timestamp", "check", "builds" }, body.EnumerateObject().Select(member => member.Name));
        var check = body.GetProperty("check");
        Assert.Equal("Telemetry Ingest", check.GetProperty("name").GetString());
        Assert.Equal("healthy", check.GetProperty("status").GetString());
        Assert.Equal("Device endpoints reachable", check.GetProperty("message").GetString());
        Assert.Equal(
            new[] { (DeviceRow, "1.5.1369", "f855546"), (LegacyApp, "1.5.1369", "f855546") },
            body.GetProperty("builds").EnumerateArray().Select(build => (
                build.GetProperty("endpoint").GetString()!,
                build.GetProperty("version").GetString()!,
                build.GetProperty("commitHash").GetString()!)));
    }

    // ── the log ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Two_reachable_addresses_log_nothing()
    {
        var rig = new Rig().BothReachable();

        await rig.Service.CheckTelemetryIngestAsync();

        Assert.Empty(rig.Logger.Entries);
    }

    [Fact]
    public async Task Each_failing_address_logs_one_warning_with_its_host_and_what_it_answered()
    {
        var rig = new Rig().Script(LegacyHost, "slow");
        rig.Http.Platform(DeviceHost, HttpStatusCode.Forbidden);

        await rig.Service.CheckTelemetryIngestAsync();

        Assert.Equal(
            new[]
            {
                $"Device API health probe: {DeviceHost}: HTTP 403, not from the backend",
                $"Device API health probe: {LegacyHost}: no answer in time",
            },
            rig.Logger.Warnings.OrderBy(line => line, StringComparer.Ordinal));
        Assert.All(rig.Logger.Entries, entry => Assert.Equal(LogLevel.Warning, entry.Level));
    }

    [Fact]
    public async Task An_error_of_the_probe_is_logged_as_an_error_that_names_the_row()
    {
        var rig = new Rig().Script(DeviceHost, "ok");
        rig.Http.Fails(LegacyHost, new InvalidOperationException("went wrong"));

        await rig.Service.CheckTelemetryIngestAsync();

        var entry = Assert.Single(rig.Logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Equal($"Device API health probe failed ({LegacyRow})", entry.Message);
    }
}
