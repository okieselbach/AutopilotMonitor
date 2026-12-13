using System;
using System.Collections.Generic;
using System.Linq;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Reports
{
    /// <summary>
    /// Tenant-scoped endpoint: devices whose connection to the backend went through TLS inspection,
    /// grouped by the issuer of the server certificate they saw. Data comes from distress reports
    /// with ErrorType == "ClientCertificateNotReceived" whose message names a known issuer that is
    /// none of the backend's own (<see cref="ServerCertificateIssuer.InspectingIssuer"/>); one of
    /// the backend's own means the device itself lost its certificate, which has another remedy.
    /// The verdict is taken here, when the reports are read, so a change of the issuer list also
    /// covers the reports already stored.
    ///
    /// Feeds the dashboard notice (<see cref="TlsInspectionResponse.RecentDeviceCount"/>) and the
    /// list under Settings → Autopilot Validation. The 14-day horizon is enforced by the
    /// distress-report retention cleanup, not by this function.
    /// Authentication + MemberRead authorization enforced by PolicyEnforcementMiddleware.
    /// </summary>
    public class GetTlsInspectionFunction
    {
        /// <summary>The dashboard notice counts the devices that reported within this window.</summary>
        internal static readonly TimeSpan RecentWindow = TimeSpan.FromDays(7);

        /// <summary>
        /// One server page (D-427). The counts are lower bounds anyway: behind a shared proxy egress
        /// the distress rate limit drops most reports.
        /// </summary>
        private const int MaxReports = 1000;

        private const string ErrorType = nameof(DistressErrorType.ClientCertificateNotReceived);

        private readonly ILogger<GetTlsInspectionFunction> _logger;
        private readonly IDistressReportRepository _repository;

        public GetTlsInspectionFunction(
            ILogger<GetTlsInspectionFunction> logger,
            IDistressReportRepository repository)
        {
            _logger = logger;
            _repository = repository;
        }

        [Function("GetTlsInspection")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "audit/tls-inspection")] HttpRequestData req)
        {
            try
            {
                string tenantId = TenantHelper.GetTenantId(req);

                var reports = await _repository.GetDistressReportsAsync(
                    tenantId, DistressErrorType.ClientCertificateNotReceived, maxResults: MaxReports);

                return await req.OkAsync(BuildResult(reports, DateTime.UtcNow));
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, "Get TLS inspection devices");
            }
        }

        /// <summary>
        /// Keeps the reports that prove TLS inspection and groups them by the issuer string, then by
        /// serial number (trimmed, lower-cased; reports without one share a single bucket).
        /// Times are ingest times, never the device clock. Extracted as public static for testability.
        /// </summary>
        public static TlsInspectionResponse BuildResult(IEnumerable<DistressReportEntry> reports, DateTime utcNow)
        {
            var inspected = new List<InspectedReport>();
            foreach (var report in reports)
            {
                if (!string.Equals(report.ErrorType, ErrorType, StringComparison.OrdinalIgnoreCase)) continue;
                if (!ClientCertificateNotReceivedMessage.TryParse(report.Message, out var finding)) continue;
                var issuer = ServerCertificateIssuer.InspectingIssuer(finding);
                if (issuer == null) continue;
                inspected.Add(new InspectedReport(report, finding.Operation, issuer, finding.IssuerCut));
            }

            var issuers = GroupByIssuer(inspected)
                .Select(BuildIssuer)
                .OrderByDescending(i => i.LastSeen)
                .ToList();

            var recentSince = utcNow - RecentWindow;

            return new TlsInspectionResponse
            {
                Success = true,
                Issuers = issuers,
                DeviceCount = CountDevices(inspected),
                RecentDeviceCount = CountDevices(inspected.Where(r => r.Report.IngestedAt >= recentSince)),
                RecentWindowDays = (int)RecentWindow.TotalDays,
                TotalRawReports = inspected.Count,
                DataQualityNotice = "This data is from pre-authentication distress reports and is UNVERIFIED. Devices reported here got an answer that did not come from the backend, over a connection whose server certificate none of the backend's certificate authorities issued: TLS inspection on the network path removed the device certificate. Serial number, manufacturer, model, ESP phase and certificate issuer are self-reported by devices. Counts are lower bounds because the distress channel is rate-limited."
            };
        }

        /// <summary>
        /// A message that was cut ends inside the issuer, and where it ends moves with the operation
        /// and the host in front of it, so one issuer arrives in several lengths. A cut issuer joins
        /// the longest name it begins; a complete one is never taken for the beginning of another.
        /// </summary>
        private static IEnumerable<IGrouping<string, InspectedReport>> GroupByIssuer(List<InspectedReport> inspected)
        {
            var names = inspected
                .Select(r => r.Issuer)
                .Distinct(StringComparer.Ordinal)
                .OrderByDescending(name => name.Length)
                .ThenBy(name => name, StringComparer.Ordinal)
                .ToList();

            return inspected.GroupBy(
                r => r.IssuerCut ? names.First(name => name.StartsWith(r.Issuer, StringComparison.Ordinal)) : r.Issuer,
                StringComparer.Ordinal);
        }

        private static TlsInspectionIssuerItem BuildIssuer(IGrouping<string, InspectedReport> reports)
        {
            var devices = reports
                .GroupBy(r => DeviceKey(r.Report), StringComparer.Ordinal)
                .Select(device =>
                {
                    var newestFirst = device.OrderByDescending(r => r.Report.IngestedAt).ToList();
                    var newest = newestFirst[0];
                    return new TlsInspectionDeviceItem
                    {
                        SerialNumber = newest.Report.SerialNumber ?? "",
                        Manufacturer = newest.Report.Manufacturer ?? "",
                        Model = newest.Report.Model ?? "",
                        ReportCount = newestFirst.Count,
                        FirstSeen = newestFirst[newestFirst.Count - 1].Report.IngestedAt,
                        LastSeen = newest.Report.IngestedAt,
                        Operation = newest.Operation,
                        // Newest report that carries the value: agents before 2026-10 send none.
                        EspPhase = newestFirst.Select(r => r.Report.EspPhase).FirstOrDefault(v => !string.IsNullOrEmpty(v)),
                    };
                })
                .OrderByDescending(d => d.LastSeen)
                .ToList();

            return new TlsInspectionIssuerItem
            {
                Issuer = reports.Key,
                IssuerName = ServerCertificateIssuer.DisplayName(reports.Key),
                DeviceCount = devices.Count,
                ReportCount = reports.Count(),
                FirstSeen = reports.Min(r => r.Report.IngestedAt),
                LastSeen = reports.Max(r => r.Report.IngestedAt),
                Devices = devices,
            };
        }

        private static string DeviceKey(DistressReportEntry report) =>
            (report.SerialNumber ?? "").Trim().ToLowerInvariant();

        private static int CountDevices(IEnumerable<InspectedReport> reports) =>
            reports.Select(r => DeviceKey(r.Report)).Distinct(StringComparer.Ordinal).Count();

        private sealed record InspectedReport(DistressReportEntry Report, string Operation, string Issuer, bool IssuerCut);
    }
}
