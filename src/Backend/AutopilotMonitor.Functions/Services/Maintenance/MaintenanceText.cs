using System;

namespace AutopilotMonitor.Functions.Services.Maintenance
{
    /// <summary>How the maintenance run cuts its texts to fit a summary, a state column or an ops event (D-460).</summary>
    internal static class MaintenanceText
    {
        private static readonly char[] LineBreaks = { '\r', '\n' };

        /// <summary>
        /// <paramref name="text"/> on one line, at most <paramref name="max"/> characters, an ellipsis where it was cut. An
        /// exception message can span several lines (the Azure SDK's adds status, error code and headers).
        /// </summary>
        public static string OneLine(string text, int max)
        {
            var line = string.Join(" ", text.Split(LineBreaks, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            return line.Length <= max ? line : line.Substring(0, max - 1) + "…";
        }
    }
}
