using System.Globalization;

namespace AutopilotMonitor.Functions.Helpers;

/// <summary>
/// Month arithmetic of the peer benchmark over the months, all in UTC. A month is named "yyyy-MM"; its end is the first
/// instant of the next month, the moment its comparison stood at. Row keys of <c>PeerBenchmarkHistory</c> start with the
/// name, so "months that ended before a cutoff" is one row-key range.
/// </summary>
internal static class PeerBenchmarkMonths
{
    /// <summary>The month <paramref name="instantUtc"/> falls in.</summary>
    public static string KeyOf(DateTime instantUtc) => instantUtc.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    /// <summary>The month that ends at <paramref name="monthEndUtc"/>.</summary>
    public static string KeyOfMonthEndingAt(DateTime monthEndUtc) => KeyOf(monthEndUtc.AddMonths(-1));

    /// <summary>The end of the month <paramref name="instantUtc"/> falls in: the first instant of the next month.</summary>
    public static DateTime EndOfMonthOf(DateTime instantUtc)
        => new DateTime(instantUtc.Year, instantUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1);

    /// <summary>
    /// The first month that did not end before <paramref name="cutoffUtc"/>: every month whose key sorts below it ended
    /// before the cutoff. A month ending exactly at the cutoff is kept.
    /// </summary>
    public static string FirstKeyEndingAtOrAfter(DateTime cutoffUtc) => KeyOf(cutoffUtc.AddTicks(-1));
}
