using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The ClientCertificateNotReceived distress message is written by the agent and read by the backend
/// for the tenant's TLS-inspection notice. Expected texts are literals, never built with Format, so a
/// change of the format fails here instead of silently emptying the notice.
/// </summary>
public class ClientCertificateNotReceivedMessageTests
{
    private const string InspectionIssuer = "CN=Example Inspection CA, O=Example Security Ltd, C=US";
    private const string QuotedIssuer =
        "CN=\"Example Intermediate Root CA (example.net) (t) \", OU=Example Inc., O=Example Inc., S=California, C=US";
    private const string MicrosoftIssuer = "CN=Microsoft Azure RSA TLS Issuing CA 03, O=Microsoft Corporation, C=US";

    [Fact]
    public void Format_writes_the_agent_text()
    {
        var message = ClientCertificateNotReceivedMessage.Format(
            "agent/register-session", 403, "client_certificate_required", "device.example.test", "Web App - Unavailable", InspectionIssuer);

        Assert.Equal(
            "agent/register-session http 403 client_certificate_required; host \"device.example.test\"; " +
            "page \"Web App - Unavailable\"; " +
            "server cert issuer \"CN=Example Inspection CA, O=Example Security Ltd, C=US\"",
            message);
    }

    [Fact]
    public void Format_writes_placeholders_for_missing_title_and_issuer_and_leaves_an_unknown_host_out()
    {
        var message = ClientCertificateNotReceivedMessage.Format("agent/config", 401, "foreign_response", null, null, null);

        Assert.Equal("agent/config http 401 foreign_response; page \"(none)\"; server cert issuer \"(unknown)\"", message);
        Assert.Equal(message, ClientCertificateNotReceivedMessage.Format("agent/config", 401, "foreign_response", "", null, null));
    }

    [Theory]
    [InlineData("Device.Example-1.test", "Device.Example-1.test")]
    [InlineData("[2001:db8::1]", "[2001:db8::1]")]
    // What could end the part early or look like the next one is never written as it came.
    [InlineData("a\"; page \"b", "a___page__b")]
    [InlineData("a b;c/d", "a_b_c_d")]
    public void Format_writes_the_host_as_a_plain_token(string host, string expected)
    {
        var message = ClientCertificateNotReceivedMessage.Format("agent/config", 403, "foreign_response", host, "t", "CN=x");

        Assert.Equal($"agent/config http 403 foreign_response; host \"{expected}\"; page \"t\"; server cert issuer \"CN=x\"", message);
    }

    [Fact]
    public void Format_cuts_a_long_host()
    {
        var host = new string('h', ClientCertificateNotReceivedMessage.MaxHostLength) + "x.example.test";

        var message = ClientCertificateNotReceivedMessage.Format("agent/config", 403, "foreign_response", host, "t", "CN=x");

        Assert.Equal(
            $"agent/config http 403 foreign_response; host \"{new string('h', 64)}\"; page \"t\"; server cert issuer \"CN=x\"",
            message);
    }

    [Fact]
    public void TryParse_reads_every_part()
    {
        const string message =
            "agent/telemetry http 403 client_certificate_required; host \"device.example.test\"; " +
            "page \"Web App - Unavailable\"; " +
            "server cert issuer \"CN=Example Inspection CA, O=Example Security Ltd, C=US\"";

        Assert.True(ClientCertificateNotReceivedMessage.TryParse(message, out var finding));
        Assert.Equal("agent/telemetry", finding.Operation);
        Assert.Equal(403, finding.StatusCode);
        Assert.Equal("client_certificate_required", finding.Reason);
        Assert.Equal("device.example.test", finding.Host);
        Assert.Equal("Web App - Unavailable", finding.PageTitle);
        Assert.Equal(InspectionIssuer, finding.ServerCertIssuer);
        Assert.False(finding.IssuerCut);
    }

    [Fact]
    public void TryParse_reads_a_message_without_the_host_part()
    {
        // What every agent wrote before it knew two addresses; reports of that shape are stored.
        const string message =
            "agent/telemetry http 403 client_certificate_required; page \"Web App - Unavailable\"; " +
            "server cert issuer \"CN=Example Inspection CA, O=Example Security Ltd, C=US\"";

        Assert.True(ClientCertificateNotReceivedMessage.TryParse(message, out var finding));
        Assert.Equal("agent/telemetry", finding.Operation);
        Assert.Equal(403, finding.StatusCode);
        Assert.Equal("client_certificate_required", finding.Reason);
        Assert.Null(finding.Host);
        Assert.Equal("Web App - Unavailable", finding.PageTitle);
        Assert.Equal(InspectionIssuer, finding.ServerCertIssuer);
    }

    [Fact]
    public void TryParse_reads_the_host_only_before_the_page_title()
    {
        // The title is the answering page's own text: a host named there is not the agent's.
        const string message =
            "agent/telemetry http 403 foreign_response; page \"Odd; host \"elsewhere.example.test\"\"; " +
            "server cert issuer \"CN=x\"";

        Assert.True(ClientCertificateNotReceivedMessage.TryParse(message, out var finding));
        Assert.Null(finding.Host);
        Assert.Equal("foreign_response", finding.Reason);
        Assert.Equal("Odd; host \"elsewhere.example.test\"", finding.PageTitle);
    }

    [Fact]
    public void TryParse_maps_an_empty_host_to_null()
    {
        const string message = "agent/config http 401 foreign_response; host \"\"; page \"t\"; server cert issuer \"CN=x\"";

        Assert.True(ClientCertificateNotReceivedMessage.TryParse(message, out var finding));
        Assert.Null(finding.Host);
        Assert.Equal("foreign_response", finding.Reason);
    }

    [Theory]
    [InlineData("agent/register-session", 403, "client_certificate_required", "device.example.test", "Web App - Unavailable", InspectionIssuer)]
    [InlineData("agent/config", 401, "foreign_response", null, "Example Gateway - Notification", QuotedIssuer)]
    [InlineData("agent/telemetry", 403, "foreign_response", "[2001:db8::1]", "Blocked \"by policy\"", MicrosoftIssuer)]
    // .NET writes an organization that carries a comma in quotes; here the issuer ends with one.
    [InlineData("agent/config", 403, "client_certificate_required", "device.example.test", "Web App - Unavailable", "CN=Example Issuing CA, O=\"Example, Inc.\"")]
    public void TryParse_reads_back_what_Format_wrote(string operation, int status, string reason, string? host, string title, string issuer)
    {
        var message = ClientCertificateNotReceivedMessage.Format(operation, status, reason, host, title, issuer);

        Assert.True(ClientCertificateNotReceivedMessage.TryParse(message, out var finding));
        Assert.Equal(operation, finding.Operation);
        Assert.Equal(status, finding.StatusCode);
        Assert.Equal(reason, finding.Reason);
        Assert.Equal(host, finding.Host);
        Assert.Equal(title, finding.PageTitle);
        Assert.Equal(issuer, finding.ServerCertIssuer);
        Assert.False(finding.IssuerCut);
    }

    [Fact]
    public void TryParse_keeps_the_beginning_of_an_issuer_that_was_cut_and_says_so()
    {
        // The reporter cuts the message at 256 characters; the issuer is last.
        const string message =
            "agent/telemetry http 403 client_certificate_required; page \"Web App - Unavailable\"; " +
            "server cert issuer \"CN=\"Example Intermediate Root CA (example.net) (t) \", OU=Example Inc., O=Exa";

        Assert.True(ClientCertificateNotReceivedMessage.TryParse(message, out var finding));
        Assert.Equal("CN=\"Example Intermediate Root CA (example.net) (t) \", OU=Example Inc., O=Exa", finding.ServerCertIssuer);
        Assert.True(finding.IssuerCut);
    }

    [Fact]
    public void TryParse_takes_a_message_that_lost_only_its_closing_quote_as_cut()
    {
        // Nothing tells a complete issuer without the closing quote from the beginning of a longer one.
        const string message =
            "agent/telemetry http 403 client_certificate_required; page \"Web App - Unavailable\"; " +
            "server cert issuer \"CN=Example Inspection CA, O=Example Security Ltd, C=US";

        Assert.True(ClientCertificateNotReceivedMessage.TryParse(message, out var finding));
        Assert.Equal(InspectionIssuer, finding.ServerCertIssuer);
        Assert.True(finding.IssuerCut);
    }

    [Fact]
    public void TryParse_takes_the_last_issuer_marker_when_the_title_contains_one()
    {
        const string message =
            "agent/telemetry http 403 foreign_response; page \"Odd\"; server cert issuer \"Fake\"; " +
            "server cert issuer \"CN=Example Inspection CA, O=Example Security Ltd, C=US\"";

        Assert.True(ClientCertificateNotReceivedMessage.TryParse(message, out var finding));
        Assert.Equal("Odd\"; server cert issuer \"Fake", finding.PageTitle);
        Assert.Equal(InspectionIssuer, finding.ServerCertIssuer);
    }

    [Fact]
    public void TryParse_maps_the_placeholders_to_null()
    {
        const string message = "agent/config http 401 foreign_response; page \"(none)\"; server cert issuer \"(unknown)\"";

        Assert.True(ClientCertificateNotReceivedMessage.TryParse(message, out var finding));
        Assert.Null(finding.PageTitle);
        Assert.Null(finding.ServerCertIssuer);
        Assert.False(finding.IssuerCut);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Device is not registered")]
    [InlineData("agent/telemetry http abc client_certificate_required; page \"t\"; server cert issuer \"CN=x\"")]
    [InlineData("agent/telemetry http 403 client_certificate_required; page \"Web App - Unavailable\"")]
    [InlineData("agent/telemetry http 403 client_certificate_required; page \"; server cert issuer \"CN=x\"")]
    [InlineData(" http 403 client_certificate_required; page \"t\"; server cert issuer \"CN=x\"")]
    [InlineData("agent/telemetry http 403 client_certificate_required; host \"device.example.test; page \"t\"; server cert issuer \"CN=x\"")]
    public void TryParse_rejects_anything_else(string? message)
    {
        Assert.False(ClientCertificateNotReceivedMessage.TryParse(message, out var finding));
        Assert.Null(finding);
    }
}
