using System;
using System.ComponentModel;
using System.Diagnostics;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Security;

namespace AutopilotMonitor.Agent.V2.Core.Monitoring.Transport
{
    public class TimezoneSetResult
    {
        public bool Success { get; set; }

        /// <summary>The agent chose not to set a zone (<see cref="SkipReason"/>): not a failure.</summary>
        public bool Skipped { get; set; }
        public string SkipReason { get; set; }
        public string IanaTimezone { get; set; }
        public string WindowsTimezoneId { get; set; }
        public string PreviousTimezone { get; set; }
        public string Error { get; set; }
    }

    public static class TimezoneService
    {
        /// <summary>
        /// Attempts to set the Windows timezone based on an IANA timezone identifier.
        /// Uses tzutil /s to apply the timezone (works from SYSTEM context).
        /// </summary>
        public static TimezoneSetResult TrySetTimezone(string ianaTimezone, AgentLogger logger)
        {
            var result = new TimezoneSetResult { IanaTimezone = ianaTimezone };

            try
            {
                // Map IANA timezone to Windows timezone ID
                if (!WindowsZoneMap.IanaToWindows.TryGetValue(ianaTimezone, out var windowsId))
                {
                    result.Error = $"No Windows timezone mapping found for IANA timezone '{ianaTimezone}'";
                    logger.Warning($"Timezone auto-set: {result.Error}");
                    return result;
                }

                result.WindowsTimezoneId = windowsId;
                result.PreviousTimezone = TimeZoneInfo.Local.Id;

                // Skip if already set to the target timezone
                if (string.Equals(result.PreviousTimezone, windowsId, StringComparison.OrdinalIgnoreCase))
                {
                    result.Success = true;
                    logger.Info($"Timezone auto-set: already set to {windowsId} (IANA: {ianaTimezone})");
                    return result;
                }

                // A zone Microsoft added after this device's Windows build is unknown to tzutil too: name
                // the cause instead of tzutil's exit code. The step stays open, so an agent start after
                // the Windows update that adds the zone sets it.
                if (!IsZoneInstalled(windowsId))
                {
                    result.Error = $"Windows time zone '{windowsId}' does not exist on this Windows build; a newer Windows update adds it";
                    logger.Warning($"Timezone auto-set: {result.Error}");
                    return result;
                }

                // Execute tzutil /s to set the timezone
                logger.Debug($"Timezone auto-set: setting timezone to {windowsId} (IANA: {ianaTimezone}, previous: {result.PreviousTimezone})");

                var psi = new ProcessStartInfo
                {
                    FileName = SystemPaths.TzUtil,
                    Arguments = $"/s \"{windowsId}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                using (var process = Process.Start(psi))
                {
                    var stderr = process.StandardError.ReadToEnd();
                    process.WaitForExit(10000); // 10s timeout

                    if (process.ExitCode != 0)
                    {
                        result.Error = $"tzutil exited with code {process.ExitCode}: {stderr.Trim()}";
                        logger.Warning($"Timezone auto-set failed: {result.Error}");
                        return result;
                    }
                }

                result.Success = true;
                logger.Info($"Timezone auto-set: successfully set to {windowsId}");
                return result;
            }
            catch (Exception ex)
            {
                result.Error = DescribeFailure(ex);
                logger.Warning($"Timezone auto-set failed: {result.Error}");
                return result;
            }
        }

        private const int ErrorAccessDenied = 5;

        /// <summary>
        /// A bare "Access is denied" means Windows refused to start tzutil at all, before it ran:
        /// a policy on the device blocks programs the agent starts (seen with attack surface
        /// reduction rules). The admin gets that cause instead of the localized system text alone.
        /// </summary>
        internal static string DescribeFailure(Exception ex) =>
            ex is Win32Exception win32 && win32.NativeErrorCode == ErrorAccessDenied
                ? $"Windows refused to start tzutil.exe ({ex.Message}), for example by an attack surface reduction rule; the agent tries again at its next start"
                : ex.Message;

        private static bool IsZoneInstalled(string windowsId)
        {
            try
            {
                TimeZoneInfo.FindSystemTimeZoneById(windowsId);
                return true;
            }
            catch (TimeZoneNotFoundException)
            {
                return false;
            }
        }
    }
}
