using AutopilotMonitor.Functions.Functions.Reports;
using AutopilotMonitor.Shared.DataAccess;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The TLS-inspection aggregation behind the dashboard notice and the settings list. All tests target
/// the pure static BuildResult. Messages are literals in the agent's format, never built with the
/// formatter under test elsewhere.
/// </summary>
public class GetTlsInspectionFunctionTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    private const string InspectionIssuer = "CN=Example Inspection CA, O=Example Security Ltd, C=US";
    private const string OtherIssuer = "CN=\"Example Intermediate Root CA (example.net) (t) \", OU=Example Inc., O=Example Inc., C=US";
    private const string MicrosoftIssuer = "CN=Microsoft Azure RSA TLS Issuing CA 03, O=Microsoft Corporation, C=US";
    private const string DomainIssuer = "CN=GeoTrust TLS RSA CA G1, OU=www.digicert.com, O=DigiCert Inc, C=US";

    [Fact]
    public void BuildResult_without_reports_is_empty_and_shows_no_notice()
    {
        var result = GetTlsInspectionFunction.BuildResult([], Now);

        Assert.True(result.Success);
        Assert.Empty(result.Issuers);
        Assert.Equal(0, result.DeviceCount);
        Assert.Equal(0, result.RecentDeviceCount);
        Assert.Equal(7, result.RecentWindowDays);
        Assert.Equal(0, result.TotalRawReports);
    }

    [Fact]
    public void BuildResult_keeps_only_reports_that_prove_inspection()
    {
        var reports = new List<DistressReportEntry>
        {
            Report("SN1", Message("agent/telemetry", InspectionIssuer), Now.AddHours(-1)),
            // Device-side certificate loss: another cause, another remedy.
            Report("SN2", Message("agent/telemetry", MicrosoftIssuer), Now.AddHours(-1)),
            // Issuer unknown: no proof of inspection.
            Report("SN3", "agent/config http 403 client_certificate_required; page \"Web App - Unavailable\"; server cert issuer \"(unknown)\"", Now.AddHours(-1)),
            // Not the agent's format.
            Report("SN4", "something else", Now.AddHours(-1)),
            // Another report type with an inspection-shaped message.
            Report("SN5", Message("agent/telemetry", InspectionIssuer), Now.AddHours(-1), errorType: "DeviceNotRegistered"),
        };

        var result = GetTlsInspectionFunction.BuildResult(reports, Now);

        var issuer = Assert.Single(result.Issuers);
        Assert.Equal(InspectionIssuer, issuer.Issuer);
        Assert.Equal("SN1", Assert.Single(issuer.Devices).SerialNumber);
        Assert.Equal(1, result.TotalRawReports);
        Assert.Equal(1, result.RecentDeviceCount);
    }

    [Fact]
    public void BuildResult_groups_by_issuer_and_device_newest_first()
    {
        var reports = new List<DistressReportEntry>
        {
            Report("SN1", Message("agent/config", InspectionIssuer), Now.AddDays(-3)),
            Report("sn1 ", Message("agent/telemetry", InspectionIssuer), Now.AddDays(-1), espPhase: "account_setup"),
            Report("SN2", Message("agent/telemetry", InspectionIssuer), Now.AddDays(-2)),
            Report("SN9", Message("agent/register-session", OtherIssuer), Now.AddHours(-2)),
        };

        var result = GetTlsInspectionFunction.BuildResult(reports, Now);

        Assert.Equal(2, result.Issuers.Count);
        Assert.Equal(3, result.DeviceCount);
        var newest = result.Issuers[0];
        Assert.Equal(OtherIssuer, newest.Issuer);
        Assert.Equal("Example Intermediate Root CA (example.net) (t)", newest.IssuerName);

        var inspection = result.Issuers[1];
        Assert.Equal("Example Inspection CA", inspection.IssuerName);
        Assert.Equal(2, inspection.DeviceCount);
        Assert.Equal(3, inspection.ReportCount);
        Assert.Equal(Now.AddDays(-3), inspection.FirstSeen);
        Assert.Equal(Now.AddDays(-1), inspection.LastSeen);

        // Serial matched after trim and lower-case; the newest report names the device and its step.
        var device = inspection.Devices[0];
        Assert.Equal("sn1 ", device.SerialNumber);
        Assert.Equal(2, device.ReportCount);
        Assert.Equal(Now.AddDays(-3), device.FirstSeen);
        Assert.Equal(Now.AddDays(-1), device.LastSeen);
        Assert.Equal("agent/telemetry", device.Operation);
        Assert.Equal("account_setup", device.EspPhase);
        Assert.Equal("SN2", inspection.Devices[1].SerialNumber);
    }

    [Fact]
    public void BuildResult_takes_the_newest_phase_that_carries_one()
    {
        var reports = new List<DistressReportEntry>
        {
            Report("SN1", Message("agent/telemetry", InspectionIssuer), Now.AddHours(-3), espPhase: "device_setup"),
            Report("SN1", Message("agent/telemetry", InspectionIssuer), Now.AddHours(-1)),
        };

        var device = Assert.Single(Assert.Single(GetTlsInspectionFunction.BuildResult(reports, Now).Issuers).Devices);

        Assert.Equal("device_setup", device.EspPhase);
    }

    [Fact]
    public void BuildResult_counts_devices_once_across_issuers_and_recent_ones_within_seven_days()
    {
        var reports = new List<DistressReportEntry>
        {
            Report("SN1", Message("agent/telemetry", InspectionIssuer), Now.AddDays(-7)),          // on the edge: counts
            Report("SN2", Message("agent/telemetry", InspectionIssuer), Now.AddDays(-7).AddSeconds(-1)), // just outside
            Report("SN3", Message("agent/telemetry", OtherIssuer), Now.AddDays(-1)),
            Report("SN3", Message("agent/telemetry", InspectionIssuer), Now.AddDays(-1)),           // same device, other issuer
            Report("SN4", Message("agent/telemetry", MicrosoftIssuer), Now.AddDays(-1)),            // not inspection
        };

        var result = GetTlsInspectionFunction.BuildResult(reports, Now);

        Assert.Equal(3, result.DeviceCount);
        Assert.Equal(2, result.RecentDeviceCount);
        Assert.Equal(4, result.TotalRawReports);
    }

    [Fact]
    public void BuildResult_puts_reports_without_a_serial_into_one_bucket()
    {
        var reports = new List<DistressReportEntry>
        {
            Report(null, Message("agent/telemetry", InspectionIssuer), Now.AddHours(-2)),
            Report("  ", Message("agent/config", InspectionIssuer), Now.AddHours(-1)),
        };

        var result = GetTlsInspectionFunction.BuildResult(reports, Now);

        var device = Assert.Single(Assert.Single(result.Issuers).Devices);
        Assert.Equal(2, device.ReportCount);
        Assert.Equal(1, result.RecentDeviceCount);
    }

    [Fact]
    public void BuildResult_leaves_out_a_report_whose_issuer_is_one_of_the_backends_own()
    {
        var reports = new List<DistressReportEntry>
        {
            // The device lost its certificate at the address under the domain and at the one under the platform name.
            Report("SN1", Message("agent/telemetry", "agent.autopilotmonitor.com", DomainIssuer), Now.AddHours(-4)),
            Report("SN2", Message("agent/config", "autopilotmonitor-device-api-eu.azurewebsites.net", MicrosoftIssuer), Now.AddHours(-3)),
            Report("SN3", Message("agent/config", "agent.autopilotmonitor.com", "CN=Example Issuing CA, O=\"DigiCert, Inc.\", C=US"), Now.AddHours(-2)),
            // The same address through an inspecting proxy.
            Report("SN4", Message("agent/telemetry", "agent.autopilotmonitor.com", InspectionIssuer), Now.AddHours(-1)),
        };

        var result = GetTlsInspectionFunction.BuildResult(reports, Now);

        var issuer = Assert.Single(result.Issuers);
        Assert.Equal(InspectionIssuer, issuer.Issuer);
        Assert.Equal("SN4", Assert.Single(issuer.Devices).SerialNumber);
        Assert.Equal(1, result.DeviceCount);
        Assert.Equal(1, result.TotalRawReports);
    }

    [Fact]
    public void BuildResult_joins_a_cut_issuer_with_the_longest_name_it_begins()
    {
        // The cut ones come first: the groups must not depend on the order of the reports.
        var reports = new List<DistressReportEntry>
        {
            Report("SN1", CutMessage("agent/register-session", "CN=Example Inspection CA, O=Exa"), Now.AddHours(-3)),
            Report("SN2", CutMessage("agent/telemetry", "CN=Example Inspection CA, O=Example Secur"), Now.AddHours(-2)),
            Report("SN3", Message("agent/config", InspectionIssuer), Now.AddHours(-1)),
        };

        var result = GetTlsInspectionFunction.BuildResult(reports, Now);

        var issuer = Assert.Single(result.Issuers);
        Assert.Equal(InspectionIssuer, issuer.Issuer);
        Assert.Equal("Example Inspection CA", issuer.IssuerName);
        Assert.Equal(3, issuer.DeviceCount);
        Assert.Equal(3, issuer.ReportCount);
    }

    [Fact]
    public void BuildResult_joins_cut_issuers_under_the_longest_one_when_none_arrived_whole()
    {
        var reports = new List<DistressReportEntry>
        {
            Report("SN1", CutMessage("agent/register-session", "CN=Example Inspection CA, O=Exa"), Now.AddHours(-2)),
            Report("SN2", CutMessage("agent/telemetry", "CN=Example Inspection CA, O=Example Secur"), Now.AddHours(-1)),
        };

        var result = GetTlsInspectionFunction.BuildResult(reports, Now);

        var issuer = Assert.Single(result.Issuers);
        Assert.Equal("CN=Example Inspection CA, O=Example Secur", issuer.Issuer);
        Assert.Equal(2, issuer.DeviceCount);
    }

    [Fact]
    public void BuildResult_never_takes_a_whole_issuer_for_the_beginning_of_another()
    {
        const string shortIssuer = "CN=Example Inspection CA";
        var reports = new List<DistressReportEntry>
        {
            Report("SN1", Message("agent/telemetry", shortIssuer), Now.AddHours(-2)),
            Report("SN2", Message("agent/telemetry", InspectionIssuer), Now.AddHours(-1)),
        };

        var result = GetTlsInspectionFunction.BuildResult(reports, Now);

        Assert.Equal([InspectionIssuer, shortIssuer], result.Issuers.Select(i => i.Issuer));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BuildResult_joins_a_cut_issuer_that_begins_two_names_of_one_length_with_the_same_one_in_any_order(bool firstNameFirst)
    {
        const string firstName = "CN=Example Inspection CA 1, O=Example";
        const string secondName = "CN=Example Inspection CA 2, O=Example";
        var whole = new List<DistressReportEntry>
        {
            Report("SN1", Message("agent/telemetry", firstName), Now.AddHours(-3)),
            Report("SN2", Message("agent/telemetry", secondName), Now.AddHours(-2)),
        };
        if (!firstNameFirst) whole.Reverse();
        var reports = whole.Append(Report("SN3", CutMessage("agent/telemetry", "CN=Example Inspection CA"), Now.AddHours(-1)));

        var result = GetTlsInspectionFunction.BuildResult(reports, Now);

        Assert.Equal(2, result.Issuers.Count);
        Assert.Equal(2, result.Issuers.Single(i => i.Issuer == firstName).ReportCount);
        Assert.Equal(1, result.Issuers.Single(i => i.Issuer == secondName).ReportCount);
    }

    private static string Message(string operation, string issuer) =>
        $"{operation} http 403 client_certificate_required; page \"Web App - Unavailable\"; server cert issuer \"{issuer}\"";

    /// <summary>What an agent that knows more than one backend address writes: the host it called comes before the page.</summary>
    private static string Message(string operation, string host, string issuer) =>
        $"{operation} http 403 client_certificate_required; host \"{host}\"; page \"Web App - Unavailable\"; server cert issuer \"{issuer}\"";

    /// <summary>A message the distress channel cut inside the issuer: it ends without the closing quote.</summary>
    private static string CutMessage(string operation, string issuerBeginning) =>
        $"{operation} http 403 client_certificate_required; page \"Web App - Unavailable\"; server cert issuer \"{issuerBeginning}";

    private static DistressReportEntry Report(
        string? serial, string message, DateTime ingestedAt, string? espPhase = null, string errorType = "ClientCertificateNotReceived") =>
        new()
        {
            TenantId = "test-tenant",
            ErrorType = errorType,
            Manufacturer = "Example Manufacturer",
            Model = "Example Model 1",
            SerialNumber = serial,
            Message = message,
            HttpStatusCode = 403,
            IngestedAt = ingestedAt,
            AgentTimestamp = ingestedAt,
            EspPhase = espPhase,
        };
}
