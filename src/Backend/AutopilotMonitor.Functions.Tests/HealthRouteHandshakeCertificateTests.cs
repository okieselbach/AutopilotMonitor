using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Functions.Infrastructure;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Tests.Caching;
using AutopilotMonitor.Shared.DataAccess;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The health route names the certificate the platform handed it, at the app for devices only, and
/// reads it where device validation reads it. The availability probe compares what is named here
/// (<see cref="DeviceApiAvailabilityProbeTests"/>).
/// </summary>
public class HealthRouteHandshakeCertificateTests
{
    // Literals on purpose: the header of the platform and the one the probe reads are pinned here.
    private const string PlatformHeader = "X-ARR-ClientCert";
    private const string NamedHeader = "X-Client-Cert-Sha256";

    private static readonly byte[] Certificate = SelfSigned("CN=some-caller");

    private static byte[] SelfSigned(string subject)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        return certificate.RawData;
    }

    // The thumbprint as a tool outside the backend would compute it: the hash of the bytes.
    private static string Sha256Of(byte[] der) => Convert.ToHexString(SHA256.HashData(der));

    /// <summary>
    /// Calls the health route of an app of the given role with the header the platform would set.
    /// Shared with the probe tests, which put the real route behind the probe.
    /// </summary>
    internal static async Task<HttpResponseData> CallAsync(
        BackendRole role, string? handed, ILogger<HealthCheckFunction>? logger = null)
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        var admins = new Mock<GlobalAdminService>(
            Mock.Of<IAdminRepository>(), new StubAdminIdentityBindingService(), cache, NullLogger<GlobalAdminService>.Instance) { CallBase = false };
        var function = new HealthCheckFunction(
            logger ?? NullLogger<HealthCheckFunction>.Instance,
            HealthProbeFixture.BuildService(new RecordingHttpClientFactory(new ScriptedProbeHandler())),
            cache,
            new BackendBuildInfo("0.0.0", "0000000", DateTime.UnixEpoch),
            admins.Object)
        {
            Role = role,
        };
        var headers = new Dictionary<string, string>();
        if (handed != null)
            headers[PlatformHeader] = handed;
        var (req, _) = EndpointHarness.Request("11111111-1111-1111-1111-111111111111", headers: headers, path: "/api/health");

        return await function.Run(req);
    }

    private static string? Named(HttpResponseData response)
        => response.Headers.TryGetValues(NamedHeader, out var values) ? values.Single() : null;

    private static IEnumerable<string> Warnings(CapturingLogger<HealthCheckFunction> logger) => logger.Warnings;

    // ── the app for devices ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_app_for_devices_names_the_certificate_it_was_handed()
    {
        var logger = new CapturingLogger<HealthCheckFunction>();

        var response = await CallAsync(BackendRole.Device, Convert.ToBase64String(Certificate), logger);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Sha256Of(Certificate), Named(response));
        Assert.Equal("healthy", EndpointHarness.Text(response, "status"));
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task A_url_encoded_value_names_the_same_certificate()
    {
        // The platform may URL-encode the value; Base64 of a certificate holds '+', '/' and '='.
        var encoded = Uri.EscapeDataString(Convert.ToBase64String(Certificate));
        Assert.Contains('%', encoded);

        var response = await CallAsync(BackendRole.Device, encoded);

        Assert.Equal(Sha256Of(Certificate), Named(response));
    }

    [Fact]
    public async Task Handed_no_certificate_the_app_for_devices_names_none_and_says_so()
    {
        var logger = new CapturingLogger<HealthCheckFunction>();

        var response = await CallAsync(BackendRole.Device, handed: null, logger);

        // The route still answers: the probe that keeps a process of this app up asks it.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("healthy", EndpointHarness.Text(response, "status"));
        Assert.Null(Named(response));
        Assert.Equal(new[] { "Handshake certificate: the platform handed this request no client certificate" }, Warnings(logger));
    }

    [Theory]
    [InlineData("not-base64!!!")]
    // Base64 of bytes that are no certificate.
    [InlineData("AQIDBAUGBwgJCgsMDQ4PEA==")]
    public async Task A_value_that_is_no_certificate_names_none_and_says_so(string handed)
    {
        var logger = new CapturingLogger<HealthCheckFunction>();

        var response = await CallAsync(BackendRole.Device, handed, logger);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("healthy", EndpointHarness.Text(response, "status"));
        Assert.Null(Named(response));
        Assert.Equal(new[] { "Handshake certificate: the value the platform handed over is no certificate" }, Warnings(logger));
    }

    [Fact]
    public async Task A_value_longer_than_validation_reads_is_not_read_here_either()
    {
        var logger = new CapturingLogger<HealthCheckFunction>();
        var tooLarge = new string('A', CertificateValidator.MaxCertHeaderLength + 1);

        var response = await CallAsync(BackendRole.Device, tooLarge, logger);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(Named(response));
        Assert.Equal(
            new[] { "Handshake certificate: the value the platform handed over is too large to read (16385 > 16384)" },
            Warnings(logger));
    }

    [Fact]
    public async Task A_value_of_exactly_the_length_validation_reads_is_read()
    {
        var logger = new CapturingLogger<HealthCheckFunction>();
        // No certificate, but of the longest length that is read: it gets as far as the decode.
        var longest = new string('A', CertificateValidator.MaxCertHeaderLength);

        await CallAsync(BackendRole.Device, longest, logger);

        Assert.Equal(new[] { "Handshake certificate: the value the platform handed over is no certificate" }, Warnings(logger));
    }

    // ── every other app ─────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(BackendRole.All)]
    [InlineData(BackendRole.Portal)]
    [InlineData(BackendRole.Standalone)]
    public async Task An_app_that_serves_routes_without_a_certificate_names_none_and_reads_no_value(BackendRole role)
    {
        // Its health route takes callers without a certificate, so a value here is the caller's.
        foreach (var handed in new[] { Convert.ToBase64String(Certificate), "not-base64!!!", null })
        {
            var logger = new CapturingLogger<HealthCheckFunction>();

            var response = await CallAsync(role, handed, logger);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Null(Named(response));
            Assert.Empty(logger.Entries);
        }
    }

    [Fact]
    public void Every_role_has_its_answer()
    {
        // A new role has to be placed above: named here, or with the apps that name nothing.
        Assert.Equal(
            new[] { BackendRole.All, BackendRole.Portal, BackendRole.Device, BackendRole.Standalone },
            Enum.GetValues<BackendRole>());
    }

    [Fact]
    public void The_route_takes_the_role_of_the_process()
    {
        var src = File.ReadAllText(TestRepository.Path(
            "src", "Backend", "AutopilotMonitor.Functions", "Functions", "Infrastructure", "HealthCheckFunction.cs"));

        // In the tests the process has no role, so only the source tells this default from "all".
        Assert.Contains("internal BackendRole Role { get; init; } = BackendRoleSetting.Current;", src, StringComparison.Ordinal);
    }

    // ── one reader for validation and the health route ──────────────────────────────────────

    [Fact]
    public void The_reader_takes_the_platform_s_header_and_only_its_first_value()
    {
        var (req, _) = EndpointHarness.Request("11111111-1111-1111-1111-111111111111");
        req.Headers.Add(PlatformHeader, new[] { "first", "second" });

        Assert.Equal("first", HandshakeCertificate.HeaderValue(req));
    }

    [Fact]
    public void A_request_without_the_header_has_no_value()
    {
        var (req, _) = EndpointHarness.Request(
            "11111111-1111-1111-1111-111111111111",
            headers: new Dictionary<string, string> { ["X-Client-Cert"] = "elsewhere", ["X-Forwarded-Client-Cert"] = "elsewhere" });

        Assert.Null(HandshakeCertificate.HeaderValue(req));
    }

    [Fact]
    public void Device_validation_and_the_health_route_read_the_certificate_in_the_same_place()
    {
        string Source(params string[] path) => File.ReadAllText(TestRepository.Path(
            new[] { "src", "Backend", "AutopilotMonitor.Functions" }.Concat(path).ToArray()));

        // What the probe proves about the health route holds for validation only while both read
        // the certificate here: the header by its name nowhere else, and one decode.
        Assert.Contains("HandshakeCertificate.HeaderValue(req)", Source("Security", "SecurityValidator.cs"), StringComparison.Ordinal);
        Assert.Contains("HandshakeCertificate.Decode(certificateBase64)", Source("Security", "CertificateValidator.cs"), StringComparison.Ordinal);
        var root = TestRepository.Path("src", "Backend", "AutopilotMonitor.Functions");
        var readers = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(file => File.ReadAllText(file).Contains($"\"{PlatformHeader}\"", StringComparison.Ordinal))
            .Select(file => Path.GetFileName(file));
        Assert.Equal(new[] { "HandshakeCertificate.cs" }, readers);
    }

    [Fact]
    public void Validation_takes_a_url_encoded_value_as_the_health_route_does()
    {
        using var forValidation = X509CertificateLoader.LoadCertificate(Certificate);
        var plain = Convert.ToBase64String(Certificate);

        using var fromPlain = HandshakeCertificate.Decode(plain);
        using var fromEncoded = HandshakeCertificate.Decode(Uri.EscapeDataString(plain));

        Assert.Equal(forValidation.RawData, fromPlain.RawData);
        Assert.Equal(forValidation.RawData, fromEncoded.RawData);
        // Both rejections name the same certificate: validation got as far as the chain for each.
        var plainResult = CertificateValidator.ValidateCertificate(plain);
        var encodedResult = CertificateValidator.ValidateCertificate(Uri.EscapeDataString(plain));
        Assert.False(plainResult.IsValid);
        Assert.Equal(forValidation.Thumbprint, plainResult.Thumbprint);
        Assert.Equal(forValidation.Thumbprint, encodedResult.Thumbprint);
    }
}
