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

    private static string Message(string operation, string issuer) =>
        $"{operation} http 403 client_certificate_required; page \"Web App - Unavailable\"; server cert issuer \"{issuer}\"";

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
