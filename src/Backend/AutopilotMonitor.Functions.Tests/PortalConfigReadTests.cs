using System.Net;
using System.Text.Json;
using AutopilotMonitor.Functions.Functions.Config;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// <c>GET config/{tenantId}</c> is the baseline of the settings editor and of every read-modify-write
/// in the portal, <c>GET config/{tenantId}/feature-flags</c> decides its banners and gates. Both
/// answer with the tenant's row or with an error — never with the synthesized default the plain
/// cached read hands out when storage fails or the tenant has no row — and neither creates a row.
/// </summary>
public sealed class PortalConfigReadTests
{
    private const string TenantId = "11111111-1111-1111-1111-111111111111";

    private static (TenantConfigurationService Service, StoredTenantConfig Store) Service(TenantConfiguration? row)
    {
        var repo = new Mock<IConfigRepository>();
        var store = repo.BackWithRow(row);
        var service = new TenantConfigurationService(
            repo.Object, NullLogger<TenantConfigurationService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        return (service, store);
    }

    private static TenantConfiguration Row(string manufacturers)
    {
        var row = TenantConfiguration.CreateDefault(TenantId);
        row.ManufacturerWhitelist = manufacturers;
        return row;
    }

    /// <summary>For reads that end before the homing service, the enrollment counter or the admin switch is asked.</summary>
    private static GetTenantFeatureFlagsFunction Flags(TenantConfigurationService service)
        => new(NullLogger<GetTenantFeatureFlagsFunction>.Instance, service, appHomingService: null!, Mock.Of<IMetricsRepository>(),
            adminConfigService: null!);

    private static string? Manufacturers(Microsoft.Azure.Functions.Worker.Http.HttpResponseData response)
    {
        response.Body.Position = 0;
        using var doc = JsonDocument.Parse(response.Body);
        return doc.RootElement.GetProperty("manufacturerWhitelist").GetString();
    }

    [Fact]
    public async Task Config_answers_with_the_tenants_row()
    {
        var (service, _) = Service(Row("Dell*"));
        var (req, _) = EndpointHarness.Request(TenantId);

        var response = await new GetTenantConfigurationFunction(NullLogger<GetTenantConfigurationFunction>.Instance, service).Run(req, TenantId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Dell*", Manufacturers(response));
    }

    [Fact]
    public async Task Config_answers_a_storage_failure_with_an_error_not_with_defaults()
    {
        var (service, store) = Service(Row("Dell*"));
        store.ThrowOnRead = new InvalidOperationException("storage unavailable");
        var (req, _) = EndpointHarness.Request(TenantId);

        var response = await new GetTenantConfigurationFunction(NullLogger<GetTenantConfigurationFunction>.Instance, service).Run(req, TenantId);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
    }

    [Fact]
    public async Task Config_answers_a_tenant_without_a_row_with_not_found_and_creates_nothing()
    {
        var (service, store) = Service(null);
        var (req, _) = EndpointHarness.Request(TenantId);

        var response = await new GetTenantConfigurationFunction(NullLogger<GetTenantConfigurationFunction>.Instance, service).Run(req, TenantId);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Null(store.Row);
        Assert.Empty(store.Writes);
    }

    [Fact]
    public async Task Flags_answer_a_tenant_without_a_row_with_not_found_and_create_nothing()
    {
        var (service, store) = Service(null);
        var (req, _) = EndpointHarness.Request(TenantId);

        var response = await Flags(service).Run(req, TenantId);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Null(store.Row);
        Assert.Empty(store.Writes);
    }

    [Fact]
    public async Task Flags_answer_a_storage_failure_with_an_error_not_with_defaults()
    {
        var (service, store) = Service(Row("Dell*"));
        store.ThrowOnRead = new InvalidOperationException("storage unavailable");
        var (req, _) = EndpointHarness.Request(TenantId);

        var response = await Flags(service).Run(req, TenantId);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
    }
}
