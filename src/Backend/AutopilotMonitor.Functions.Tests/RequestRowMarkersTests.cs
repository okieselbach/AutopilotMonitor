using AutopilotMonitor.Functions.Middleware;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Shared.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The agent security gate stamps two dimensions onto the request row through
/// <c>FunctionContext.Items</c>: the tenant it proved (<c>ValidatedTenantId</c>) and the outcome of
/// the device-validation chain (<c>DeviceValidation</c>). These tests pin
///   - that a request which passes the gate carries both, and one rejected before the chain
///     carries neither (a rejected certificate must not attribute the row to the claimed tenant),
///   - that the middleware takes the proven tenant before the <c>X-Tenant-Id</c> header and never
///     takes the header on a route that does not validate it — register and config take the tenant
///     from body/query, so a client-sent header there is attacker-controlled,
///   - that a device call which reaches the certificate stage also carries the TLS version the
///     platform reports for it (<c>TlsVersion</c>), and nothing where the platform reports none.
/// </summary>
public class RequestRowMarkersTests
{
    private const string RegisterPath = "/api/agent/register-session";
    private const string ConfigPath = "/api/agent/config";
    private const string TelemetryPath = "/api/agent/telemetry";
    private const string OtherTenant = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

    // ---------------------------------------------------------------- validator stamps

    [Fact]
    public async Task ValidateRequest_PassingTheGate_StampsProvenTenantAndDeviceValidation()
    {
        var items = new Dictionary<object, object>();
        var validator = CertTenantBindingTests.BuildValidator(Mock.Of<ILogger>());
        var tenantId = CertTenantBindingTests.SampleCertTenantId.ToString();

        var result = await validator.ValidateRequestAsync(
            CertTenantBindingTests.BuildRequestWithCert(CertTenantBindingTests.SampleCertBase64(), items),
            tenantId);

        Assert.True(result.IsValid);
        Assert.Equal(tenantId, Assert.Contains(RequestRowMarkers.ValidatedTenantKey, items));
        // The harness runs the tenant without a device validator (AllowInsecureAgentRequests).
        Assert.Equal(RequestRowMarkers.DeviceValidation.None, Assert.Contains(RequestRowMarkers.DeviceValidationKey, items));
    }

    [Fact]
    public async Task ValidateRequest_CertificateOfAnotherTenant_StampsNeither()
    {
        var items = new Dictionary<object, object>();
        var validator = CertTenantBindingTests.BuildValidator(Mock.Of<ILogger>());

        var result = await validator.ValidateRequestAsync(
            CertTenantBindingTests.BuildRequestWithCert(CertTenantBindingTests.SampleCertBase64(), items),
            tenantId: OtherTenant);

        Assert.False(result.IsValid);
        // The row must not be attributed to the tenant the caller merely claimed …
        Assert.DoesNotContain(RequestRowMarkers.ValidatedTenantKey, items);
        // … and the device chain never ran, so there is no outcome to report.
        Assert.DoesNotContain(RequestRowMarkers.DeviceValidationKey, items);
        // The binding outcome itself still rides along (denominator for the cert-tenant telemetry).
        Assert.Equal(CertTenantBinding.Outcome.Mismatch, Assert.Contains(CertTenantBinding.RequestItemKey, items));
    }

    [Fact]
    public void DeviceValidationValue_IsTheValidatorName_AndNoneForUnknown()
    {
        Assert.Equal("None", RequestRowMarkers.DeviceValidationValue(ValidatorType.Unknown));
        foreach (var validator in Enum.GetValues<ValidatorType>().Where(v => v != ValidatorType.Unknown))
            Assert.Equal(validator.ToString(), RequestRowMarkers.DeviceValidationValue(validator));

        // The non-validator values must never collide with a validator name.
        var validatorNames = Enum.GetNames<ValidatorType>();
        Assert.DoesNotContain(RequestRowMarkers.DeviceValidation.None, validatorNames);
        Assert.DoesNotContain(RequestRowMarkers.DeviceValidation.Transient, validatorNames);
        Assert.DoesNotContain(RequestRowMarkers.DeviceValidation.Rejected, validatorNames);
        Assert.DoesNotContain(RequestRowMarkers.DeviceValidation.AccessLost, validatorNames);
    }

    // ---------------------------------------------------------------- middleware attribution

    [Fact]
    public void ResolveTenantId_PolicyTenantWins()
    {
        var items = new Dictionary<object, object> { [RequestRowMarkers.ValidatedTenantKey] = OtherTenant };
        Assert.Equal("policy-tenant", RequestTelemetryMiddleware.ResolveTenantId("policy-tenant", items, RegisterPath, OtherTenant));
    }

    [Theory]
    [InlineData(RegisterPath)]
    [InlineData(ConfigPath)]
    [InlineData(TelemetryPath)]
    public void ResolveTenantId_ProvenTenantBeatsTheHeaderOnEveryRoute(string path)
    {
        var proven = CertTenantBindingTests.SampleCertTenantId.ToString();
        var items = new Dictionary<object, object> { [RequestRowMarkers.ValidatedTenantKey] = proven };
        Assert.Equal(proven, RequestTelemetryMiddleware.ResolveTenantId(null, items, path, OtherTenant));
    }

    [Theory]
    [InlineData(RegisterPath)]
    [InlineData(ConfigPath)]
    [InlineData("/api/agent/upload-url")]
    [InlineData("/api/bootstrap/register-session")]
    [InlineData("/api/bootstrap/upload-url")]
    public void ResolveTenantId_HeaderIsIgnoredOnRoutesThatDoNotValidateIt(string path)
    {
        // Without a stamp from the validator (the request never passed the gate) a client-sent
        // header must not attribute the row to any tenant.
        Assert.Null(RequestTelemetryMiddleware.ResolveTenantId(null, new Dictionary<object, object>(), path, OtherTenant));
    }

    [Fact]
    public void ResolveTenantId_HeaderIsHonoredOnlyOnTrustedRoutes_AndOnlyAsGuid()
    {
        var none = new Dictionary<object, object>();
        Assert.Equal(OtherTenant, RequestTelemetryMiddleware.ResolveTenantId(null, none, TelemetryPath, OtherTenant));
        Assert.Equal(OtherTenant, RequestTelemetryMiddleware.ResolveTenantId(null, none, "/api/agent/distress", OtherTenant));
        Assert.Equal(OtherTenant, RequestTelemetryMiddleware.ResolveTenantId(null, none, "/api/bootstrap/telemetry", OtherTenant));
        Assert.Null(RequestTelemetryMiddleware.ResolveTenantId(null, none, TelemetryPath, "not-a-guid"));
        Assert.Null(RequestTelemetryMiddleware.ResolveTenantId(null, none, TelemetryPath, null));
    }

    // ---------------------------------------------------------------- TLS version

    [Theory]
    [InlineData("1.3", "1.3")]
    [InlineData(" 1.2 ", "1.2")]
    public void StampTlsVersion_TakesTheVersionTheRequestCarries(string header, string expected)
    {
        var items = new Dictionary<object, object>();

        RequestRowMarkers.StampTlsVersion(TlsRequest(items, requestHeader: header));

        Assert.Equal(expected, Assert.Contains(RequestRowMarkers.TlsVersionKey, items));
    }

    [Fact]
    public void StampTlsVersion_ReadsTheTriggerMetadataWhenTheRequestCarriesNoSuchHeader()
    {
        // The host drops the X-Forwarded-* family on its hop to the worker and hands the original
        // headers over as trigger metadata.
        var items = new Dictionary<object, object>();

        RequestRowMarkers.StampTlsVersion(TlsRequest(items, bindingHeadersJson: """{"x-forwarded-tlsversion":"1.3","Host":"example.invalid"}"""));

        Assert.Equal("1.3", Assert.Contains(RequestRowMarkers.TlsVersionKey, items));
    }

    [Theory]
    [InlineData(null)]                  // the platform reports nothing
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1.3, and far more")]   // longer than a version: stays off the row
    public void StampTlsVersion_StampsNothingWithoutAVersion(string? header)
    {
        var items = new Dictionary<object, object>();

        RequestRowMarkers.StampTlsVersion(TlsRequest(items, requestHeader: header));

        Assert.DoesNotContain(RequestRowMarkers.TlsVersionKey, items);
    }

    [Fact]
    public async Task ValidateRequest_ReachingTheCertificateStage_StampsTheTlsVersion()
    {
        var items = new Dictionary<object, object>();
        var validator = CertTenantBindingTests.BuildValidator(Mock.Of<ILogger>());
        var request = CertTenantBindingTests.BuildRequestWithCert(CertTenantBindingTests.SampleCertBase64(), items);
        request.Headers.Add(RequestRowMarkers.TlsVersionHeader, "1.3");

        // The certificate belongs to another tenant: the request is refused, the row still says
        // which TLS version it came over.
        var result = await validator.ValidateRequestAsync(request, tenantId: OtherTenant);

        Assert.False(result.IsValid);
        Assert.Equal("1.3", Assert.Contains(RequestRowMarkers.TlsVersionKey, items));
    }

    private static HttpRequestData TlsRequest(
        IDictionary<object, object> items, string? requestHeader = null, string? bindingHeadersJson = null)
    {
        var context = new Mock<FunctionContext>();
        context.SetupGet(c => c.Items).Returns(items);
        if (bindingHeadersJson != null)
        {
            var binding = new Mock<BindingContext>();
            binding.SetupGet(b => b.BindingData).Returns(new Dictionary<string, object?> { ["Headers"] = bindingHeadersJson });
            context.SetupGet(c => c.BindingContext).Returns(binding.Object);
        }

        var headers = new HttpHeadersCollection();
        if (requestHeader != null)
            headers.Add(RequestRowMarkers.TlsVersionHeader, requestHeader);

        var request = new Mock<HttpRequestData>(context.Object);
        request.SetupGet(r => r.Headers).Returns(headers);
        return request.Object;
    }
}
