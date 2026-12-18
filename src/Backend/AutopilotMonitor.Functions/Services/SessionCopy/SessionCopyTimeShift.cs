using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AutopilotMonitor.Functions.Services.SessionCopy
{
    /// <summary>
    /// Moves a session copy by whole days, never by hours, so the time of day stays plausible for the device's
    /// country. Only values that carry a time move; bare dates (an install date, a CVE id, an OS build date) stay.
    /// Keys that encode a time are recomputed per table: Events "{yyyyMMddHHmmssfff}_{seq}", SessionsIndex and
    /// EventTypeIndex "{D19 inverted ticks}_{sessionId}". A value that would leave the range Table Storage accepts
    /// (or is no valid date) stays as it is.
    /// </summary>
    internal static class SessionCopyTimeShift
    {
        // [0-9], not \d: .NET's \d also matches non-ASCII digits.
        // 2026-08-31T02:49:14[.fff][Z], also right after a JSON-escaped quote (\u0022).
        private static readonly Regex IsoDateTime = new(
            @"(?:(?<![0-9])|(?<=u0022))([0-9]{4})-([0-9]{2})-([0-9]{2})(?=T[0-9]{2}:[0-9]{2})",
            RegexOptions.CultureInvariant | RegexOptions.Compiled, SessionCopyReplacer.MatchTimeout);

        // 2026-08-31 02:49[:14] (log lines, reconcile reasons).
        private static readonly Regex SpaceDateTime = new(
            @"(?<![0-9])([0-9]{4})-([0-9]{2})-([0-9]{2})(?= [0-9]{2}:[0-9]{2})",
            RegexOptions.CultureInvariant | RegexOptions.Compiled, SessionCopyReplacer.MatchTimeout);

        // 08/31/2026 02:49:52 (US format of some agent messages).
        private static readonly Regex UsDateTime = new(
            @"(?<![0-9])([0-9]{2})/([0-9]{2})/([0-9]{4})(?= [0-9]{2}:[0-9]{2}:[0-9]{2})",
            RegexOptions.CultureInvariant | RegexOptions.Compiled, SessionCopyReplacer.MatchTimeout);

        // /Date(1756608554000)/ (PowerShell ConvertTo-Json).
        private static readonly Regex JsonDate = new(
            @"/Date\(([0-9]{12,13})\)/",
            RegexOptions.CultureInvariant | RegexOptions.Compiled, SessionCopyReplacer.MatchTimeout);

        private static readonly Regex EventRowKey = new(
            @"^([0-9]{4})([0-9]{2})([0-9]{2})([0-9]{9}_[0-9]{10})$",
            RegexOptions.CultureInvariant, SessionCopyReplacer.MatchTimeout);

        private static readonly Regex InvertedTicksRowKey = new(
            @"^([0-9]{19})_(.+)$",
            RegexOptions.CultureInvariant | RegexOptions.Singleline, SessionCopyReplacer.MatchTimeout);

        /// <summary>Table Storage rejects a DateTime before 1601-01-01 UTC.</summary>
        private static readonly DateTime MinStorableUtc = new(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private const long MillisecondsPerDay = 86_400_000L;

        /// <summary>Moves every date that comes with a time of day; everything else stays byte-identical.</summary>
        public static string ShiftText(string text, int days)
        {
            if (days == 0 || string.IsNullOrEmpty(text))
                return text;
            text = IsoDateTime.Replace(text, m => ShiftYmd(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value, days) is { } d
                ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : m.Value);
            text = SpaceDateTime.Replace(text, m => ShiftYmd(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value, days) is { } d
                ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : m.Value);
            text = UsDateTime.Replace(text, m => ShiftYmd(m.Groups[3].Value, m.Groups[1].Value, m.Groups[2].Value, days) is { } d
                ? d.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture)
                : m.Value);
            text = JsonDate.Replace(text, m => long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var ms)
                ? "/Date(" + (ms + days * MillisecondsPerDay).ToString(CultureInfo.InvariantCulture) + ")/"
                : m.Value);
            return text;
        }

        /// <summary>Events RowKey "{yyyyMMddHHmmssfff}_{seq:D10}": the date part moves.</summary>
        public static string ShiftEventRowKey(string rowKey, int days)
        {
            if (days == 0)
                return rowKey;
            var m = EventRowKey.Match(rowKey);
            if (!m.Success)
                return rowKey;
            return ShiftYmd(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value, days) is { } d
                ? d.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + m.Groups[4].Value
                : rowKey;
        }

        /// <summary>"{D19 inverted ticks}_{rest}": a later instant is a smaller inverted value.</summary>
        public static string ShiftInvertedTicksRowKey(string rowKey, int days)
        {
            if (days == 0)
                return rowKey;
            var m = InvertedTicksRowKey.Match(rowKey);
            if (!m.Success || !long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var inverted))
                return rowKey;
            var shifted = inverted - days * TimeSpan.TicksPerDay;
            if (shifted < 0 || shifted > DateTime.MaxValue.Ticks - MinStorableUtc.Ticks)
                return rowKey;
            return shifted.ToString("D19", CultureInfo.InvariantCulture) + "_" + m.Groups[2].Value;
        }

        public static DateTime ShiftDateTime(DateTime value, int days)
        {
            if (days == 0)
                return value;
            var utc = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value;
            if (utc.Ticks + days * TimeSpan.TicksPerDay < MinStorableUtc.Ticks
                || utc.Ticks + days * TimeSpan.TicksPerDay > DateTime.MaxValue.Ticks)
                return value;
            return DateTime.SpecifyKind(utc.AddDays(days), DateTimeKind.Utc);
        }

        private static DateTime? ShiftYmd(string year, string month, string day, int days)
        {
            if (!int.TryParse(year, NumberStyles.None, CultureInfo.InvariantCulture, out var y)
                || !int.TryParse(month, NumberStyles.None, CultureInfo.InvariantCulture, out var mo)
                || !int.TryParse(day, NumberStyles.None, CultureInfo.InvariantCulture, out var d))
                return null;
            if (y < 1 || y > 9999 || mo < 1 || mo > 12 || d < 1 || d > DateTime.DaysInMonth(y, mo))
                return null;
            var date = new DateTime(y, mo, d, 0, 0, 0, DateTimeKind.Utc);
            var ticks = date.Ticks + days * TimeSpan.TicksPerDay;
            if (ticks < MinStorableUtc.Ticks || ticks > DateTime.MaxValue.Ticks)
                return null;
            return date.AddDays(days);
        }
    }
}
