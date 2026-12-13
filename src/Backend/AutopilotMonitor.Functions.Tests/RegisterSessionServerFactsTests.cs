using System.Reflection;
using AutopilotMonitor.Functions.Functions.Sessions;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Shared.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// A session records the address its device registered through. The backend reads it from the
/// request it answered, never from the agent's body: a device cannot report its own endpoint, just
/// as it cannot report its validator or its group tag.
/// </summary>
public class RegisterSessionServerFactsTests
{
    [Theory]
    [InlineData("https://devices.example.net/api/agent/register-session", "devices.example.net")]
    [InlineData("https://DEVICES.Example.NET/api/agent/register-session", "devices.example.net")]
    [InlineData("https://devices.example.net:8443/api/agent/register-session?tenantId=x", "devices.example.net")]
    [InlineData("https://app-main.azurewebsites.net/api/bootstrap/register-session", "app-main.azurewebsites.net")]
    [InlineData("http://localhost:7071/api/agent/register-session", "localhost")]
    public void The_endpoint_is_the_host_of_the_address_the_request_arrived_at(string requestUrl, string expected)
    {
        var facts = RegisterSessionFunction.BuildServerFacts(Request(new Uri(requestUrl)), new SecurityValidationResult());

        Assert.Equal(expected, facts.DeviceEndpoint);
    }

    [Fact]
    public void A_request_without_an_address_yields_no_endpoint()
    {
        var facts = RegisterSessionFunction.BuildServerFacts(Request(url: null), new SecurityValidationResult());

        Assert.Null(facts.DeviceEndpoint);
    }

    [Fact]
    public void The_validator_and_the_registration_it_read_travel_with_the_endpoint()
    {
        var registration = new AutopilotRegistration { DeviceId = "ap-1", GroupTag = "Kiosk" };
        var validation = new SecurityValidationResult
        {
            IsValid = true,
            ValidatedBy = ValidatorType.AutopilotV1,
            AutopilotRegistration = registration,
        };

        var facts = RegisterSessionFunction.BuildServerFacts(
            Request(new Uri("https://devices.example.net/api/agent/register-session")), validation);

        Assert.Equal(ValidatorType.AutopilotV1, facts.ValidatedBy);
        Assert.Same(registration, facts.AutopilotRegistration);
        Assert.Equal("devices.example.net", facts.DeviceEndpoint);
    }

    [Fact]
    public void The_agents_registration_body_has_no_field_for_the_endpoint()
    {
        // Every server fact stays out of the body the agent sends; a property with such a name
        // would be a second source for the stored column. The one name let through says why
        // the agent left its preferred address, never which address it reached.
        var suspects = typeof(SessionRegistration)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .Where(name => name != nameof(SessionRegistration.EndpointFallbackReason))
            .Where(name => name.Contains("Endpoint", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Host", StringComparison.OrdinalIgnoreCase)
                || name.Contains("ApiBaseUrl", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.Empty(suspects);
        Assert.NotNull(typeof(SessionServerFacts).GetProperty(nameof(SessionServerFacts.DeviceEndpoint)));
    }

    internal static HttpRequestData Request(Uri? url)
    {
        var context = new Mock<FunctionContext>();
        context.SetupGet(c => c.Items).Returns(new Dictionary<object, object>());
        var request = new Mock<HttpRequestData>(context.Object);
        request.SetupGet(r => r.Headers).Returns(new HttpHeadersCollection());
        request.SetupGet(r => r.Url).Returns(url!);
        return request.Object;
    }
}
