using System.Net;
using System.Text.Json;
using AutopilotMonitor.Functions.Functions.Metrics;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary><c>GET global/metrics/tenant-device-endpoints</c>: the endpoint rows of every tenant in one answer.</summary>
public class GetTenantDeviceEndpointsFunctionTests
{
    private const string Tenant = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string OtherTenant = "7b7b46b3-41c3-4a3a-8b2c-7e0a2b3c4d5e";

    private static readonly DateTime SeenAt = new(2026, 12, 13, 5, 0, 0, DateTimeKind.Utc);

    private static async Task<(HttpStatusCode Status, JsonElement Body)> CallAsync(Mock<IMetricsRepository> repo)
    {
        var function = new GetTenantDeviceEndpointsFunction(NullLogger<GetTenantDeviceEndpointsFunction>.Instance, repo.Object);
        var (req, _) = EndpointHarness.Request(Tenant, path: "/api/global/metrics/tenant-device-endpoints");

        var response = await function.Run(req);

        response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(response.Body);
        return (response.StatusCode, doc.RootElement.Clone());
    }

    [Fact]
    public async Task The_route_answers_with_the_rows_of_every_tenant()
    {
        var repo = new Mock<IMetricsRepository>();
        repo.Setup(r => r.GetAllTenantDeviceEndpointsAsync()).ReturnsAsync(new List<TenantDeviceEndpointItem>
        {
            new() { TenantId = Tenant, Host = "devices.example.net", LastSeenAt = SeenAt, LastAgentVersion = "2.0.1600" },
            new()
            {
                TenantId = OtherTenant,
                Host = "fallback.example.net",
                LastSeenAt = SeenAt,
                LastFallbackAt = SeenAt,
                LastFallbackReason = "dns",
            },
        });

        var (status, body) = await CallAsync(repo);

        Assert.Equal(HttpStatusCode.OK, status);
        var endpoints = body.GetProperty("endpoints").EnumerateArray().ToList();
        Assert.Equal(
            new[] { (Tenant, "devices.example.net"), (OtherTenant, "fallback.example.net") },
            endpoints.Select(e => (e.GetProperty("tenantId").GetString()!, e.GetProperty("host").GetString()!)));
        Assert.Equal("2.0.1600", endpoints[0].GetProperty("lastAgentVersion").GetString());
        Assert.Equal("dns", endpoints[1].GetProperty("lastFallbackReason").GetString());
    }

    [Fact]
    public async Task A_failed_read_is_an_error_never_an_empty_list()
    {
        // An empty list would read as "no device ever reported".
        var repo = new Mock<IMetricsRepository>();
        repo.Setup(r => r.GetAllTenantDeviceEndpointsAsync()).ThrowsAsync(new InvalidOperationException("table down"));

        var (status, body) = await CallAsync(repo);

        Assert.Equal(HttpStatusCode.InternalServerError, status);
        Assert.False(body.TryGetProperty("endpoints", out _));
        Assert.DoesNotContain("table down", body.GetRawText());
    }
}
