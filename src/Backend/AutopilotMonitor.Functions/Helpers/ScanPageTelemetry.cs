using System.Globalization;
using AutopilotMonitor.Shared.Pagination;
using Microsoft.ApplicationInsights;

namespace AutopilotMonitor.Functions.Helpers;

/// <summary>
/// Operator signal of the scan budget behind filled pages: a page that the budget ended before it was
/// full. The caller already holds the nextLink that continues it, so the signal is a count over time
/// (how often a filter is too sparse for one call), not an alert.
/// </summary>
internal static class ScanPageTelemetry
{
    public const string PartialEvent = "ScanPagePartial";

    public static void TrackPartial<T>(TelemetryClient telemetry, string route, string scope, int pageSize, bool freeText, RawPage<T> page)
    {
        if (!page.Partial) return;
        var scan = page.Scan;
        telemetry.TrackEvent(PartialEvent, new Dictionary<string, string>
        {
            ["route"] = route,
            ["scope"] = scope,
            ["freeText"] = freeText ? "true" : "false",
            ["pageSize"] = pageSize.ToString(CultureInfo.InvariantCulture),
            ["items"] = page.Items.Count.ToString(CultureInfo.InvariantCulture),
            ["reason"] = scan?.StopReason ?? "unknown",
            ["examinedRows"] = (scan?.ExaminedRows ?? 0).ToString(CultureInfo.InvariantCulture),
            ["storePages"] = (scan?.StorePages ?? 0).ToString(CultureInfo.InvariantCulture),
            ["elapsedMs"] = (scan?.ElapsedMs ?? 0).ToString(CultureInfo.InvariantCulture),
        });
    }
}
