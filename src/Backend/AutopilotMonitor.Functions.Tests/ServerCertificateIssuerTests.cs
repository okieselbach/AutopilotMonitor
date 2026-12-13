using AutopilotMonitor.Functions.Functions.Ingest;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The verdict on the server-certificate issuer a device reports: which issuers are the backend's
/// own, and that a report about one of the backend's addresses reaches that verdict whole. The
/// issuers of the backend's addresses are literals, as .NET Framework on Windows read them from
/// those addresses.
/// </summary>
public class ServerCertificateIssuerTests
{
    /// <summary>What the platform's host names present.</summary>
    private const string PlatformIssuer = "CN=Microsoft TLS G2 RSA CA OCSP 16, O=Microsoft Corporation, C=US";

    /// <summary>What the custom domains present.</summary>
    private const string DomainIssuer = "CN=GeoTrust TLS RSA CA G1, OU=www.digicert.com, O=DigiCert Inc, C=US";

    private const string InspectionIssuer = "CN=Example Inspection CA, O=Example Security Ltd, C=US";

    [Theory]
    [InlineData(PlatformIssuer, true)]
    [InlineData("CN=Microsoft Azure RSA TLS Issuing CA 03, O=Microsoft Corporation, C=US", true)]
    [InlineData(DomainIssuer, true)]
    // .NET writes an organization that carries a comma in quotes.
    [InlineData("CN=Example Issuing CA, O=\"DigiCert, Inc.\", C=US", true)]
    [InlineData(InspectionIssuer, false)]
    // The whole organization, letter for letter.
    [InlineData("CN=Example Inspection CA, O=microsoft corporation", false)]
    [InlineData("CN=Example Inspection CA, O=Microsoft Corporation Ltd", false)]
    [InlineData("CN=Example Inspection CA, O=DigiCert", false)]
    // Only the organization counts, wherever else the name stands.
    [InlineData("CN=Example Inspection CA, OU=Microsoft Corporation, O=Example Security Ltd", false)]
    [InlineData("CN=\"Example, O=Microsoft Corporation\", O=Example Security Ltd", false)]
    // Cut inside the organization: what is left is not the name.
    [InlineData("CN=Microsoft TLS G2 RSA CA OCSP 16, O=Microsoft Corp", false)]
    [InlineData("CN=Example Gateway", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsBackendIssuer_takes_only_an_organization_of_the_list(string? issuer, bool expected)
    {
        Assert.Equal(expected, ServerCertificateIssuer.IsBackendIssuer(issuer));
    }

    [Theory]
    [InlineData(InspectionIssuer, InspectionIssuer)]
    // One of the backend's own: the device itself lost its certificate.
    [InlineData(PlatformIssuer, null)]
    [InlineData(DomainIssuer, null)]
    // Unknown proves nothing.
    [InlineData("(unknown)", null)]
    public void InspectingIssuer_is_a_known_issuer_that_is_none_of_the_backends_own(string issuer, string? expected)
    {
        var message =
            "agent/telemetry http 403 client_certificate_required; host \"device.example.test\"; " +
            $"page \"Web App - Unavailable\"; server cert issuer \"{issuer}\"";

        Assert.True(ClientCertificateNotReceivedMessage.TryParse(message, out var finding));
        Assert.Equal(expected, ServerCertificateIssuer.InspectingIssuer(finding));
    }

    public static TheoryData<string, string> ReportsAboutTheBackendsAddresses()
    {
        var data = new TheoryData<string, string>();
        foreach (var address in new[]
                 {
                     Constants.ApiBaseUrl, Constants.DeviceApiBaseUrl, Constants.DeviceApiPlatformBaseUrl, Constants.PortalApiBaseUrl,
                 })
        {
            foreach (var issuer in new[] { PlatformIssuer, DomainIssuer })
            {
                data.Add(address, issuer);
            }
        }
        return data;
    }

    /// <summary>
    /// The distress channel cuts a message at its length limit and the issuer comes last. A cut inside
    /// the organization would turn the backend's own certificate into a TLS-inspection finding, so
    /// what an agent writes about a backend address has to fit: the three routes it reports, and
    /// the page the platform answers a request without a client certificate with.
    /// </summary>
    [Theory]
    [MemberData(nameof(ReportsAboutTheBackendsAddresses))]
    public void A_report_about_a_backend_address_reaches_the_verdict_whole(string address, string issuer)
    {
        foreach (var operation in new[] { "agent/config", "agent/register-session", "agent/telemetry" })
        {
            var written = ClientCertificateNotReceivedMessage.Format(
                operation, 403, "client_certificate_required", new Uri(address).Host, "Web App - Unavailable", issuer);

            var stored = ReportDistressFunction.Sanitize(written, ReportDistressFunction.MaxMessageLength);

            Assert.Equal(written, stored);
            Assert.True(ClientCertificateNotReceivedMessage.TryParse(stored, out var finding));
            Assert.False(finding.IssuerCut);
            Assert.Null(ServerCertificateIssuer.InspectingIssuer(finding));
        }
    }

    [Theory]
    [InlineData(InspectionIssuer, "Example Inspection CA")]
    [InlineData("CN=\"Example Intermediate Root CA (example.net) (t) \", OU=Example Inc., O=Example Inc., S=California, C=US", "Example Intermediate Root CA (example.net) (t)")]
    // Cut inside a later part: the name is whole.
    [InlineData("CN=\"Example Intermediate Root CA (example.net) (t) \", OU=Example Inc., O=Exa", "Example Intermediate Root CA (example.net) (t)")]
    [InlineData("C=SE, S=SE, L=Solna, O=Example AB, OU=2b7ae561, CN=ca.example.net", "ca.example.net")]
    [InlineData("CN=\"Example, Inc. Root\", O=Example", "Example, Inc. Root")]
    [InlineData("CN=, O=Example Security Ltd, C=US", "Example Security Ltd")]
    [InlineData("OU=Proxy, C=US", "OU=Proxy, C=US")]
    [InlineData("  Example Gateway  ", "Example Gateway")]
    public void DisplayName_prefers_the_common_name(string issuer, string expected)
    {
        Assert.Equal(expected, ServerCertificateIssuer.DisplayName(issuer));
    }
}
