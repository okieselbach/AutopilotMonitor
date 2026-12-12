using System;
using System.Linq;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The Portal API card names the address the caller used. Behind a custom domain
/// App Service still stamps the app's own default host name, which on its own read as a
/// second endpoint; it now follows as the Function App behind the address.
/// </summary>
public class HealthCheckServicePortalApiTests
{
    private const string AppHost = "contoso-api.azurewebsites.net";
    private static readonly Uri CustomDomainCall = new("https://api.contoso.example/api/health/detailed?x=1");

    [Fact]
    public void Details_BehindACustomDomain_NameTheAddressInUseFirstAndTheAppSecond()
    {
        var details = HealthCheckService.PortalApiDetails(CustomDomainCall, AppHost);

        Assert.NotNull(details);
        Assert.Equal(new[] { "API endpoint", "Function App" }, details!.Keys.ToArray());
        Assert.Equal("https://api.contoso.example", details["API endpoint"]);
        Assert.Equal("https://contoso-api.azurewebsites.net", details["Function App"]);
    }

    [Theory]
    [InlineData("https://contoso-api.azurewebsites.net/api/health/detailed", "contoso-api.azurewebsites.net")]
    [InlineData("https://contoso-api.azurewebsites.net/api/health/detailed", "Contoso-Api.AzureWebsites.net")]
    [InlineData("http://localhost:7071/api/health/detailed", "localhost:7071")]
    public void Details_OnTheAppsOwnName_AreOneRow(string requestUrl, string appHostName)
    {
        var uri = new Uri(requestUrl);

        var details = HealthCheckService.PortalApiDetails(uri, appHostName);

        Assert.NotNull(details);
        Assert.Equal(new[] { "API endpoint" }, details!.Keys.ToArray());
        Assert.Equal(uri.GetLeftPart(UriPartial.Authority), details["API endpoint"]);
    }

    [Fact]
    public void Details_OnAnotherPortOfTheSameHost_KeepBothRows()
    {
        var details = HealthCheckService.PortalApiDetails(
            new Uri("http://localhost:7072/api/health/detailed"), "localhost:7071");

        Assert.Equal("http://localhost:7072", details!["API endpoint"]);
        Assert.Equal("https://localhost:7071", details["Function App"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Details_WithoutAnAppName_AreTheAddressInUseAlone(string? appHostName)
    {
        var details = HealthCheckService.PortalApiDetails(CustomDomainCall, appHostName);

        Assert.NotNull(details);
        Assert.Equal(new[] { "API endpoint" }, details!.Keys.ToArray());
        Assert.Equal("https://api.contoso.example", details["API endpoint"]);
    }

    [Fact]
    public void Details_WithoutARequestUrl_FallBackToTheAppsOwnName()
    {
        var details = HealthCheckService.PortalApiDetails(null, AppHost);

        Assert.NotNull(details);
        Assert.Equal(new[] { "API endpoint" }, details!.Keys.ToArray());
        Assert.Equal("https://contoso-api.azurewebsites.net", details["API endpoint"]);
    }

    [Fact]
    public void Details_WithNothingKnown_AreAbsent()
        => Assert.Null(HealthCheckService.PortalApiDetails(null, null));

    [Fact]
    public async Task Check_WithoutEndpointUrls_CarriesNoAddress()
    {
        var check = await HealthCheckService.CheckPortalApiAsync(includeEndpointUrls: false, CustomDomainCall);

        Assert.Equal("Portal API", check.Name);
        Assert.Equal("healthy", check.Status);
        Assert.Null(check.Details);
    }

    [Fact]
    public async Task Check_WithEndpointUrls_NamesTheAddressTheCallerUsed()
    {
        var check = await HealthCheckService.CheckPortalApiAsync(includeEndpointUrls: true, CustomDomainCall);

        Assert.NotNull(check.Details);
        Assert.Equal("https://api.contoso.example", check.Details!["API endpoint"]);
    }
}
